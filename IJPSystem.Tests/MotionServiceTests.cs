using IJPSystem.Platform.Application.Motion;
using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Common.Enums;
using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.Motion;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 자동 운전 모션. 여기 규칙은 전부 <b>기구 간섭</b>을 막으려고 생긴 것이다(Y→T 원점, GLASS ALIGN 에서 Z 나중,
    /// Go to Ready 에서 Z 먼저). 예전에는 화면 객체를 거쳐 돌아 장비에서만 확인할 수 있었다 — 여기서 고정한다.
    /// </summary>
    public class MotionServiceTests
    {
        // ── 가짜 장비 ──────────────────────────────────────────────────────

        private sealed class FakeDriver : IMotionDriver
        {
            private readonly ConcurrentDictionary<string, AxisStatus> _st = new();
            public ConcurrentQueue<string> Events { get; } = new();
            public ConcurrentQueue<(string Axis, double Pos, double Vel, double Acc, double Dec)> Moves { get; } = new();

            /// <summary>이 축들은 이동해도 InPosition 이 되지 않는다.</summary>
            public HashSet<string> StuckAxes { get; } = new();
            public HashSet<string> NoServoAxes { get; } = new();
            public bool ThrowOnMove { get; set; }
            public int HomeDelayMs { get; set; } = 60;

            public AxisStatus S(string axis) => _st.GetOrAdd(axis, a => new AxisStatus { AxisNo = a, IsInPosition = true });

            public bool IsConnected => true;
            public bool Connect() => true;
            public void Disconnect() { }
            public void Initialize(List<AxisDeviceInfo> axisConfigs) { }
            public AxisStatus GetStatus(string axisNo) => S(axisNo);
            public double GetActualPosition(string axisNo) => S(axisNo).CurrentPos;
            public List<AxisStatus> GetAllStatus() => _st.Values.ToList();

            public Task<bool> ServoOn(string axisNo, bool isOn)
            {
                if (!NoServoAxes.Contains(axisNo)) S(axisNo).IsServoOn = isOn;
                return Task.FromResult(true);
            }

            public async Task<bool> MoveAbs(string axisNo, double pos, double vel, double acc, double dec)
            {
                if (ThrowOnMove) throw new InvalidOperationException("드라이버 오류");
                var s = S(axisNo);
                s.IsInPosition = false;
                Events.Enqueue($"move {axisNo}");
                Moves.Enqueue((axisNo, pos, vel, acc, dec));
                await Task.Delay(30);
                s.CurrentPos = pos;
                if (!StuckAxes.Contains(axisNo)) s.IsInPosition = true;
                Events.Enqueue($"inpos {axisNo}");
                return true;
            }

            public Task<bool> MoveRel(string axisNo, double distance, double vel, double acc, double dec)
                => MoveAbs(axisNo, S(axisNo).CurrentPos + distance, vel, acc, dec);

            public Task<bool> MoveJog(string axisNo, bool isForward, double vel, double acc, double dec) => Task.FromResult(true);
            public Task<bool> Stop(string axisNo) => Task.FromResult(true);

            public async Task<bool> Home(string axisNo)
            {
                Events.Enqueue($"home+ {axisNo}");
                await Task.Delay(HomeDelayMs);
                S(axisNo).IsHomeDone = true;
                Events.Enqueue($"home- {axisNo}");
                return true;
            }

            public Task<bool> ResetAlarm(string axisNo) => Task.FromResult(true);
        }

        private sealed class FakeMachine : IMachine
        {
            public FakeMachine(IMotionDriver motion, params string[] axes)
            {
                Motion = motion;
                foreach (var a in axes)
                    Config.MotionAxisList.Add(new AxisDeviceInfo { AxisNo = a, Name = a + " AXIS" });
            }

            public IIODriver IO => null!;
            public IMotionDriver Motion { get; }
            public IVisionDriver Vision => null!;
            public MotionAxisRoot Config { get; set; } = new();
            public string MachineName => "Fake";
            public void Initialize() { }
            public void Terminate() { }
            public void SetSystemStatus(MachineState state) { }
            public void SetBuzzer(bool on) { }
            public void OpenDoor() { }
            public void CloseDoor() { }
            public bool IsDoorLocked() => true;
            public void VacuumOn() { }
            public void VacuumOff() { }
            public bool IsGlassDetected() => true;
            public bool IsEmoActive() => false;
            public bool IsPressureOk(int swNo) => true;
            public bool IsTempLowAlarm() => false;
            public bool IsTempHighAlarm() => false;
            public void SetDrainValve(bool on) { }
            public void SimulateDoorLockAfter(int delayMs) { }
        }

        private sealed class FakeRecipe : IActiveRecipeSource
        {
            public Dictionary<string, Dictionary<string, double>> Points { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, MotionDetailConfig> Motors { get; } = new(StringComparer.OrdinalIgnoreCase);

            public IReadOnlyDictionary<string, double>? GetActivePoint(string pointName)
                => Points.TryGetValue(pointName, out var d) ? d : null;

            public MotionDetailConfig? GetActiveMotionConfig(string axisNo)
                => Motors.TryGetValue(axisNo, out var c) ? c : null;
        }

        private static MotionDetailConfig Profile(double vel) => new()
        {
            Move     = new Profile { Velocity = vel,     Acceleration = 500, Deceleration = 500 },
            Printing = new Profile { Velocity = vel * 2, Acceleration = 900, Deceleration = 900 },
        };

        private readonly FakeDriver _driver = new();
        private readonly FakeRecipe _recipe = new();
        private readonly ConcurrentQueue<(string Msg, LogLevel Level)> _logs = new();

        private MotionService Create(params string[] axes)
            => new(new FakeMachine(_driver, axes), _recipe, (m, l) => _logs.Enqueue((m, l)))
            {
                PointInPositionWaitMs = 500,
                ServoOnWaitMs = 300,
            };

        private int IndexOf(string evt) => _driver.Events.ToList().IndexOf(evt);

        // ── 원점 ───────────────────────────────────────────────────────────

        // T 원점은 Y 가 끝난 뒤에 시작하고 다른 축은 나란히 돈다
        [Fact]
        public async Task HomeAll_TStartsAfterY_OthersRunInParallel()
        {
            var motion = Create("X", "Y", "T");

            await motion.HomeAllAsync(CancellationToken.None);

            Assert.True(IndexOf("home- Y") < IndexOf("home+ T"), "T 가 Y 원점이 끝나기 전에 시작했다");
            Assert.True(IndexOf("home+ X") < IndexOf("home- Y"), "X 가 Y 를 기다렸다 — 나란히 돌아야 한다");
        }

        // ── 포인트 이동의 Z 순서 ───────────────────────────────────────────

        // GLASS ALIGN 에서는 나머지 축이 선 뒤에 Z 를 움직인다
        [Fact]
        public async Task GlassAlign_MovesZAfterOtherAxesStop()
        {
            var motion = Create("X", "Y", "Z");
            _recipe.Points[PointNames.GlassAlign] = new() { ["X AXIS"] = 10, ["Y AXIS"] = 20, ["Z AXIS"] = 5 };

            await motion.MoveToPointAsync(PointNames.GlassAlign, CancellationToken.None);

            Assert.True(IndexOf("inpos X") < IndexOf("move Z"));
            Assert.True(IndexOf("inpos Y") < IndexOf("move Z"));
        }

        // 다른 포인트는 Z 도 같이 출발한다
        [Fact]
        public async Task OtherPoints_StartZTogether()
        {
            var motion = Create("X", "Z");
            _recipe.Points[PointNames.Ready] = new() { ["X AXIS"] = 10, ["Z AXIS"] = 5 };

            await motion.MoveToPointAsync(PointNames.Ready, CancellationToken.None);

            Assert.True(IndexOf("move Z") < IndexOf("inpos X"), "READY 는 Z 를 기다리게 하지 않는다(사이클 시간)");
        }

        // Z 먼저 이동은 Z 가 선 뒤에 나머지를 움직인다
        [Fact]
        public async Task ZFirst_MovesOthersAfterZStops()
        {
            var motion = Create("X", "Y", "Z");
            _recipe.Points[PointNames.Ready] = new() { ["X AXIS"] = 10, ["Y AXIS"] = 20, ["Z AXIS"] = 0 };

            await motion.MoveToPointZFirstAsync(PointNames.Ready, CancellationToken.None);

            Assert.True(IndexOf("inpos Z") < IndexOf("move X"));
            Assert.True(IndexOf("inpos Z") < IndexOf("move Y"));
        }

        // Z 먼저 이동에서 Z 가 못 서면 나머지는 움직이지 않는다
        [Fact]
        public async Task ZFirst_ZFails_OthersDoNotMove()
        {
            var motion = Create("X", "Z");
            _recipe.Points[PointNames.Ready] = new() { ["X AXIS"] = 10, ["Z AXIS"] = 0 };
            _driver.StuckAxes.Add("Z");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => motion.MoveToPointZFirstAsync(PointNames.Ready, CancellationToken.None));

            Assert.Equal(-1, IndexOf("move X"));
        }

        // ── 프로파일 ───────────────────────────────────────────────────────

        // 적용된 레시피의 프로파일로 움직이고 인쇄는 Printing 을 쓴다
        [Fact]
        public async Task Move_UsesAppliedRecipeProfile_PrintUsesPrinting()
        {
            var motion = Create("X");
            _recipe.Points["P"] = new() { ["X AXIS"] = 10 };
            _recipe.Motors["X"] = Profile(vel: 40);

            await motion.MoveToPointAsync("P", CancellationToken.None);
            await motion.MoveAxisRelativeAsync("X", 5, CancellationToken.None, MotionProfileKind.Printing);

            var moves = _driver.Moves.ToList();
            Assert.Equal((40d, 500d), (moves[0].Vel, moves[0].Acc));
            Assert.Equal((80d, 900d), (moves[1].Vel, moves[1].Acc));
            Assert.Equal(15, moves[1].Pos);   // 상대 이동 = 현재 10 + 5
        }

        /// <summary>속도 0 으로 명령하면 드라이브가 안 움직이는데 InPosition 은 통과한다 — "안 움직이고 완료".</summary>
        // 속도가 0 이면 안전 최소값으로 보정하고 경고한다
        [Fact]
        public async Task ZeroSpeed_ClampsToSafeMinimumAndWarns()
        {
            var motion = Create("X");
            _recipe.Points["P"] = new() { ["X AXIS"] = 10 };
            _recipe.Motors["X"] = new MotionDetailConfig();   // 전부 0

            await motion.MoveToPointAsync("P", CancellationToken.None);

            var m = Assert.Single(_driver.Moves);
            Assert.Equal((MotionProfileGuard.DefaultVelocity, MotionProfileGuard.DefaultAccel), (m.Vel, m.Acc));
            Assert.Contains(_logs, l => l.Level == LogLevel.Warning && l.Msg.Contains("안전 최소값"));
        }

        /// <summary>예전(AxisViewModel.MoveAsync)과 같이 드라이버 예외는 로그로만 남고, 도달 판정은 InPosition 이 한다.</summary>
        // 드라이버 예외는 로그로 남기고 던지지 않는다
        [Fact]
        public async Task DriverException_IsLoggedNotThrown()
        {
            var motion = Create("X");
            _recipe.Points["P"] = new() { ["X AXIS"] = 10 };
            _driver.ThrowOnMove = true;
            _driver.S("X").IsInPosition = false;

            await motion.MoveToPointAsync("P", CancellationToken.None);

            Assert.Contains(_logs, l => l.Level == LogLevel.Error && l.Msg.Contains("Move Failed"));
            Assert.Contains(_logs, l => l.Level == LogLevel.Warning && l.Msg.Contains("InPos미달"));
        }

        // 사용 축이 없는 포인트는 경고만 하고 움직이지 않는다
        [Fact]
        public async Task PointWithoutEnabledAxes_WarnsAndDoesNotMove()
        {
            var motion = Create("X");

            await motion.MoveToPointAsync("없는포인트", CancellationToken.None);

            Assert.Empty(_driver.Moves);
            Assert.Contains(_logs, l => l.Level == LogLevel.Warning && l.Msg.Contains("사용 축 없음"));
        }

        // ── 서보 ───────────────────────────────────────────────────────────

        // 서보가 안 켜진 축이 있으면 그 축 이름으로 실패한다
        [Fact]
        public async Task ServoOffAxis_FailsWithAxisName()
        {
            var motion = Create("X", "Y");
            _driver.NoServoAxes.Add("Y");

            var ex = await Assert.ThrowsAsync<ServoOnFailedException>(motion.ServoOnAllAsync);

            Assert.Equal("Y AXIS", ex.AxisNames);
        }

        // ── 기타 ───────────────────────────────────────────────────────────

        // 포인트 좌표는 짧은 축 이름으로도 찾는다
        [Fact]
        public void PointPosition_FoundByShortAxisName()
        {
            var motion = Create("X");
            _recipe.Points[PointNames.PrintOrigin] = new() { ["X AXIS"] = 12.5 };

            Assert.Equal(12.5, motion.GetAxisPositionMm(PointNames.PrintOrigin, "X"));
            Assert.Null(motion.GetAxisPositionMm(PointNames.PrintOrigin, "Y"));
        }

        /// <summary>축 화면 진행률용 — 상대 이동도 절대 목표로 알려야 막대가 맞게 찬다.</summary>
        // 이동 알림은 절대 목표로 보낸다
        [Fact]
        public async Task MoveNotification_SendsAbsoluteTarget()
        {
            var motion = Create("X");
            _driver.S("X").CurrentPos = 100;
            var seen = new List<(string, double)>();
            motion.MoveCommanded += (a, t) => seen.Add((a, t));

            await motion.MoveAxisRelativeAsync("X", -30, CancellationToken.None);

            Assert.Equal(("X", 70d), Assert.Single(seen));
        }
    }
}
