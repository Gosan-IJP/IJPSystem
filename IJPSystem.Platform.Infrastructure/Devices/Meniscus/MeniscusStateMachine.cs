using System;
using System.Threading;
using System.Threading.Tasks;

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

            try { _client.WritePressureSetpoint(pressure); }
            catch (Exception ex) { Fault(Explain("압력 설정", _cfg.PressureSetAddress, ex)); return false; }

            // SV 를 래치할 틈을 준다 — 랩뷰는 두 쓰기가 다른 루프 반복이라 자연히 벌어져 있다.
            if (_cfg.WriteGapMs > 0) Thread.Sleep(_cfg.WriteGapMs);

            try { _client.WriteControl(true); }
            catch (Exception ex) { Fault(Explain("RUN", _cfg.ControlAddress, ex)); return false; }

            ConfirmApplied(pressure);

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
        private void ConfirmApplied(double pressure)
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

                Fault(DescribeStop(pressure, _cfg.ToRaw(pressure), rawRun, rawErr, _cfg,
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
            string wrote = $"{wroteKpa * 1000:F1}Pa";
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
