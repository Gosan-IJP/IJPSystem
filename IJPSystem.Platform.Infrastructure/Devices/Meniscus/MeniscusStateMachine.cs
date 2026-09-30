using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using IJPSystem.Platform.Common.Utilities;

namespace IJPSystem.Platform.Infrastructure.Devices.Meniscus
{
    /// <summary>
    /// LabVIEW 메니스커스(DMD) 상태머신 변환: Init → Read → Set → Stop.
    /// (DMD Work State enum + DMD_Read Pressure 시리얼 Modbus RTU)
    /// 백그라운드 폴링으로 압력을 주기적으로 읽고, 목표 압력을 설정한다.
    /// </summary>
    public sealed class MeniscusStateMachine : IDisposable
    {
        private readonly DmdModbusRtuClient _client;
        private readonly DmdConfig _cfg;
        private CancellationTokenSource? _cts;
        private Task? _readLoop;
        private bool _probed;        // 읽기 실패 진단은 연결당 한 번만(폴링마다 훑으면 포트를 붙잡는다)
        private bool  _writeProbed;          // 쓰기 검증도 연결당 한 번만 — 쓰기이므로 더더욱
        private bool? _writeAddrVerified;    // null=안 해봄 / true=주소를 검사하는 장비 / false=아무 주소나 받음
        private string _writeProbeNote = ""; // 검증에 쓴 방법과 결과(로그에 근거를 남긴다)

        public DmdState State { get; } = new DmdState();

        /// <summary>레지스터 맵·스케일 설정. 로그에 raw 를 두 해석으로 적을 때 화면 쪽에서도 쓴다.</summary>
        public DmdConfig Config => _cfg;

        /// <summary>압력/상태 갱신 알림(UI 바인딩용).</summary>
        public event Action<DmdState>? StateChanged;

        /// <summary>압력 폴링 주기 [ms].</summary>
        public int PollIntervalMs { get; set; } = 200;

        /// <summary>읽기가 실패하는 동안의 폴링 주기 [ms] — 무응답 포트를 계속 두드리지 않는다.</summary>
        public int FaultPollIntervalMs { get; set; } = 2000;

        /// <summary>
        /// [Set Value] 뒤 RUN 상태를 다시 읽어 볼 횟수와 간격. 장비가 STOP → RUN 으로 넘어가는
        /// 시간을 기다린다 — 쓰자마자 한 번만 읽으면 넘어가는 중인 장비를 STOP 으로 판정한다.
        ///
        /// <para>여기서 기다리는 것은 <b>RUN 전환</b>이지 압력 도달이 아니다. 도달에는 장비가
        /// 최대 15초를 쓰므로 그것까지 붙잡고 있으면 화면이 굳는다 — 도달은 폴링이 본다.</para>
        /// </summary>
        public int ConfirmTries      { get; set; } = 10;
        public int ConfirmIntervalMs { get; set; } = 100;

        public MeniscusStateMachine(DmdConfig cfg)
        {
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _client = new DmdModbusRtuClient(_cfg);
            // 함수코드를 갈아탄 사실은 반드시 남긴다 — 설정에 적어 두지 않으면 다음 기동에서
            // 또 한 번 거절당하고, 그 사이의 읽기가 통째로 실패한 것처럼 보인다.
            _client.FunctionCodeSwitched += msg => { State.ErrorMessage = msg; Notify(); };
        }

        /// <summary>DMD Init : 시리얼 Modbus 연결 + 상태 초기화.</summary>
        public void Init()
        {
            SetWorkState(DmdWorkState.Init);
            try
            {
                _client.Connect();
                State.Connected = true;
                State.HasError = false;
                State.ErrorMessage = "";
                Notify();
            }
            catch (Exception ex) { Fault("Init 실패: " + ex.Message); }
        }

        /// <summary>DMD Read : 백그라운드 압력 폴링 시작.</summary>
        public void StartRead()
        {
            if (!State.Connected) { Fault("연결 안 됨"); return; }
            if (_readLoop != null && !_readLoop.IsCompleted) return;

            SetWorkState(DmdWorkState.Read);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _readLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        State.Pressure    = _client.ReadPressure();
                        State.RawPressure = _client.LastRawPressure;
                        // RUN 상태도 같이 읽는다(주소 50). 화면 램프가 명령이 아니라 실물을
                        // 비추게 하려면 폴링이 이 값을 들고 와야 한다.
                        try { State.Running = _client.ReadRunning(); } catch { /* 압력 읽기는 살린다 */ }

                        // 에러 상태(주소 52)도 본다. 장비가 15초 미도달로 스스로 멈추면 여기서만
                        // 드러난다 — RUN 이 떨어진 것만 보고는 왜 떨어졌는지 알 수 없다.
                        bool wasAlarm = State.DeviceAlarm;
                        try { State.DeviceAlarm = _client.ReadDeviceAlarm(); } catch { /* 압력 읽기는 살린다 */ }
                        if (State.DeviceAlarm && !wasAlarm)
                            State.ErrorMessage =
                                "장비가 에러로 운전을 멈췄습니다 — 목표압력에 15초 안에 도달하지 못했습니다. " +
                                "진공원·배관 누설·목표값을 확인한 뒤 [Set Value] 를 다시 누르면 해제됩니다.";

                        State.HasError = false;
                        WatchArrival();

                        // 상세 로그가 켜져 있을 때만 폴링 한 바퀴를 한 줄로 남긴다(200ms → 30분에 9천 줄).
                        // 평소 추이 로그는 1분에 한 줄이라, 압력이 <b>어느 순간</b> 꺾였는지는 안 보인다.
                        LoggerService.WriteVerbose(() =>
                            $"[MENISCUS] PV {_cfg.DescribeRaw(State.RawPressure)} · " +
                            $"RUN {(State.Running ? 1 : 0)} · 에러 {(State.DeviceAlarm ? 1 : 0)}");

                        Notify();
                    }
                    // 사유를 주소까지 붙여 적는다 — 현장 로그 한 줄로 "통신이 안 되는 것"과
                    // "주소가 없는 것"을 갈라야 원격에서 판단할 수 있다.
                    // 첫 실패에는 세 주소를 FC03/FC04 로 두드린 결과까지 붙인다(연결당 한 번).
                    catch (Exception ex)
                    {
                        string why = Explain("압력 읽기", _cfg.PressureReadAddress, ex);
                        if (!_probed)
                        {
                            _probed = true;
                            try { why += "  [진단] " + _client.Probe(); } catch { /* 진단 실패가 폴링을 막지 않는다 */ }
                        }
                        Fault(why);
                    }
                    // 실패가 이어지면 주기를 늦춘다. 대답 없는 포트를 200ms 마다 두드려 봐야
                    // 타임아웃만 쌓이고, 그동안 포트 락을 쥐고 있어 쓰기·종료까지 느려진다.
                    int wait = State.HasError ? FaultPollIntervalMs : PollIntervalMs;
                    try { await Task.Delay(wait, token); } catch { }
                }
            }, token);
        }

        /// <summary>
        /// DMD Set : 목표 압력을 쓰고 <b>이어서 RUN 을 건다</b> — 랩뷰 "DMD Set" 과 같은 한 동작
        /// (Func06: 주소 1 = SV → 주소 0 = 1).
        ///
        /// <para>예전에는 이 둘을 [Set Value](SV 만)와 [Toggle Meniscus](RUN 만)로 갈라 놓았다.
        /// 그래서 SV 없이 RUN 만 들어가거나 STOP 인 채로 SV 만 들어가, 장비가 어느 쪽도 물지 않았다
        /// (2026-09-08 11호기 · 2026-09-11 10호기 "RUN 명령은 나갔지만 장비는 STOP").
        /// [Toggle Meniscus] 는 DMD 가 아니라 밸브/신호 계통이다.</para>
        /// </summary>
        /// <returns>쓰기가 실제로 나갔으면 true. 실패 사유는 <see cref="DmdState.ErrorMessage"/> 에 남는다.</returns>
        public bool SetPressure(double pressure)
        {
            if (!State.Connected) { Fault("연결 안 됨"); return false; }
            SetWorkState(DmdWorkState.Set);

            // ★상한에 걸린 것은 <b>통신 실패가 아니다</b> — 우리가 일부러 막은 것이다.
            //   Explain() 으로 흘려보내면 화면에 "압력 설정 실패(ArgumentOutOfRangeException)" 이
            //   떠서 현장에서 배선·주소를 뒤지게 된다. 막은 사유를 그대로 올린다.
            if (!_cfg.TryMakeSetpointRaw(pressure, out ushort raw, out string? reject))
            {
                Fault("목표압력을 보내지 않았습니다 — " + reject);
                return false;
            }

            try { _client.WriteSetpointRaw(raw); }
            catch (Exception ex) { Fault(Explain("압력 설정", _cfg.PressureSetAddress, ex)); return false; }
            State.RawSetpoint = raw;

            // SV 를 래치할 틈을 준다 — 랩뷰는 두 쓰기가 다른 루프 반복이라 자연히 벌어져 있다.
            if (_cfg.WriteGapMs > 0) Thread.Sleep(_cfg.WriteGapMs);

            try { _client.WriteControl(true); }
            catch (Exception ex) { Fault(Explain("RUN", _cfg.ControlAddress, ex)); return false; }

            ConfirmApplied(pressure, raw);

            // 설정 후 다시 Read 상태로 복귀(폴링 유지)
            if (_readLoop != null && !_readLoop.IsCompleted) SetWorkState(DmdWorkState.Read);
            return true;
        }

        /// <summary>
        /// 쓰기 성공 ≠ 반영. 쓰기 주소 0·1 은 write-only 라 되읽을 수 없다.
        ///
        /// <para>★여기서 확인하는 것은 <b>RUN 이 걸렸는가</b> 하나다. 목표에 도달했는지는
        /// 여기서 못 본다 — 장비는 SV 까지 <b>최대 15초</b>를 쓰고, 그 판정은 폴링 루프
        /// (<see cref="WatchArrival"/>)가 이어서 한다.</para>
        ///
        /// <para>예전에는 52번을 "SV 되읽기" 로 알고 쓴 값과 대조했다. 52 는 <b>에러 상태</b>라
        /// 정상일 때 늘 0 이고, 그 0 을 "SV 가 안 들어갔다" 로 읽어 LOCAL/REMOTE 를 뒤졌다
        /// (2026-09-21 10호기). SV 는 되읽을 수 없으므로 <see cref="DmdState.LastSetpoint"/> 에
        /// 기억해 둘 뿐이다.</para>
        /// </summary>
        private void ConfirmApplied(double pressure, ushort rawWrote)
        {
            bool running = false, alarm = false, readOk = false;
            ushort rawRun = 0, rawErr = 0;

            for (int i = 0; i < Math.Max(1, ConfirmTries); i++)
            {
                Thread.Sleep(ConfirmIntervalMs);
                try
                {
                    rawRun  = _client.ReadHolding(_cfg.RunStateAddress, 1)[0];
                    rawErr  = _client.ReadHolding(_cfg.ErrorStateAddress, 1)[0];
                    running = rawRun != 0;
                    alarm   = rawErr != 0;
                    readOk  = true;
                }
                catch { continue; }   // 되읽기 실패는 쓰기 실패가 아니다 — 다시 본다
                if (running) break;
            }

            State.Value       = pressure;
            State.LastSetpoint = pressure;

            // 한 번도 못 읽었으면 단정하지 않는다 — 쓰기는 나갔다
            if (!readOk) { State.HasError = false; Notify(); return; }

            State.Running     = running;
            State.DeviceAlarm = alarm;

            if (alarm)
            {
                // 에러가 남아 있으면 RUN 도 떨어진다. 해제는 RUN 재전송이므로 그 말을 그대로 한다.
                Fault($"장비 에러 상태입니다({_cfg.ErrorStateAddress}번=1). " +
                      "RUN 중 15초 안에 목표압력에 도달하지 못하면 장비가 운전을 멈춥니다 — " +
                      "진공원·배관 누설·목표값을 확인한 뒤 [Set Value] 를 다시 누르면 해제됩니다.");
                return;
            }

            if (!running)
            {
                // 쓰기 주소를 믿어도 되는 장비인지 <b>연결당 한 번</b> 가리고, 그 결과를 기억한다.
                // 기억하지 않으면 두 번째 실패부터 다시 "갈래가 둘" 이라고 말해, 이미 지워진
                // 갈래를 현장에서 또 뒤지게 된다(2026-09-22).
                if (_cfg.WriteProbeAddress != 0 && !_writeProbed)
                {
                    _writeProbed = true;
                    try
                    {
                        string r = _client.ProbeWriteValidation(_cfg.WriteProbeAddress);
                        _writeAddrVerified = r.StartsWith("거절");
                        _writeProbeNote    = $"없는 주소 {_cfg.WriteProbeAddress} 에 0 쓰기 → {r}";
                    }
                    catch { /* 진단 실패가 판정을 막지 않는다 */ }
                }

                Fault(DescribeStop(pressure, rawWrote, rawRun, rawErr, _cfg,
                                   _writeAddrVerified, _writeProbeNote));
                return;
            }

            // RUN 은 걸렸다. 도달 여부는 폴링이 지켜본다.
            _arriveTarget  = pressure;
            _arriveStarted = Environment.TickCount64;
            _arriveWarned  = false;

            State.HasError = false;
            Notify();
        }

        // ── 도달 감시 ───────────────────────────────────────────────────────
        // 장비는 SV 도달에 최대 15초를 쓰고, 못 미치면 스스로 에러를 세우고 멈춘다.
        // 그 15초를 [Set Value] 안에서 붙잡고 기다리면 화면이 그만큼 굳으므로 폴링에 맡긴다.
        private double _arriveTarget;
        private long   _arriveStarted;     // 0 = 감시 안 함
        private bool   _arriveWarned;

        /// <summary>장비가 15초 알람을 세우기 전에 먼저 알린다.</summary>
        public int ArrivalWarnMs { get; set; } = 12_000;

        /// <summary>도달 허용 오차[kPa] = 20Pa.</summary>
        public double ArrivalToleranceKpa { get; set; } = 0.02;

        private void WatchArrival()
        {
            if (_arriveStarted == 0) return;

            // 도달했으면 감시를 끝낸다.
            if (Math.Abs(State.Pressure - _arriveTarget) <= ArrivalToleranceKpa)
            {
                _arriveStarted = 0;
                return;
            }

            // 장비가 먼저 멈췄거나 에러를 세웠으면 그쪽이 말한다 — 중복 경고하지 않는다.
            if (State.DeviceAlarm || !State.Running) { _arriveStarted = 0; return; }

            if (_arriveWarned || Environment.TickCount64 - _arriveStarted < ArrivalWarnMs) return;

            _arriveWarned = true;
            State.ErrorMessage =
                $"목표 {_arriveTarget * 1000:F0}Pa 에 아직 못 미칩니다(현재 {State.Pressure * 1000:F0}Pa). " +
                "장비는 15초에서 에러를 세우고 운전을 멈춥니다 — 진공원과 배관 누설을 확인하세요.";
            Notify();
        }

        /// <summary>
        /// RUN 을 보냈는데 STOP 으로 남았을 때.
        ///
        /// <para>★쓴 값이 들어갔는지는 <b>확인할 길이 없다</b> — SV(1번)도 RUN 명령(0번)도 write-only 고,
        /// 52번은 SV 되읽기가 아니라 에러 상태다. 예전에는 52번을 쓴 값과 대조해 "LOCAL 모드다/아니다"
        /// 를 단정했는데, 52 는 정상일 때 늘 0 이라 <b>항상 "원격 쓰기를 무시한다"</b> 로 기울었다
        /// (2026-09-21 10호기에서 그 오진으로 하루를 썼다).</para>
        ///
        /// <para>그래서 단정하지 않고, 에러가 아닌 채로 STOP 인 경우에 실제로 남는 원인만 적는다.
        /// 원시값을 같이 남긴다 — 원격으로 로그만 받아 볼 때 판단 근거가 이것뿐이다.</para>
        /// </summary>
        /// <param name="writeVerified">
        /// 쓰기 주소를 믿어도 되는 장비인가. null 이면 아직 안 가렸다는 뜻이고, 그때만 갈래를 둘 다 적는다.
        /// 가려진 뒤에도 둘 다 적으면 이미 지워진 갈래를 현장에서 또 뒤진다.
        /// </param>
        public static string DescribeStop(double wroteKpa, ushort rawWrote, ushort rawRun,
                                          ushort rawErr, DmdConfig cfg,
                                          bool? writeVerified = null, string probeNote = "")
        {
            // 스케일이 미확정이라 "몇 Pa 를 보냈다" 는 말은 아직 반쪽이다 — 두 해석을 같이 적어야
            // 나중에 압력계로 가린 뒤 이 로그를 소급해서 읽을 수 있다.
            string wrote = $"{wroteKpa * 1000:F1}Pa({cfg.DescribeRaw(rawWrote)})";
            string raw   = $"[쓰기 {cfg.PressureSetAddress}번={rawWrote}, {cfg.ControlAddress}번=1 · " +
                           $"되읽기 {cfg.RunStateAddress}번={rawRun}(RUN상태), {cfg.ErrorStateAddress}번={rawErr}(에러)]";

            string head = $"목표압력 {wrote} 과 RUN 을 보냈지만 장비는 STOP 입니다(에러도 아닙니다). {raw} " +
                          "읽기는 정상입니다 — PV 가 움직인다면 51번 주소와 스케일은 맞는 것입니다. ";
            string note = string.IsNullOrEmpty(probeNote) ? "" : $" [쓰기검증] {probeNote}.";

            // 쓰기 주소가 실재함이 확인됐다 — 명령은 닿고 있으므로 장비가 거부하는 것이다.
            if (writeVerified == true)
                return head +
                       "쓰기 주소도 검증됐습니다: 이 장비는 없는 주소를 거절하므로, " +
                       $"{cfg.ControlAddress}번·{cfg.PressureSetAddress}번이 받아들여졌다는 것은 그 둘이 실재한다는 뜻입니다. " +
                       "★통신·주소는 전부 정상이고 명령은 장비에 닿고 있습니다 — 장비가 RUN 을 거부하는 조건을 보세요: " +
                       "진공원·펌프가 돌고 있습니까(레귤레이터는 조절할 공급이 없으면 RUN 을 안 받습니다), " +
                       "전면에 인터록·알람이 있습니까, 목표값이 허용 범위 안입니까." + note;

            // 아무 주소나 받는 장비다 — 응답은 증거가 못 된다.
            if (writeVerified == false)
                return head +
                       "★이 장비는 <b>없는 주소에도 정상 응답</b>합니다 — FC06 응답은 아무 증거도 아닙니다. " +
                       $"{cfg.ControlAddress}번이 정말 RUN 인지부터 다시 확인해야 합니다(랩뷰 쓰기 블록의 주소 상수 또는 장비 매뉴얼)." + note;

            return head +
                   "남은 갈래는 둘입니다 — " +
                   "① 장비가 RUN 을 받을 조건이 아니다: 전면 인터록·알람, 공급 압력, 허용 범위 밖의 목표값. " +
                   $"② 쓰기 주소 {cfg.ControlAddress}번이 이 장비의 RUN 이 아니다. " +
                   "★쓰기 쪽은 응답만으로 확인되지 않습니다 — SV도 RUN도 write-only 라 되읽을 수 없고, " +
                   "FC06 은 주소가 틀려도 정상 응답할 수 있습니다. " +
                   "MeniscusConfig.json 의 WriteProbeAddress 에 '없는 것으로 확인된 주소'를 적으면 이 갈래를 가릅니다.";
        }

        /// <summary>
        /// 쓰기 실패를 사람이 읽을 말로 바꾼다.
        ///
        /// <para>NModbus 의 <c>SlaveException.Message</c> 는 영문 규격 설명을 여섯 줄 쏟아낸다
        /// ("For a controller with 100 registers, the PDU addresses…"). 화면에 그게 그대로
        /// 뜨면 무엇을 해야 하는지 알 수 없다. 정작 필요한 정보는 <b>어느 주소에 무엇을 쓰려다
        /// 거절당했는가</b>와, Illegal Data Address 는 배선이 아니라 <b>주소가 틀린 것</b>이라는
        /// 사실 둘뿐이다(2026-09-08 11호기).</para>
        /// </summary>
        private static string Explain(string what, ushort address, Exception ex)
        {
            if (ex is NModbus.SlaveException se && se.SlaveExceptionCode == 2)
                return $"{what} 실패 — 장비에 주소 {address}(0x{address:X4}) 가 없습니다(Illegal Data Address). " +
                       "배선·통신은 정상입니다. MeniscusConfig.json 의 주소가 다른 호기에서 옮겨 적은 " +
                       "placeholder 인지 확인하세요 — Tools\\SerialScan 의 3_SweepAddresses 로 " +
                       "실제 쓸 수 있는 주소를 먼저 찾아야 합니다.";

            if (ex is NModbus.SlaveException se2)
                return $"{what} 실패 — 장비가 거절했습니다(Modbus 예외 {se2.SlaveExceptionCode}, 주소 {address}).";

            // 포트는 열렸는데 대답이 없다 = 그 포트에 이 장치가 없거나, 통신 규격(보레이트·UnitId·
            // 배선 극성)이 다르다. '연결됨' 은 포트가 열렸다는 뜻뿐이라 여기서 짚어 준다.
            if (ex is TimeoutException)
                return $"{what} 실패 — 응답 없음(timeout, 주소 {address}). 포트는 열렸지만 장비가 대답하지 않습니다. " +
                       "전용 툴로는 읽힌다면 그 툴의 COM·보레이트·UnitId 와 MeniscusConfig.json 을 대조하고, " +
                       "두 프로그램이 같은 포트를 동시에 쓰고 있지 않은지 확인하세요(한 포트는 한 프로그램만 씁니다).";

            return $"{what} 실패({ex.GetType().Name}): {ex.Message}";
        }

        // ── 자가진단 ─────────────────────────────────────────────────────
        //
        // ★설비 앞에서 시간이 녹은 이유는 코드가 없어서가 아니라, 어느 가설이 맞는지를 그 자리에서
        //   가릴 수 없어서였다. 9/21~9/22 에 손으로 하던 판정 순서 — 포트가 대답하는가 → 어느 주소가
        //   사는가 → 쓰기 응답을 믿어도 되는가 → 작은 SV 로는 RUN 이 걸리는가 — 를 한 번에 돌리고
        //   결론을 한 줄로 낸다. 설비가 잡히면 1분이면 끝나야 한다.

        /// <summary>
        /// 진단이 RUN 시험에 쓸 SV 의 raw 값.
        ///
        /// <para>스케일이 미확정이라 "몇 Pa" 로는 시험값을 정할 수 없다 — 확실한 것은 raw 뿐이다.
        /// 500 은 어느 해석으로 읽어도 50~500Pa 라 양쪽 다 장비 범위 안이고, 그래서 "값이 커서
        /// 거부당한 것" 이라는 갈래를 지울 수 있다.</para>
        /// </summary>
        public ushort DiagnoseSetpointRaw { get; set; } = 500;

        /// <summary>RUN 전환을 기다리는 시간 [ms]. 압력 도달(최대 15초)을 기다리는 것이 아니다.</summary>
        public int DiagnoseRunWaitMs { get; set; } = 3000;

        /// <summary>
        /// 통신부터 RUN 까지 순서대로 짚고 <b>판정 한 줄</b>로 끝낸다.
        /// </summary>
        /// <param name="allowWrites">
        /// false 면 읽기만 한다. true 면 쓰기 검증과 RUN 시험까지 한다 — 장비를 잠깐 돌리므로
        /// 정비 권한에서만 부를 것. 시험 끝에는 반드시 STOP 을 보낸다.
        /// </param>
        public IReadOnlyList<string> Diagnose(bool allowWrites)
        {
            var r = new List<string>
            {
                $"DMD 자가진단 — {_cfg.ComPort} @ {_cfg.BaudRate} · UnitId {_cfg.UnitId} · " +
                $"맵 RUN={_cfg.ControlAddress}/SV={_cfg.PressureSetAddress}, " +
                $"상태={_cfg.RunStateAddress}/PV={_cfg.PressureReadAddress}/에러={_cfg.ErrorStateAddress} · " +
                (allowWrites ? "쓰기 시험 포함" : "읽기만")
            };

            if (!State.Connected)
            {
                r.Add("연결 안 됨 — 포트가 열리지 않았습니다. AppConfig.json 의 DriverMode.Meniscus 와 "
                      + "MeniscusConfig.json 의 ComPort 를 먼저 보세요.");
                return r;
            }

            // ① 어느 주소가 어느 함수코드로 대답하는가
            string probe;
            try { probe = _client.Probe(); }
            catch (Exception ex) { probe = $"진단 실패({ex.GetType().Name})"; }
            r.Add("① 읽기 스캔 — " + probe);

            // ② 지금 값
            ushort runNow = 0, errNow = 0;
            try
            {
                runNow = _client.ReadHolding(_cfg.RunStateAddress, 1)[0];
                ushort pv = _client.ReadHolding(_cfg.PressureReadAddress, 1)[0];
                errNow = _client.ReadHolding(_cfg.ErrorStateAddress, 1)[0];
                r.Add($"② 현재 상태 — RUN={runNow} · PV={_cfg.DescribeRaw(pv)} · 에러={errNow}");
            }
            catch (Exception ex)
            {
                r.Add($"② 현재 상태 — 읽기 실패({ex.GetType().Name}). 회선·UnitId 부터입니다 — "
                      + "주소가 문제라면 무응답이 아니라 '예외2' 가 납니다.");
                return r;
            }

            if (!allowWrites)
            {
                r.Add("③~⑤ 쓰기 시험은 하지 않았습니다. 정비 권한에서 누르면 RUN 까지 가립니다.");
                return r;
            }

            // ③ 쓰기 응답을 믿어도 되는 장비인가
            if (_cfg.WriteProbeAddress != 0)
            {
                string v;
                try { v = _client.ProbeWriteValidation(_cfg.WriteProbeAddress); }
                catch (Exception ex) { v = ex.GetType().Name; }
                // 여기서 가린 결과를 [Set Value] 실패 설명이 그대로 쓴다 — 같은 검증을 두 번 하지 않는다.
                _writeProbed = true;
                _writeAddrVerified = v.StartsWith("거절");
                _writeProbeNote = $"없는 주소 {_cfg.WriteProbeAddress} 에 0 쓰기 → {v}";
                r.Add($"③ 쓰기 주소 검증 — {_writeProbeNote}. " + (_writeAddrVerified == true
                    ? $"주소를 검사하는 장비입니다 — {_cfg.ControlAddress}·{_cfg.PressureSetAddress}번이 "
                      + "받아들여진다는 것이 곧 그 둘이 실재한다는 증거입니다."
                    : "없는 주소에도 정상 응답합니다 — FC06 응답은 아무 증거도 되지 못합니다."));
            }
            else
            {
                r.Add("③ 쓰기 주소 검증 — 건너뜀(WriteProbeAddress 가 0). "
                      + "읽기 스캔에서 없는 것으로 확인된 주소를 적어 두면 이 갈래가 갈립니다.");
            }

            // ④ 제조사 소스의 '구형0->신형1' 주석이 이 장비에 해당하는가.
            //    쓰는 값은 0 이라, 신형이면 SV=0(무해)이고 구형이면 없는 주소라 거절된다.
            ushort newMap = (ushort)(_cfg.PressureSetAddress + 1);
            if (_writeAddrVerified == true)
            {
                string nm;
                try { nm = _client.ProbeWriteValidation(newMap); }
                catch (Exception ex) { nm = ex.GetType().Name; }
                r.Add($"④ 신형 맵 갈래 — 주소 {newMap} 에 0 쓰기 → {nm}. " + (nm.StartsWith("거절")
                    ? $"{newMap}번은 없습니다. 지금 맵이 맞습니다 — 제조사 소스의 '구형0->신형1' 주석은 이 장비 얘기가 아닙니다."
                    : $"{newMap}번도 존재합니다. 이 장비가 신형 맵(RUN={_cfg.PressureSetAddress}, SV={newMap})일 가능성이 남습니다."));
            }
            else
            {
                r.Add($"④ 신형 맵 갈래 — 건너뜀. 주소를 검사하지 않는(또는 확인 안 된) 장비에서는 "
                      + $"{newMap}번이 받아들여져도 아무 뜻이 없습니다.");
            }

            // ⑤ 작은 SV 로는 RUN 이 걸리는가 — 값(스케일) 갈래를 가른다
            try
            {
                _client.WriteSetpointRaw(DiagnoseSetpointRaw);
                if (_cfg.WriteGapMs > 0) Thread.Sleep(_cfg.WriteGapMs);
                _client.WriteControl(true);
            }
            catch (Exception ex)
            {
                r.Add($"⑤ RUN 시험 — 쓰기 실패({ex.GetType().Name}): {ex.Message}");
                return r;
            }

            bool ran = false;
            ushort runAfter = runNow, errAfter = errNow;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < DiagnoseRunWaitMs)
            {
                Thread.Sleep(Math.Max(20, ConfirmIntervalMs));
                try
                {
                    runAfter = _client.ReadHolding(_cfg.RunStateAddress, 1)[0];
                    errAfter = _client.ReadHolding(_cfg.ErrorStateAddress, 1)[0];
                }
                catch { continue; }
                if (runAfter != 0) { ran = true; break; }
            }
            r.Add($"⑤ RUN 시험 — SV {_cfg.DescribeRaw(DiagnoseSetpointRaw)} + RUN, "
                  + $"{sw.ElapsedMilliseconds}ms 뒤 RUN={runAfter} 에러={errAfter}");

            try { _client.WriteControl(false); r.Add("   시험 종료 — STOP 을 보냈습니다."); }
            catch { r.Add("   시험 종료 — STOP 쓰기에 실패했습니다. 장비 상태를 직접 확인하세요."); }

            r.Add("판정 — " + Verdict(ran, errAfter != 0, _writeAddrVerified));
            return r;
        }

        /// <summary>
        /// 진단 결과를 <b>다음에 할 일 한 문장</b>으로 바꾼다. 통신에서 떼어 두어 장비 없이 시험한다.
        /// </summary>
        public static string Verdict(bool ran, bool alarm, bool? writeVerified)
        {
            if (ran)
                return "작은 SV 에서는 RUN 이 걸립니다. 통상값(수백~1,600Pa)에서 안 걸렸다면 원인은 "
                     + "값의 크기, 즉 스케일입니다 — 실제 압력계로 PV 를 대조해 PressureScale 을 확정하고 "
                     + "MaxSetpointRaw 를 그에 맞게 올리세요.";

            if (alarm)
                return "RUN 은 들어갔고 장비가 에러를 세웠습니다 — 통신·주소·값은 정상이고 압력을 "
                     + "못 만든 것입니다. 진공원·펌프 가동과 배관 누설을 보세요. 해제는 RUN 재전송입니다.";

            if (writeVerified == false)
                return "RUN 도 에러도 서지 않았는데, 이 장비는 없는 주소에도 응답합니다 — 쓰기 응답이 "
                     + "증거가 못 되므로 RUN 주소부터 다시 확인해야 합니다.";

            return "작은 SV 에서도 RUN 이 안 걸리고 에러도 없습니다 — 값 문제가 아닙니다. "
                 + "장비가 RUN 을 거부하는 조건을 보세요: 진공원·펌프 미가동, 전면 인터록 또는 LOCAL, 래치된 알람. "
                 + "매뉴얼상 Modbus 맵은 네 개뿐이라 '아직 못 찾은 원격 허가 레지스터' 는 없습니다.";
        }

        /// <summary>
        /// 앱 종료 — 랩뷰 "DMD Stop"(Func06: 주소 0 = 0) 처럼 압력 제어를 멈추고 연결을 닫는다.
        /// </summary>
        public void Shutdown()
        {
            // 폴링부터 세운다 — 진행 중인 읽기가 포트 락을 쥐고 있으면 아래 STOP 쓰기가 그만큼 더 기다린다.
            try { _cts?.Cancel(); } catch { }

            // 한 번도 대답하지 않은 장비에는 STOP 을 쓰지 않는다. 응답이 없는 포트에 쓰면 타임아웃을
            // 고스란히 기다리게 되어 <b>앱 종료가 그만큼 늦어진다</b> — 2026-09-16 10호기에서 음압
            // 시험 중 "종료 누르면 10초" 로 나타났다(DMD 무응답 상태로 쓰기·재시도 대기).
            if (State.Connected && !State.HasError)
            {
                try { _client.WriteControl(false); } catch { /* 종료 중 — 막지 않는다 */ }
            }
            Stop();
        }

        /// <summary>DMD Stop : 폴링 정지 + 연결 해제.</summary>
        public void Stop()
        {
            SetWorkState(DmdWorkState.Stop);
            try { _cts?.Cancel(); _readLoop?.Wait(500); } catch { }
            _client.Close();
            State.Connected = false;
            Notify();
        }

        // ---- 내부 ----
        private void SetWorkState(DmdWorkState s) { State.WorkState = s; Notify(); }
        private void Fault(string msg) { State.HasError = true; State.ErrorMessage = msg; Notify(); }
        private void Notify() => StateChanged?.Invoke(State);

        public void Dispose() { Stop(); _cts?.Dispose(); _client.Dispose(); }
    }
}
