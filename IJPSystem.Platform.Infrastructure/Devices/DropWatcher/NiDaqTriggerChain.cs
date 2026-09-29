using System;
using System.Runtime.InteropServices;
using System.Text;

namespace IJPSystem.Platform.Infrastructure.Devices.DropWatcher
{
    /// <summary>
    /// NI-DAQmx C API(nicaiu.dll) P/Invoke — 카운터 출력(펄스 생성)에 필요한 최소 표면.
    ///
    /// <b>관리형 API(NationalInstruments.DAQmx)를 쓰지 않는 이유</b>: 그 어셈블리는 .NET Framework
    /// 4.x 전용이라 net8.0 에서 참조할 수 없다(NI 는 .NET Core 지원 계획을 밝힌 바 없음).
    /// C API 는 헤더가 공개돼 있고 빌드 시점 의존성이 없어(DllImport 는 지연 바인딩) NI 미설치
    /// 개발 PC 에서도 컴파일된다 — Drivers.Vision 의 ImaqdxInterop 과 같은 전략.
    ///
    /// <b>P/Invoke 주의</b>:
    ///   · TaskHandle 은 DAQmx 8.9 부터 <c>void*</c> → 반드시 <see cref="IntPtr"/>. uint 로 쓰면 손상.
    ///   · 호출규약은 __stdcall (헤더의 <c>__CFUNC</c>).
    /// </summary>
    internal static class DaqmxInterop
    {
        private const string Dll = "nicaiu.dll";
        private const CallingConvention Conv = CallingConvention.StdCall;

        // ── 상수 (NIDAQmx.h) ──────────────────────────────────────────────────
        public const int Val_High        = 10192;   // 유휴 상태 High
        public const int Val_Low         = 10214;   // 유휴 상태 Low
        public const int Val_FiniteSamps = 10178;
        public const int Val_ContSamps   = 10123;
        public const int Val_Rising      = 10280;
        public const int Val_Falling     = 10171;

        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxCreateTask(string taskName, out IntPtr taskHandle);

        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxCreateCOPulseChanTicks(
            IntPtr taskHandle, string counter, string nameToAssignToChannel,
            string sourceTerminal, int idleState, int initialDelay, int lowTicks, int highTicks);

        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxCfgImplicitTiming(IntPtr taskHandle, int sampleMode, ulong sampsPerChan);

        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxCfgDigEdgeStartTrig(IntPtr taskHandle, string triggerSource, int triggerEdge);

        /// <param name="data">bool32 — 0/1.</param>
        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxSetStartTrigRetriggerable(IntPtr taskHandle, uint data);

        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxStartTask(IntPtr taskHandle);

        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxStopTask(IntPtr taskHandle);

        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxClearTask(IntPtr taskHandle);

        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxGetExtendedErrorInfo(StringBuilder errorString, uint bufferSize);

        // ── 진단용 엣지 카운터 ────────────────────────────────────────────────
        //
        // ★CO(펄스 출력) 태스크에는 "몇 발 나갔나" 를 묻는 속성이 없다.
        //   DAQmxGetWriteTotalSampPerChanGenerated 는 <b>버퍼에 쓴 샘플</b>을 세는 속성이라
        //   implicit timing 펄스열에는 해당되지 않고, 물어보면 실패한다(2026-09-29 실장에서 확인).
        //
        //   그래서 남는 카운터로 <b>엣지를 직접 센다</b>. 이것이 오실로스코프 없이
        //   "펄스가 오는가" 를 아는 유일한 방법이다.

        public const int Val_CountUp = 10128;

        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxCreateCICountEdgesChan(
            IntPtr taskHandle, string counter, string nameToAssignToChannel,
            int edge, uint initialCount, int countDirection);

        /// <summary>센 대상 단자. 지정하지 않으면 그 카운터의 기본 PFI 를 센다.</summary>
        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxSetCICountEdgesTerm(IntPtr taskHandle, string channel, string data);

        [DllImport(Dll, CallingConvention = Conv)]
        public static extern int DAQmxReadCounterScalarU32(
            IntPtr taskHandle, double timeout, out uint value, IntPtr reserved);

        /// <summary>
        /// CO 태스크가 <b>타임베이스의 어느 엣지를 세는지</b>. 지정하지 않으면 상승이다.
        ///
        /// <para>토출 펄스는 PCC 의 <b>오픈드레인</b> GP 출력이라(10K 풀업) 상승엣지가 느리다 —
        /// Meteor 기술노트가 "falling edge 로 트리거하라" 고 권한다. 상승으로 두면 못 세거나
        /// 지터가 생기고, 스트로브 지터는 방울이 흐려지는 것으로 나타난다.</para>
        /// </summary>
        [DllImport(Dll, CallingConvention = Conv, CharSet = CharSet.Ansi)]
        public static extern int DAQmxSetCOCtrTimebaseActiveEdge(IntPtr taskHandle, string channel, int data);

        // ── 오류 판정 ─────────────────────────────────────────────────────────
        // NIDAQmx.h: #define DAQmxFailed(error) ((error)<0)
        // 즉 음수만 실패이고 <b>양수는 경고</b>다. `!= 0` 으로 판정하면 정상 경고를 실패로 처리하게 된다.
        public static bool Failed(int status)  => status < 0;
        public static bool Warning(int status) => status > 0;

        /// <summary>마지막 오류의 상세 설명(채널명·원인 포함). 실패 시 빈 문자열.</summary>
        public static string LastError()
        {
            try
            {
                // 2048B 고정 버퍼 — 두 번 호출(길이 조회 후 할당) 관용구는 NI 문서에서 확인하지
                // 못했으므로 넉넉한 고정 버퍼로 간다. 잘리면 메시지 끝만 손실된다.
                var sb = new StringBuilder(2048);
                DAQmxGetExtendedErrorInfo(sb, (uint)sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        /// <summary>실패면 예외, 경고면 사유 반환(호출부가 로그로 남긴다), 정상이면 null.</summary>
        public static string? Check(string what, int status)
        {
            if (Failed(status))
                throw new InvalidOperationException($"DAQmx {what} 실패 ({status}): {LastError()}");
            return Warning(status) ? $"DAQmx {what} 경고 ({status}): {LastError()}" : null;
        }
    }

    /// <summary>
    /// NI-DAQmx 하드웨어 트리거 체인 구현.
    /// (LabVIEW "Pules Reducer.vi" — 4. Component/20_DAQ LED Trigger)
    ///
    /// 구성 (전장도면 2026-08-14 확정 — 10호기 실배선):
    ///   PCC2-E PL3-2 → 토출 펄스(PFI5) → [분주기 ctr1] CO Pulse Ticks, Continuous, 소스=PFI5
    ///                                       low+high=N 로 정확한 divide-by-N
    ///                       ↓ /Dev1/Ctr1InternalOutput
    ///                     [LED ctr0] CO Pulse Ticks, Finite 1펄스, 소스=100MHz, Retriggerable
    ///                       ↓ PFI12 <b>한 가닥</b>
    ///                       ├→ iCore 조명 DIGITAL INPUT+
    ///                       └→ DWC 카메라 OPTO IN+(PIN2)
    ///
    /// ★카메라 전용 카운터가 없다 — 조명 펄스를 그대로 나눠 쓴다. 그래서 스트로브 폭 하나가
    ///   방울 선명도와 카메라 트리거 인식을 동시에 결정한다
    ///   (<see cref="TriggerChainSettings.ValidateSharedPulseWidth"/> 참조).
    ///
    /// ※ 하드웨어 없이 작성했다 — 시그니처·상수는 NI 공개 헤더 기준이다.
    ///   첫 기동은 오실로스코프로 PFI12 파형을 확인할 것.
    /// </summary>
    public sealed class NiDaqTriggerChain : ITriggerChain
    {
        private readonly TriggerChainSettings _cfg;
        private readonly Action<string>? _log;

        private IntPtr _divider = IntPtr.Zero;
        private IntPtr _led     = IntPtr.Zero;
        private IntPtr _cam     = IntPtr.Zero;

        // 진단용 — 남는 카운터로 엣지를 센다. 실패해도 체인은 그대로 돈다.
        private IntPtr _diagIn  = IntPtr.Zero;   // 토출 펄스(분주기 입력) 그대로
        private IntPtr _diagOut = IntPtr.Zero;   // 분주기 출력

        public NiDaqTriggerChain(TriggerChainSettings cfg, Action<string>? log = null)
        {
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _log = log;
        }

        public bool    IsRunning            { get; private set; }
        public double  EffectiveFrameRateHz { get; private set; }
        public string? MarginWarning        { get; private set; }

        /// <summary>
        /// 지금까지 실제로 나간 펄스 수. <b>"기동됨" 과 "펄스가 온다" 는 다른 말이다</b> —
        /// 태스크는 입력이 하나도 없어도 멀쩡히 시작된다.
        ///
        /// <para>분주기가 <b>0</b> 이면 토출 펄스가 PFI 입력까지 안 온 것이다(헤드 FireOut 설정·배선).
        /// <b>늘고 있는데</b> 어둡다면 그다음이다(LED 전원·Enable 채널·정격전류).
        /// 스트로브 폭이 1µs 라 눈으로는 이 둘을 가를 수 없다.</para>
        /// </summary>
        public string? ActivityText()
        {
            if (!IsRunning) return null;

            string Count(IntPtr task, string name)
            {
                if (task == IntPtr.Zero) return $"{name} 못 셈";
                int st = DaqmxInterop.DAQmxReadCounterScalarU32(task, 1.0, out uint n, IntPtr.Zero);
                return DaqmxInterop.Failed(st) ? $"{name} 읽기 실패" : $"{name} {n}발";
            }

            // 입력과 출력을 <b>둘 다</b> 센다. 어느 칸에서 끊겼는지가 한 줄로 드러난다:
            //   입력 0        → 헤드가 펄스를 안 낸다(cfg FireOut)·배선
            //   입력만 늘어남 → 분주기가 안 돈다(카운터·단자 설정)
            //   둘 다 늘어남  → 신호는 LED 까지 갔다. 그다음은 조명 전원·Enable·전류
            return $"{Count(_diagIn, $"토출펄스({_cfg.SpitPulseTerminal})")} · " +
                   $"{Count(_diagOut, "분주기 출력")}";
        }

        public void Start(double spitFrequencyHz)
        {
            if (IsRunning) return;

            string? bad = _cfg.Validate();
            if (bad != null) throw new InvalidOperationException($"트리거 체인 설정 오류: {bad}");

            EffectiveFrameRateHz = _cfg.EffectiveFrameRate(spitFrequencyHz);
            if (EffectiveFrameRateHz <= 0)
                throw new InvalidOperationException("실촬영 주파수가 0 입니다. 토출 주파수/분주비를 확인하세요.");

            // 실장은 공유 펄스 폭 경고까지 함께 본다(가상은 광절연 입력이 없어 해당 없음).
            MarginWarning = _cfg.StartupWarning(spitFrequencyHz);

            try
            {
                BuildDivider();
                BuildRetriggerable(out _led, "LED", _cfg.LedCounter, _cfg.LedDelayUs, _cfg.LedWidthUs);

                // 10호기 실배선은 조명과 카메라가 PFI12 한 가닥을 병렬로 문다 — 카메라 전용 카운터가
                // 없다. 이때 Cam 태스크를 만들면 쓰지도 않는 카운터를 점유할 뿐이다.
                if (!_cfg.CamSharesLed)
                    BuildRetriggerable(out _cam, "Cam", _cfg.CamCounter, _cfg.CamDelayUs, _cfg.CamWidthUs);

                // ① 소비자(LED/Cam)를 먼저 arm — 트리거 대기 상태로 만든 뒤에
                Warn(DaqmxInterop.Check("StartTask(LED)", DaqmxInterop.DAQmxStartTask(_led)));
                if (_cam != IntPtr.Zero)
                    Warn(DaqmxInterop.Check("StartTask(Cam)", DaqmxInterop.DAQmxStartTask(_cam)));
                // ② 분주기를 켠다. 순서가 반대면 첫 트리거를 놓친다.
                Warn(DaqmxInterop.Check("StartTask(Divider)", DaqmxInterop.DAQmxStartTask(_divider)));

                IsRunning = true;

                // ③ 진단 카운터는 마지막에, 그리고 <b>실패해도 무시</b>한다 —
                //    이것 때문에 트리거 체인이 못 뜨면 본말이 뒤집힌다.
                //    입력 쪽은 분주기와 <b>같은 엣지</b>로 세야 한다 — 다른 엣지로 세면
                //    분주기가 못 보는 것을 세거나 그 반대가 되어, 숫자가 서로 안 맞는다.
                _diagIn  = TryBuildEdgeCounter(_cfg.DiagnosticInputCounter,  _cfg.SpitPulseTerminal,
                                               _cfg.SpitPulseEdgeValue, "진단-입력");
                _diagOut = TryBuildEdgeCounter(_cfg.DiagnosticOutputCounter, _cfg.DividerOutputTerminal(),
                                               DaqmxInterop.Val_Rising, "진단-출력");
            }
            catch
            {
                ClearTasks();   // 부분 생성분이 카운터를 점유한 채 남지 않게
                throw;
            }
        }

        /// <summary>훑을 입력 단자들. X-Series 는 PFI0~15 다.</summary>
        private const int ScanPfiCount = 16;

        /// <summary>단자 하나를 보는 시간. 1000Hz 토출이면 150ms 에 150발이라 넉넉하다.</summary>
        private const int ScanDwellMs = 150;

        public string? ScanInputs()
        {
            if (!IsRunning) return null;

            // 훑는 동안에는 진단 카운터를 비켜 준다 — 카운터를 겹쳐 쓰면 "리소스 사용 중" 이 난다.
            string counter = _cfg.DiagnosticInputCounter;
            if (string.IsNullOrWhiteSpace(counter)) return "훑을 카운터가 지정되어 있지 않습니다.";

            TryStop(_diagIn, "진단-입력");
            ClearOne(_diagIn);
            _diagIn = IntPtr.Zero;

            var hits = new List<string>();
            try
            {
                // ★먼저 <b>세는 기능 자체</b>가 사는지 본다. 이것 없이 "아무 데도 없다" 를 보고하면,
                //   훑기가 고장 났을 때도 똑같은 문장이 나와 배선을 뜯게 만든다.
                //   100MHz 타임베이스는 늘 돌고 있으므로 확실한 대조군이다(10ms 에 100만 발).
                if (!SelfTestCounter(counter, out string selfTest))
                    return $"훑기 자체가 동작하지 않습니다({selfTest}) — 이 결과는 믿을 수 없습니다.";

                foreach (int edge in new[] { DaqmxInterop.Val_Falling, DaqmxInterop.Val_Rising })
                {
                    string edgeName = edge == DaqmxInterop.Val_Falling ? "하강" : "상승";
                    for (int i = 0; i < ScanPfiCount; i++)
                    {
                        string term = $"/Dev1/PFI{i}";
                        IntPtr t = TryBuildEdgeCounter(counter, term, edge, "훑기");
                        if (t == IntPtr.Zero) continue;

                        System.Threading.Thread.Sleep(ScanDwellMs);
                        int st = DaqmxInterop.DAQmxReadCounterScalarU32(t, 1.0, out uint n, IntPtr.Zero);

                        TryStop(t, "훑기");
                        ClearOne(t);

                        if (!DaqmxInterop.Failed(st) && n > 0)
                            hits.Add($"PFI{i}({edgeName}) {n}발");
                    }
                }
            }
            catch (Exception ex) { return $"입력 훑기 실패: {ex.Message}"; }
            finally
            {
                // 원래 감시로 되돌린다.
                _diagIn = TryBuildEdgeCounter(counter, _cfg.SpitPulseTerminal,
                                              _cfg.SpitPulseEdgeValue, "진단-입력");
            }

            return hits.Count == 0
                ? $"PFI0~{ScanPfiCount - 1} 어디에도 펄스가 없습니다(양쪽 엣지 모두). " +
                  "세는 기능은 자체 점검을 통과했으므로 신호가 DAQ 까지 오지 않는 것입니다 — " +
                  "PCC 설정·배선 쪽이고, 소프트웨어로 더 볼 것이 없습니다."
                : "펄스가 잡힌 곳 — " + string.Join(" · ", hits);
        }

        /// <summary>
        /// 세는 기능이 사는지 확인한다. 늘 돌고 있는 <c>100MHzTimebase</c> 를 잠깐 세어 본다.
        /// <para>대조군이 없으면 "아무 데도 펄스가 없다" 와 "세지를 못한다" 가 같은 모양이 된다.</para>
        /// </summary>
        private bool SelfTestCounter(string counter, out string detail)
        {
            detail = "";
            IntPtr t = TryBuildEdgeCounter(counter, _cfg.TimebaseTerminal, DaqmxInterop.Val_Rising, "자체점검");
            if (t == IntPtr.Zero) { detail = "카운터를 만들지 못했습니다"; return false; }

            try
            {
                System.Threading.Thread.Sleep(10);      // 100MHz × 10ms = 100만 발
                int st = DaqmxInterop.DAQmxReadCounterScalarU32(t, 1.0, out uint n, IntPtr.Zero);

                if (DaqmxInterop.Failed(st)) { detail = "카운터를 읽지 못했습니다"; return false; }
                if (n == 0)                  { detail = "타임베이스조차 0 으로 셉니다"; return false; }

                detail = $"타임베이스 {n}발";
                return true;
            }
            finally { TryStop(t, "자체점검"); ClearOne(t); }
        }

        /// <summary>
        /// 남는 카운터로 <paramref name="terminal"/> 의 상승엣지를 센다. <b>진단 전용</b>이다.
        ///
        /// <para>실패하면 조용히 <see cref="IntPtr.Zero"/> 를 돌려준다 — 카운터가 모자라거나
        /// 이름이 다른 장비에서 이것 때문에 트리거 체인이 못 뜨면 본말이 뒤집힌다.</para>
        /// </summary>
        private IntPtr TryBuildEdgeCounter(string counter, string terminal, int edge, string name)
        {
            if (string.IsNullOrWhiteSpace(counter) || string.IsNullOrWhiteSpace(terminal))
                return IntPtr.Zero;

            IntPtr task = IntPtr.Zero;
            try
            {
                if (DaqmxInterop.Failed(DaqmxInterop.DAQmxCreateTask("DW_" + name, out task))) return IntPtr.Zero;

                if (DaqmxInterop.Failed(DaqmxInterop.DAQmxCreateCICountEdgesChan(
                        task, counter, "", edge, 0, DaqmxInterop.Val_CountUp)))
                { ClearOne(task); return IntPtr.Zero; }

                // 카운터의 기본 PFI 가 아니라 우리가 보려는 단자를 세게 한다.
                if (DaqmxInterop.Failed(DaqmxInterop.DAQmxSetCICountEdgesTerm(task, counter, terminal)))
                { ClearOne(task); return IntPtr.Zero; }

                if (DaqmxInterop.Failed(DaqmxInterop.DAQmxStartTask(task)))
                { ClearOne(task); return IntPtr.Zero; }

                return task;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"{name} 카운터를 만들지 못했습니다(진단만 못 합니다): {ex.Message}");
                ClearOne(task);
                return IntPtr.Zero;
            }
        }

        private static void ClearOne(IntPtr task)
        {
            if (task == IntPtr.Zero) return;
            try { DaqmxInterop.DAQmxClearTask(task); } catch { }
        }

        /// <summary>
        /// 분주기: 토출 펄스 자체를 타임베이스로 쓰는 CO Pulse Ticks.
        /// low+high = N 이므로 출력 주파수 = 입력/N (정확한 divide-by-N).
        /// initialDelay 는 <b>입력 펄스 단위</b> — 초기 불안정 방울을 건너뛴다.
        /// </summary>
        private void BuildDivider()
        {
            Warn(DaqmxInterop.Check("CreateTask(Divider)",
                DaqmxInterop.DAQmxCreateTask("DW_PulseDivider", out _divider)));

            // ★High·Low 는 <b>각각</b> 최소 2틱이어야 한다. 1 을 넣으면 채널 생성이 거부된다
            //   (-200077 … Requested 1, Minimum 2 — 2026-09-29 10호기 실장).
            //   High 를 2 로 두어도 상승엣지는 여전히 N 입력펄스마다 한 번이므로 분주비는 그대로다.
            int n = Math.Max(TriggerChainSettings.MinDivideRatio, _cfg.DivideRatio);
            const int high = TriggerChainSettings.MinPulseTicks;
            int low = n - high;

            Warn(DaqmxInterop.Check("CreateCOPulseChanTicks(Divider)",
                DaqmxInterop.DAQmxCreateCOPulseChanTicks(
                    _divider, _cfg.DividerCounter, "PulseDV",
                    _cfg.SpitPulseTerminal,                 // 토출 펄스를 타임베이스로
                    DaqmxInterop.Val_Low,
                    Math.Max(0, _cfg.InitialSkipPulses),
                    low, high)));

            // 토출 펄스는 오픈드레인 출력이라 상승엣지가 느리다(10K 풀업) — 기술노트가
            // 하강엣지를 권한다. 기본값(상승)으로 두면 못 세거나 지터가 생긴다.
            Warn(DaqmxInterop.Check("SetCOCtrTimebaseActiveEdge(Divider)",
                DaqmxInterop.DAQmxSetCOCtrTimebaseActiveEdge(
                    _divider, _cfg.DividerCounter, _cfg.SpitPulseEdgeValue)));

            Warn(DaqmxInterop.Check("CfgImplicitTiming(Divider)",
                DaqmxInterop.DAQmxCfgImplicitTiming(_divider, DaqmxInterop.Val_ContSamps, 1000)));
        }

        /// <summary>
        /// LED / Cam: 분주 출력을 Start Trigger 로 받는 재트리거 카운터. 트리거당 1펄스.
        /// </summary>
        private void BuildRetriggerable(out IntPtr task, string name, string counter,
                                        double delayUs, double widthUs)
        {
            task = IntPtr.Zero;
            Warn(DaqmxInterop.Check($"CreateTask({name})",
                DaqmxInterop.DAQmxCreateTask("DW_" + name, out task)));

            int highTicks = Math.Max(TriggerChainSettings.MinPulseTicks, _cfg.UsToTicks(widthUs));

            // 유휴 Low 에서 펄스는 "low 구간 → high 구간" 순으로 나가므로,
            // 트리거→상승엣지 지연 = initialDelay + lowTicks 다.
            // 따라서 지연은 전부 initialDelay 에 넣고 lowTicks 는 <b>최소값</b>으로 둔다.
            // (low=high 로 두면 펄스 폭만큼 지연이 더 붙어 스트로브 위상이 어긋난다)
            //
            // ★그 최소값은 1 이 아니라 2 다 — 1 은 DAQmx 가 거부한다(-200077).
            //   그만큼 상승엣지가 늦어지므로 지연에서 빼 위상을 맞춘다(100MHz 에서 20ns).
            const int lowTicks = TriggerChainSettings.MinPulseTicks;
            int delayTicks = Math.Max(0, _cfg.UsToTicks(delayUs) - lowTicks);

            Warn(DaqmxInterop.Check($"CreateCOPulseChanTicks({name})",
                DaqmxInterop.DAQmxCreateCOPulseChanTicks(
                    task, counter, name,
                    _cfg.TimebaseTerminal,                  // 고속 타임베이스로 미세 폭 확보
                    DaqmxInterop.Val_Low,
                    delayTicks, lowTicks, highTicks)));

            // 트리거당 1펄스
            Warn(DaqmxInterop.Check($"CfgImplicitTiming({name})",
                DaqmxInterop.DAQmxCfgImplicitTiming(task, DaqmxInterop.Val_FiniteSamps, 1)));

            Warn(DaqmxInterop.Check($"CfgDigEdgeStartTrig({name})",
                DaqmxInterop.DAQmxCfgDigEdgeStartTrig(
                    task, _cfg.DividerOutputTerminal(),
                    _cfg.TriggerOnRisingEdge ? DaqmxInterop.Val_Rising : DaqmxInterop.Val_Falling)));

            // ★ 이걸 빠뜨리면 첫 펄스만 나가고 이후 트리거가 전부 무시된다.
            //   증상이 "첫 프레임만 찍히고 멈춤" 이라 원인 추적이 매우 까다롭다.
            Warn(DaqmxInterop.Check($"SetStartTrigRetriggerable({name})",
                DaqmxInterop.DAQmxSetStartTrigRetriggerable(task, 1)));
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;

            // 진단 카운터는 먼저 내린다 — 세는 대상이 사라진 뒤에 읽을 일이 없게.
            TryStop(_diagIn,  "진단-입력");
            TryStop(_diagOut, "진단-출력");

            // 역순 — 트리거 공급부터 차단한다.
            TryStop(_divider, "Divider");
            TryStop(_cam, "Cam");
            TryStop(_led, "LED");

            ClearTasks();
            EffectiveFrameRateHz = 0;
            MarginWarning = null;
        }

        private void TryStop(IntPtr task, string name)
        {
            if (task == IntPtr.Zero) return;
            try { DaqmxInterop.DAQmxStopTask(task); }
            catch (Exception ex) { _log?.Invoke($"트리거 체인 {name} 정지 실패: {ex.Message}"); }
        }

        // 태스크를 Clear 하지 않으면 카운터가 점유된 채 남아 다음 기동이 "리소스 사용 중"으로 실패한다.
        private void ClearTasks()
        {
            foreach (var (t, n) in new[] { (_divider, "Divider"), (_cam, "Cam"), (_led, "LED"),
                                           (_diagIn, "진단-입력"), (_diagOut, "진단-출력") })
            {
                if (t == IntPtr.Zero) continue;
                try { DaqmxInterop.DAQmxClearTask(t); }
                catch (Exception ex) { _log?.Invoke($"트리거 체인 {n} 해제 실패: {ex.Message}"); }
            }
            _divider = _cam = _led = _diagIn = _diagOut = IntPtr.Zero;
        }

        private void Warn(string? warning)
        {
            if (!string.IsNullOrEmpty(warning)) _log?.Invoke(warning!);
        }

        public void Dispose()
        {
            Stop();
            ClearTasks();
        }
    }
}
