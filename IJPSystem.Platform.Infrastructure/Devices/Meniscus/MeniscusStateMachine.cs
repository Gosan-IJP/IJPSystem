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
        private bool _probed;   // 읽기 실패 진단은 연결당 한 번만(폴링마다 훑으면 포트를 붙잡는다)

        public DmdState State { get; } = new DmdState();

        /// <summary>압력/상태 갱신 알림(UI 바인딩용).</summary>
        public event Action<DmdState>? StateChanged;

        /// <summary>압력 폴링 주기 [ms].</summary>
        public int PollIntervalMs { get; set; } = 200;

        /// <summary>읽기가 실패하는 동안의 폴링 주기 [ms] — 무응답 포트를 계속 두드리지 않는다.</summary>
        public int FaultPollIntervalMs { get; set; } = 2000;

        /// <summary>
        /// [Set Value] 뒤 RUN·SV 를 다시 읽어 볼 횟수와 간격. 장비가 STOP → RUN 으로 넘어가는
        /// 시간을 기다린다 — 쓰자마자 한 번만 읽으면 넘어가는 중인 장비를 STOP 으로 판정한다.
        /// </summary>
        public int ConfirmTries      { get; set; } = 5;
        public int ConfirmIntervalMs { get; set; } = 100;

        /// <summary>SV 되읽기 허용 오차[kPa] = 0.5Pa. 장비 분해능은 0.1Pa 다.</summary>
        private const double SetpointToleranceKpa = 0.0005;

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
                        State.Pressure = _client.ReadPressure();
                        // RUN 상태도 같이 읽는다(주소 50). 화면 램프가 명령이 아니라 실물을
                        // 비추게 하려면 폴링이 이 값을 들고 와야 한다.
                        try { State.Running = _client.ReadRunning(); } catch { /* 압력 읽기는 살린다 */ }
                        State.HasError = false;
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

            try { _client.WriteControl(true); }
            catch (Exception ex) { Fault(Explain("RUN", _cfg.ControlAddress, ex)); return false; }

            ConfirmApplied(pressure);

            // 설정 후 다시 Read 상태로 복귀(폴링 유지)
            if (_readLoop != null && !_readLoop.IsCompleted) SetWorkState(DmdWorkState.Read);
            return true;
        }

        /// <summary>
        /// 쓰기 성공 ≠ 반영. 쓰기 주소 0·1 은 write-only 라 되읽을 수 없으므로
        /// 상태(주소 50)와 SV 되읽기(주소 52)로 확인한다.
        ///
        /// <para>RUN 이 아니면 SV 를 보기 전에 그 이유부터 말한다 — STOP 인 장비는 SV 를 0 으로
        /// 돌려줄 수 있어(실측 확인 안 됨), 그때 "스케일 또는 주소를 확인하라" 고 하면 맞춰 놓은 주소를
        /// 다시 뒤지게 된다. STOP 의 원인 가르기는 <see cref="DescribeStop"/>.</para>
        /// </summary>
        private void ConfirmApplied(double pressure)
        {
            bool running = false, readOk = false;
            double echoed = double.NaN;
            ushort rawRun = 0, rawSv = 0;

            for (int i = 0; i < Math.Max(1, ConfirmTries); i++)
            {
                Thread.Sleep(ConfirmIntervalMs);
                try
                {
                    rawRun  = _client.ReadHolding(_cfg.RunStateAddress, 1)[0];
                    rawSv   = _client.ReadHolding(_cfg.SetpointReadAddress, 1)[0];
                    running = rawRun != 0;
                    echoed  = _cfg.ToPressure(rawSv);
                    readOk  = true;
                }
                catch { continue; }   // 되읽기 실패는 쓰기 실패가 아니다 — 다시 본다
                if (running && Math.Abs(echoed - pressure) <= SetpointToleranceKpa) break;
            }

            // 한 번도 못 읽었으면 단정하지 않는다 — 값은 쓴 그대로 둔다
            if (!readOk) { State.Value = pressure; State.HasError = false; Notify(); return; }

            State.Value   = echoed;
            State.Running = running;

            string wrote = $"{pressure * 1000:F0}Pa";
            string got   = $"{echoed * 1000:F0}Pa";

            if (!running)
                Fault(DescribeStop(pressure, echoed, _cfg.ToRaw(pressure), rawRun, rawSv, _cfg));
            else if (Math.Abs(echoed - pressure) > SetpointToleranceKpa)
                Fault($"목표압력이 반영되지 않았습니다 — 쓴 값 {wrote}, 장비 값 {got}. " +
                      "장비는 RUN 상태입니다. 스케일 또는 주소를 확인하세요.");
            else
            {
                State.HasError = false;
                Notify();
            }
        }

        /// <summary>
        /// RUN 을 보냈는데 STOP 으로 남았을 때 — <b>장비가 쓰기를 받았는지</b>로 원인을 가른다.
        ///
        /// <para>쓰기 방식은 랩뷰와 같다(Data Acquisition Server.vi 도 Write Single Holding Register = FC06,
        /// 2026-09-14 확인). 그러니 남은 갈래는 둘이다.
        /// SV 되읽기(52번)가 쓴 값과 같으면 장비는 원격 쓰기를 받았고 RUN 만 거부한 것 → 장비 쪽(알람·인터록·공급원).
        /// 다르면 쓰기 자체가 반영되지 않은 것 → LOCAL 모드 등 원격 쓰기를 막는 설정.
        /// 목표가 0Pa 이면 되읽기도 0 이라 두 갈래를 가를 수 없다(2026-09-14 10호기가 그랬다).</para>
        ///
        /// <para>원시값을 같이 남긴다 — 원격으로 로그만 받아 볼 때 판단 근거가 이것뿐이다.</para>
        /// </summary>
        public static string DescribeStop(double wroteKpa, double echoedKpa, ushort rawWrote, ushort rawRun,
                                          ushort rawSv, DmdConfig cfg)
        {
            string wrote = $"{wroteKpa * 1000:F1}Pa";
            string got   = $"{echoedKpa * 1000:F1}Pa";
            string raw   = $"[쓰기 {cfg.PressureSetAddress}번={rawWrote}, {cfg.ControlAddress}번=1 · " +
                           $"되읽기 {cfg.RunStateAddress}번={rawRun}, {cfg.SetpointReadAddress}번={rawSv}]";

            if (Math.Abs(wroteKpa) <= SetpointToleranceKpa)
                return $"목표압력 0Pa 과 RUN 을 보냈지만 장비는 STOP 입니다. {raw} " +
                       "목표가 0 이면 되읽기도 0 이라 장비가 쓰기를 받았는지 가를 수 없습니다 — " +
                       "0 이 아닌 평소 값으로 [Set Value] 를 한 번 더 눌러 주세요.";

            if (Math.Abs(echoedKpa - wroteKpa) <= SetpointToleranceKpa)
                return $"목표압력 {wrote} 은 장비에 들어갔지만(되읽기 {got}) RUN 은 거부됐습니다. {raw} " +
                       "통신·주소·쓰기 방식은 정상이고 장비가 원격 쓰기도 받고 있습니다 — 원인은 장비 쪽입니다: " +
                       "전면 알람·인터록·공급압(에어/진공원)·RUN 허가 조건을 확인하세요.";

            return $"목표압력 {wrote} 과 RUN 을 보냈고 장비가 응답했지만 아무것도 반영되지 않았습니다(되읽기 {got}). {raw} " +
                   "장비가 원격 쓰기를 무시하는 상태로 보입니다 — 전면 LOCAL/REMOTE 가 REMOTE 인지, " +
                   "원격 제어 허가 설정을 확인하세요(쓰기 방식은 랩뷰와 같은 FC06 입니다). " +
                   "단 STOP 일 때 SV 를 0 으로 돌려주는 장비라면 이 판정은 확정이 아닙니다.";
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
