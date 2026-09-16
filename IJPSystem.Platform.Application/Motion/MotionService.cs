using IJPSystem.Platform.Application.Sequences;   // PointNames — 포인트별 이동 규칙
using IJPSystem.Platform.Common.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.Motion;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace IJPSystem.Platform.Application.Motion
{
    /// <summary>
    /// 서보 ON 명령을 보냈는데 정해진 시간 안에 켜지지 않은 축이 있다.
    ///
    /// <para>일반 예외와 나누는 이유: 이 경우의 조치가 다르다. 다른 실패는 "로그 확인 후 재시작"
    /// 이지만, 서보가 안 켜지는 것은 <b>드라이버 쪽</b>(전원·EMO·드라이버 알람) 문제라 프로그램을
    /// 다시 띄우기 전에 장비를 봐야 한다. 알람 코드도 그래서 따로 둔다.</para>
    /// </summary>
    public sealed class ServoOnFailedException : Exception
    {
        public ServoOnFailedException(string axisNames)
            : base($"서보 ON 실패 — 켜지지 않은 축: {axisNames}. 드라이버 확인 후 프로그램 재실행 해주세요.")
            => AxisNames = axisNames;

        /// <summary>안 켜진 축 이름 목록(쉼표 구분) — 알람 메시지의 {0} 에 들어간다.</summary>
        public string AxisNames { get; }
    }

    /// <summary>
    /// 자동 운전·시퀀스가 쓰는 모션 — <b>화면을 모른다</b>.
    ///
    /// <para><b>왜 여기 있나</b>(2026-09-14): 예전 구현(HMI 의 MotionServiceAdapter)은 MainViewModel 의
    /// 축 화면 객체(AxisViewModel)를 거쳐 모터를 움직였다. 그래서 운전이 화면 상태(입력칸의 목표값·ABS/INC)를
    /// 덮어썼고, 간섭 회피 순서(Y→T 원점, Z 먼저/나중) 같은 규칙을 장비 없이 시험할 방법이 없었다.
    /// 이제 드라이버(<see cref="IMotionDriver"/>)와 축 설정, 적용된 레시피만 본다.</para>
    ///
    /// <para>축 화면은 드라이버 상태를 폴링해 그대로 보여 준다. 이동 진행률 표시는
    /// <see cref="MoveCommanded"/> 로 알려 준다.</para>
    /// </summary>
    public sealed class MotionService : IMotionService
    {
        private readonly IMachine _machine;
        private readonly IActiveRecipeSource _recipe;
        private readonly Action<string, LogLevel> _log;

        /// <summary>서보 ON 명령 뒤 실제로 켜지기를 기다리는 한계 [ms].</summary>
        public int ServoOnWaitMs { get; init; } = 5_000;
        private const int PollMs = 100;

        /// <summary>포인트 이동에서 축 하나가 InPosition 에 들기를 기다리는 한계 [ms].</summary>
        public int PointInPositionWaitMs { get; init; } = 20_000;

        /// <summary>단일 축 이동(인쇄 스캔 포함)의 InPosition 대기 한계 [ms].</summary>
        public int SingleAxisInPositionWaitMs { get; init; } = 60_000;

        /// <summary>원점복귀 완료를 기다리는 한계 [ms].</summary>
        public int HomeWaitMs { get; init; } = 50_000;

        /// <summary>
        /// 이동 명령을 냈다 — (축 번호, 목표 절대 위치). 축 화면이 진행률을 그리려고 듣는다.
        /// <b>UI 스레드가 아닐 수 있다.</b> 구독자가 던져도 이동은 계속된다.
        /// </summary>
        public event Action<string, double>? MoveCommanded;

        public MotionService(IMachine machine, IActiveRecipeSource recipe, Action<string, LogLevel> log)
        {
            _machine = machine ?? throw new ArgumentNullException(nameof(machine));
            _recipe  = recipe  ?? throw new ArgumentNullException(nameof(recipe));
            _log     = log     ?? throw new ArgumentNullException(nameof(log));
        }

        private IMotionDriver? Driver => _machine.Motion;

        private IReadOnlyList<AxisDeviceInfo> Axes =>
            (IReadOnlyList<AxisDeviceInfo>?)_machine.Config?.MotionAxisList ?? Array.Empty<AxisDeviceInfo>();

        private AxisStatus? StatusOf(AxisDeviceInfo ax)
        {
            try { return Driver?.GetStatus(ax.AxisNo); }
            catch { return null; }
        }

        // ── 서보 · 원점 ────────────────────────────────────────────────────

        /// <summary>
        /// 전 축 서보 ON — <b>명령만 하지 않고 켜졌는지 확인한다</b>.
        ///
        /// <para>예전에는 명령을 보내고 곧바로 다음 단계(원점복귀)로 넘어갔다. 드라이버가 꺼져
        /// 있거나 EMO 가 걸려 있으면 그 축만 조용히 안 켜진 채 원점복귀로 들어가고, 증상은
        /// 한참 뒤 "원점복귀가 안 끝난다"로 나타난다 — 원인에서 먼 자리에서 터진다.</para>
        /// </summary>
        /// <exception cref="ServoOnFailedException">한계 안에 켜지지 않은 축이 하나라도 있으면.</exception>
        public async Task ServoOnAllAsync()
        {
            var all = Axes.ToList();
            var driver = Driver;
            if (driver == null) return;

            foreach (var ax in all)
            {
                _log($"[MOTION] {ax.Name} Servo ON", LogLevel.Info);
                await driver.ServoOn(ax.AxisNo, true);
            }

            // 드라이버가 실제로 여자되기까지 시간이 걸린다.
            List<AxisDeviceInfo> off = new();
            for (int i = 0; i < ServoOnWaitMs / PollMs; i++)
            {
                off = all.Where(ax => StatusOf(ax)?.IsServoOn != true).ToList();
                if (off.Count == 0) return;
                await Task.Delay(PollMs);
            }

            string names = string.Join(", ", off.Select(ax => ax.Name));
            _log($"[MOTION] 서보 ON 실패 — {ServoOnWaitMs / 1000}초 안에 켜지지 않은 축: {names}", LogLevel.Error);

            throw new ServoOnFailedException(names);
        }

        /// <summary>
        /// 전 축 원점복귀.
        ///
        /// <para><b>T 는 Y 가 끝난 뒤에 건다</b>(2026-08-27). 둘을 같이 돌리면 기구가 간섭한다.
        /// 나머지 축은 그 줄과 나란히 돌므로 전체 시간은 거의 그대로다 — T 를 마지막에 몰아
        /// 두면 늦게 끝나는 다른 축까지 기다리게 된다.</para>
        ///
        /// <para>이 순서가 성립하는 근거: <c>IMotionDriver.Home</c> 은 원점복귀가 <b>끝나야</b> 돌아온다
        /// (실장 드라이버는 WaitForHomeDone, 가상은 시뮬레이션 종료까지 대기). 명령만 던지고
        /// 돌아오는 함수였다면 이렇게 이어 붙여도 동시에 도는 셈이 된다.</para>
        /// </summary>
        public async Task HomeAllAsync(CancellationToken ct)
        {
            var all = Axes.ToList();
            if (Driver == null) return;

            var yAxis = FindAxis(all, "Y");
            var tAxis = FindAxis(all, "T");

            var rest = all.Where(ax => ax != yAxis && ax != tAxis).Select(HomeOneAsync).ToList();
            await Task.WhenAll(rest.Prepend(HomeYThenTAsync(yAxis, tAxis)));

            for (int i = 0; i < HomeWaitMs / PollMs; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (all.All(ax => StatusOf(ax)?.IsHomeDone == true)) break;
                await Task.Delay(PollMs, ct);
            }
        }

        private async Task HomeOneAsync(AxisDeviceInfo ax)
        {
            _log($"[MOTION] {ax.Name} Home Searching Start.", LogLevel.Info);
            await Driver!.Home(ax.AxisNo);
        }

        /// <summary>
        /// Y 를 끝내고 T 를 건다. 한쪽이 없는 장비(T 가 없는 3축기 등)면 있는 쪽만 돈다.
        /// Y 가 실패하면 예외가 그대로 올라가 <b>T 는 시작되지 않는다</b>.
        /// </summary>
        private async Task HomeYThenTAsync(AxisDeviceInfo? yAxis, AxisDeviceInfo? tAxis)
        {
            if (yAxis != null) await HomeOneAsync(yAxis);

            if (tAxis == null) return;
            if (yAxis != null)
                _log($"[MOTION] {yAxis.Name} 원점복귀 완료 — 이어서 {tAxis.Name} 시작(간섭 회피)", LogLevel.Info);
            await HomeOneAsync(tAxis);
        }

        private static AxisDeviceInfo? FindAxis(IEnumerable<AxisDeviceInfo> axes, string axisNo) =>
            axes.FirstOrDefault(ax => string.Equals(ax.AxisNo, axisNo, StringComparison.OrdinalIgnoreCase));

        // ── 포인트 이동 ────────────────────────────────────────────────────

        /// <summary>
        /// Z 를 나머지 축이 <b>다 선 뒤에</b> 움직이는 포인트.
        ///
        /// <para>GLASS ALIGN 은 글라스를 카메라 밑으로 넣는 자리다. 여기서 Z(헤드 승강)를 X·Y·T 와
        /// 같이 돌리면, 스테이지가 아직 흐르는 중에 헤드가 내려온다 — 지나가는 글라스 위로
        /// 내려오는 셈이라 간섭 여지가 있고, 실장에서 그렇게 보였다(2026-09-02).</para>
        ///
        /// <para>다른 포인트까지 넓히지 않은 이유: 인쇄 사이클의 헤드 승강은 전용 포인트(PRINT HEAD UP/DOWN)로
        /// 따로 돌아 Z 하나뿐이라, 여기서 순서를 바꿔도 얻는 것 없이 사이클만 늘어난다.</para>
        /// </summary>
        private static bool MovesZLast(string pointName)
            => string.Equals(pointName, PointNames.GlassAlign, StringComparison.OrdinalIgnoreCase);

        private static bool IsZAxis(AxisDeviceInfo ax)
            => string.Equals(ax.AxisNo, "Z", StringComparison.OrdinalIgnoreCase);

        /// <summary>Z 를 나머지 축과 어떤 순서로 움직이는가.</summary>
        private enum ZOrder { Together, Last, First }

        public Task MoveToPointAsync(string pointName, CancellationToken ct,
                                     MotionProfileKind profile = MotionProfileKind.Move)
            => MoveToPointCoreAsync(pointName, ct, profile,
                                    MovesZLast(pointName) ? ZOrder.Last : ZOrder.Together);

        /// <summary>
        /// Z 를 <b>먼저</b> 포인트 높이로 보내고, 선 것을 확인한 뒤 나머지 축을 움직인다.
        ///
        /// <para>글라스 화면 [Go to Ready] 용 — 마크 자리에서는 헤드가 글라스 가까이 있을 수 있어,
        /// 스테이지를 먼저 빼면 낮은 헤드 밑으로 글라스가 흐른다. 높이부터 되돌린다.</para>
        ///
        /// <para><see cref="MoveToPointAsync"/> 의 READY 는 바꾸지 않았다 — 자동 인쇄는 헤드 상승
        /// (PRINT HEAD UP)과 READY 복귀를 동시에 돌리도록 짜여 있어, 거기에 순서를 넣으면 사이클만 는다.</para>
        ///
        /// <para>Z 가 InPosition 에 못 들면 나머지 축은 <b>움직이지 않고</b> 예외로 끝낸다.</para>
        /// </summary>
        public Task MoveToPointZFirstAsync(string pointName, CancellationToken ct,
                                           MotionProfileKind profile = MotionProfileKind.Move)
            => MoveToPointCoreAsync(pointName, ct, profile, ZOrder.First);

        private readonly record struct Arrival(string Axis, double Target, double Actual, bool InPos);

        private async Task MoveToPointCoreAsync(string pointName, CancellationToken ct,
                                                MotionProfileKind profile, ZOrder zOrder)
        {
            var usedAxes = GetUsedAxesForPoint(pointName);

            // 진단: 이 포인트로 어떤 축을 어디로 이동시키는지 명시. 비어 있으면 활성 스냅샷 문제(레시피
            // APPLY/저장 안 됐거나 IsUsed=0) — READY 미이동 등의 원인을 로그로 즉시 판별.
            if (usedAxes.Count == 0)
                _log($"[MOTION] {pointName} 이동 — 사용 축 없음(활성 스냅샷 비어있음). 레시피를 저장/적용하세요.",
                     LogLevel.Warning);
            else
                _log($"[MOTION] {pointName} 이동 → " + string.Join(", ", usedAxes.Select(kv => $"{kv.Key}={kv.Value:F1}")),
                     LogLevel.Info);

            async Task<Arrival> MoveOneAsync(AxisDeviceInfo ax)
            {
                double target = usedAxes[ax.Name];
                await CommandMoveAsync(ax, absolute: true, target, profile);

                // InPosition 대기 — 드라이버에 직접 묻는다(화면의 100ms 캐시는 직전 step 의 값이 남아 있다).
                bool inPos = await WaitInPositionAsync(ax, PointInPositionWaitMs, ct);

                // ★ 위치도 드라이버에서 같은 기준으로 읽는다. 캐시에서 읽으면 감속 중 값이 찍혀, 제대로 선 축이
                //   어긋난 것처럼 보인다(11호기 INITIALIZE 에서 X -0.449mm · T +1.028deg 로 찍혔으나
                //   InPos 는 전부 정상이었다 — 실재하지 않는 오차).
                double actual = StatusOf(ax)?.CurrentPos ?? double.NaN;
                return new Arrival(ax.AxisNo, target, actual, inPos);
            }

            var moving = Axes.Where(ax => usedAxes.ContainsKey(ax.Name)).ToList();

            // Z 를 따로 떼는 이동이면 두 묶음으로 나눈다. 아니면 전부 한 묶음이라 예전 그대로다.
            var zAxes  = zOrder != ZOrder.Together ? moving.Where(IsZAxis).ToList() : new List<AxisDeviceInfo>();
            var others = moving.Where(ax => !zAxes.Contains(ax)).ToList();

            // Z 먼저를 부탁받았는데 포인트에 Z 가 없으면, 순서는 지켜진 셈이지만 사람이 기대한 "Z 상승"은
            // 일어나지 않는다. 조용히 넘기면 헤드가 낮은 채 스테이지가 움직인 이유를 못 찾는다.
            if (zOrder == ZOrder.First && zAxes.Count == 0)
                _log($"[MOTION] {pointName} — 이 포인트에 Z 가 사용축으로 없어 Z 는 움직이지 않습니다(레시피 티칭 확인).",
                     LogLevel.Warning);

            var sw = Stopwatch.StartNew();
            var results = new List<Arrival>();

            if (zOrder == ZOrder.First && zAxes.Count > 0)
            {
                // Z 가 <b>선 뒤에</b> 나머지를 건다. MoveOneAsync 는 InPosition 까지 기다렸다 돌아온다.
                results.AddRange(await Task.WhenAll(zAxes.Select(MoveOneAsync).ToList()));

                var notInPos = results.FirstOrDefault(r => !r.InPos);
                if (notInPos.Axis != null)
                    throw new InvalidOperationException(
                        $"{pointName} — Z 가 InPosition 에 들지 않아 나머지 축을 움직이지 않았습니다 " +
                        $"(Z={notInPos.Actual:F3}, 목표 {notInPos.Target:F3})");

                _log($"[MOTION] {pointName} — Z 정지 확인, 이어서 나머지 축 이동(간섭 회피)", LogLevel.Info);
            }

            // Select 는 지연 실행이라 ToList 로 <b>여기서</b> 시작시킨다.
            results.AddRange(await Task.WhenAll(others.Select(MoveOneAsync).ToList()));

            if (zOrder == ZOrder.Last && zAxes.Count > 0)
            {
                // 앞 축이 <b>다 선 뒤에</b> Z 를 건다.
                _log($"[MOTION] {pointName} — X·Y·T 정지 확인, 이어서 Z 이동(간섭 회피)", LogLevel.Info);
                results.AddRange(await Task.WhenAll(zAxes.Select(MoveOneAsync).ToList()));
            }

            sw.Stop();

            if (results.Count > 0)
            {
                bool allInPos = results.All(r => r.InPos);
                string detail = string.Join(", ", results.Select(r =>
                    $"{r.Axis}={r.Actual:F3}(목표 {r.Target:F3}, 오차 {r.Actual - r.Target:+0.000;-0.000;0.000})" +
                    (r.InPos ? "" : " ★InPos미달")));

                _log($"[MOTION] {pointName} 도달 — {detail} · 소요 {sw.Elapsed.TotalSeconds:F2}s",
                     allInPos ? LogLevel.Info : LogLevel.Warning);
            }
        }

        // ── 단일 축 ────────────────────────────────────────────────────────

        /// <summary>단일 축을 특정 포인트의 해당 축 좌표로 이동(다른 축은 유지). 멀티 스와스 프린트 스캔용.</summary>
        public async Task MoveAxisToPointAsync(string axisNo, string pointName, CancellationToken ct,
                                               MotionProfileKind profile = MotionProfileKind.Move)
        {
            var ax = FindAxis(Axes, axisNo);
            if (ax == null) return;

            double? pos = GetAxisPositionMm(pointName, ax.Name);
            if (pos == null) return;                      // 포인트에 해당 축 좌표 없음 → 이동 안 함

            await MoveSingleAxisAsync(ax, absolute: true, pos.Value, profile, ct);
        }

        /// <summary>단일 축 상대 이동(현재 위치 기준 delta). 스와스 스텝오버용.</summary>
        public async Task MoveAxisRelativeAsync(string axisNo, double delta, CancellationToken ct,
                                                MotionProfileKind profile = MotionProfileKind.Move)
        {
            var ax = FindAxis(Axes, axisNo);
            if (ax == null) return;

            await MoveSingleAxisAsync(ax, absolute: false, delta, profile, ct);
        }

        private async Task MoveSingleAxisAsync(AxisDeviceInfo ax, bool absolute, double value,
                                               MotionProfileKind profile, CancellationToken ct)
        {
            await CommandMoveAsync(ax, absolute, value, profile);
            await WaitInPositionAsync(ax, SingleAxisInPositionWaitMs, ct);   // 인쇄 스캔 대비 60초
        }

        // ── 공통 ───────────────────────────────────────────────────────────

        /// <summary>
        /// 이동 명령 한 번. 적용된 레시피의 프로파일을 쓰고, 레시피에 그 축이 없으면 축 설정값을 쓴다.
        ///
        /// <para>★ <b>드라이버 예외는 로그만 남기고 삼킨다</b> — 예전(AxisViewModel.MoveAsync)과 같다.
        /// 호출한 쪽은 이어지는 InPosition 대기로 도달 여부를 판정한다. 여기서 던지면 실패가 나는 자리와
        /// 알람이 달라지므로 실장 확인 없이 바꾸지 않는다.</para>
        /// </summary>
        private async Task CommandMoveAsync(AxisDeviceInfo ax, bool absolute, double value, MotionProfileKind kind)
        {
            var driver = Driver;
            if (driver == null) return;

            _log($"[MOTION] {ax.Name} -> Start {(absolute ? "ABS" : "INC")} Move ({kind}): {value:F3}mm", LogLevel.Info);

            var snap = _recipe.GetActiveMotionConfig(ax.AxisNo);
            var cfg  = snap ?? ax.MotionConfig;
            var chosen = kind switch
            {
                MotionProfileKind.Printing => cfg.Printing,
                MotionProfileKind.Jog      => cfg.Jog,
                _                          => cfg.Move,
            };

            var profile = MotionProfileGuard.EnsureUsable(chosen, ax.MotionConfig.Move.Velocity, out bool corrected);
            if (corrected)
                _log($"[MOTION] {ax.Name} 이동 프로파일 미설정(vel={chosen.Velocity}) — 안전 최소값(vel={profile.Velocity}, " +
                     $"acc={profile.Acceleration}, dec={profile.Deceleration}) 적용. 레시피 모터 속도를 설정하세요.",
                     LogLevel.Warning);

            // 속도 상한 검사 — 레시피 저장에서 한 번 거르지만, 옛 레시피·DB 직접 수정으로 들어온 값은
            // 저장 경로를 타지 않는다. 명령을 내지 않으면 이어지는 InPosition 대기가 실패로 세운다.
            var overSpeed = SpeedLimitCheck.Find(ax, kind, profile);
            if (overSpeed.Count > 0)
            {
                _log($"[MOTION] {ax.Name} 이동 중단 — {string.Join(" / ", overSpeed)}. " +
                     "레시피의 모터 속도를 고치거나 MotorConfig.json 의 SpeedLimit 을 확인하세요.", LogLevel.Error);
                return;
            }

            // 축 화면 진행률 — 목표를 절대 위치로 알린다.
            try
            {
                double targetAbs = absolute ? value : (StatusOf(ax)?.CurrentPos ?? 0) + value;
                MoveCommanded?.Invoke(ax.AxisNo, targetAbs);
            }
            catch { /* 화면 갱신 실패가 이동을 막을 이유는 없다 */ }

            try
            {
                if (absolute)
                    await driver.MoveAbs(ax.AxisNo, value, profile.Velocity, profile.Acceleration, profile.Deceleration);
                else
                    await driver.MoveRel(ax.AxisNo, value, profile.Velocity, profile.Acceleration, profile.Deceleration);
            }
            catch (Exception ex)
            {
                _log($"[MOTION] Move Failed: {ex.Message}", LogLevel.Error);
            }
        }

        private async Task<bool> WaitInPositionAsync(AxisDeviceInfo ax, int limitMs, CancellationToken ct)
        {
            for (int i = 0; i < limitMs / PollMs; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (StatusOf(ax)?.IsInPosition == true) return true;
                await Task.Delay(PollMs, ct);
            }
            return false;
        }

        /// <summary>
        /// 적용된 레시피에서 특정 포인트의 단일 축 값(사용 축만).
        /// 축 이름은 짧은 형식("X") 또는 긴 형식("X AXIS") 양쪽 모두 허용 — DB에는 "X AXIS"로 저장됨.
        /// </summary>
        public double? GetAxisPositionMm(string pointName, string axisName)
        {
            var dict = GetUsedAxesForPoint(pointName);
            if (dict.TryGetValue(axisName, out var v)) return v;

            foreach (var kv in dict)
            {
                var shortKey = kv.Key.Replace(" AXIS", "", StringComparison.OrdinalIgnoreCase);
                if (string.Equals(shortKey, axisName, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        // 편집 중인 레시피는 DB에 저장돼도 스냅샷에 반영되지 않는다 → APPLY 해야만 시퀀스에 적용된다.
        private Dictionary<string, double> GetUsedAxesForPoint(string pointName)
        {
            var snap = _recipe.GetActivePoint(pointName);
            return snap == null
                ? new Dictionary<string, double>()
                : new Dictionary<string, double>(snap);
        }
    }
}
