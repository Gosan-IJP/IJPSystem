using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Ttp.Meteor;   // PrinterInterfaceCLS(정적), eRET, eCFGPARAMEx, SigTypes, eCfgStringPool, eHEADPOWERSTATE, MeteorConsts

namespace IJPSystem.Platform.Infrastructure.Devices.DropWatcher
{
    /// <summary>
    /// 실장 Meteor 헤드 토출(Spit DW). <see cref="VirtualSpit"/> 자리에 들어가는 실제 어댑터.
    /// x86 인프로세스로 PrinterInterfaceCLS(AnyCPU 래퍼) + 네이티브 x86 PrinterInterface.dll 을 직접 호출.
    /// 중단 절차(BUSY 재시도 → idle 폴링)는 <see cref="SpitBase"/> 를 그대로 재사용한다.
    ///
    /// <b>스핏 메커니즘</b> (PrinterInterfaceCLS.xml 근거):
    ///   · 노즐 선택 = "안 쓸 노즐"을 DisabledNozzles 로 등록 — SIG_SPIT 은 전 노즐을 쏘므로 보간(補間)적으로 선택.
    ///     PiSetStringEx(KSP_DisabledNozzles, plane, "...") → PiReloadConfigValues(BM_CFG_RELOAD_DISABLED_NOZZLES)
    ///   · 발사   = PiSetSignal(SIG_SPIT, 스핏횟수)   (전 노즐 fire, state=1~65535회)
    ///   · 주파수 = PiSetSignal(SIG_SET_TICKLE_FREQ, Hz)  (기본 8000Hz)
    ///   · 농도   = PiSetParamEx(addr, CPEX_SpitGreyLevel, level)
    ///
    /// ※ 모든 Pi* 는 정적 메서드다(덤프 확인). 인스턴스화하지 않는다.
    /// </summary>
    public sealed class MeteorSpit : SpitBase
    {
        // 연속 관찰용 — SIG_SPIT state 는 "스핏 횟수"(1~65535). 최대치로 두고, 중단은 PiAbort 로 한다.
        // (진짜 무한 연속이 필요하면 IsBusy 가 풀릴 때 재발사하도록 확장)
        private const int SpitBurstCount = 65535;

        private readonly string _configFile;
        private readonly int _nozzleCount;    // 헤드 전체 노즐 수 — disabled = 전체 − 사용 계산용
        private readonly int _firstNozzle;    // 노즐 번호 시작(0 또는 1) — 화면/레시피 규약과 일치시킬 것
        private readonly int _pcc;            // PCC 번호(1~n)
        private readonly int _hdc;            // HDC 번호(1~n)
        private readonly int _colourPlane;    // DisabledNozzles StrIdx = 0-indexed 색상 plane
        private readonly int _attachTimeoutMs;// PCC(하드웨어) 부착 대기 한도
        private readonly Action<string>? _log;
        private readonly object _io = new();

        private int _peAddress;
        private bool _opened;

        /// <summary>
        /// <b>프린터 세션을 우리가 열었는가.</b> 상태 모니터가 먼저 열어 둔 경우(RVAL_EXISTS)에는
        /// false 다 — 그때 우리가 닫으면 모니터의 세션까지 끊긴다.
        /// </summary>
        private bool _weOpenedPrinter;

        private bool _isSpitting;
        private double _frequencyHz;

        /// <param name="configFile">PrintEngine 설정(.cfg) 경로.</param>
        /// <param name="nozzleCount">헤드 전체 노즐 수(예: S800). disabled 목록 계산에 사용.</param>
        /// <param name="firstNozzle">노즐 번호 시작값. 화면/레시피가 1-based 면 1(노즐 선택 화면의 번호와 동일 기준).</param>
        public MeteorSpit(string configFile, int nozzleCount,
                          Action<string>? log = null,
                          int pcc = 1, int hdc = 1, int colourPlane = 0, int firstNozzle = 1,
                          int attachTimeoutMs = 15000)
        {
            _configFile      = configFile ?? throw new ArgumentNullException(nameof(configFile));
            _nozzleCount     = nozzleCount > 0 ? nozzleCount : throw new ArgumentOutOfRangeException(nameof(nozzleCount));
            _log             = log;
            _pcc             = pcc;
            _hdc             = hdc;
            _colourPlane     = colourPlane;
            _firstNozzle     = firstNozzle;
            _attachTimeoutMs = attachTimeoutMs;
        }

        public override double FrequencyHz => _frequencyHz;
        public override bool   IsSpitting  => _isSpitting;

        public override bool IsBusy
        {
            get { lock (_io) { return _opened && PrinterInterfaceCLS.PiIsBusy(); } }
        }

        // ── 연결 ─────────────────────────────────────────────────────────
        /// <summary>엔진 시작 → 연결 → 헤드 주소 산출. 최초 Start 전 1회(Start 가 자동 호출).</summary>
        public void Open()
        {
            lock (_io)
            {
                if (_opened) return;

                // ★"이미 되어 있음"은 실패가 아니다.
                //
                //   예전에는 엔진을 띄우고 프린터를 여는 곳이 스핏 하나뿐이어서 늘 처음이었다.
                //   지금은 앱이 뜨면서 엔진이 자동 시작되고 상태 모니터가 먼저 붙는다. 그래서
                //   스핏이 열려고 하면 RVAL_EXISTS(=우리 프로세스가 이미 열었다) 가 돌아오고,
                //   그것을 실패로 보면 <b>스핏이 영영 안 걸린다</b>(2026-09-29 실장).
                //
                //   RVAL_CLAIMED(다른 프로세스가 점유) 와는 다르다 — 그쪽은 진짜 실패다.
                var re = PrinterInterfaceCLS.PiStartPrintEngine(_configFile);
                if (re != eRET.RVAL_OK && re != eRET.RVAL_ENGINE_RUNNING)
                    throw new InvalidOperationException($"Meteor PiStartPrintEngine 실패: {re}");

                var ro = PrinterInterfaceCLS.PiOpenPrinter();
                if (ro == eRET.RVAL_OK)
                {
                    // 우리가 열었으니 우리가 닫는다.
                    _weOpenedPrinter = true;
                }
                else if (ro != eRET.RVAL_EXISTS)
                {
                    throw new InvalidOperationException(
                        $"Meteor PiOpenPrinter 실패: {ro}" +
                        (ro == eRET.RVAL_CLAIMED
                           ? " — 다른 프로그램(Meteor 도구·LabVIEW)이 프린터를 점유 중입니다."
                           : ""));
                }

                if (!PrinterInterfaceCLS.PiIsProcessConnected())
                    throw new InvalidOperationException("Meteor PrintEngine 프로세스에 연결되지 않았습니다.");

                // ★ 프로세스 연결(PiIsProcessConnected) ≠ PCC(하드웨어) 부착.
                //   실장 1단계에서 프로세스는 붙었는데 PccsAttached=0(헤드 미부착)인 경우를 확인했다.
                //   실제 부착까지 확인해야 스핏이 의미 있으므로, 미부착이면 여기서 명확히 실패시킨다.
                WaitPccAttached(_attachTimeoutMs);

                // 파라미터 주소: 이 PCC/HDC 의 head 1. (ja=1 = 해당 파라미터 인덱스)
                _peAddress = PrinterInterfaceCLS.MakePEAddress(_pcc, _hdc, 1, 1);
                _opened = true;
                _log?.Invoke("Meteor 연결 완료(PCC 부착 확인)");
            }
        }

        /// <summary>
        /// PCC(하드웨어)가 실제로 부착될 때까지 대기. 엔진이 config대로 이더넷으로 PCC에 접속하는 데
        /// 시간이 걸리므로 폴링한다. 제한 시간 내 미부착이면 원인을 담아 예외.
        /// (엔진연결≠PCC부착 — 실장 1단계에서 확인. PccsAttached=0 이면 헤드가 붙지 않은 것)
        /// </summary>
        private void WaitPccAttached(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            TAppStatus st = default;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (PrinterInterfaceCLS.PiGetPrnStatus(out st) == eRET.RVAL_OK
                    && st.PccsRequired > 0 && st.PccsAttached >= st.PccsRequired)
                    return;
                Thread.Sleep(200);
            }
            throw new InvalidOperationException(
                $"PCC 미부착(PccsAttached={st.PccsAttached}/{st.PccsRequired}, State={st.PrinterState}). " +
                "PCC 전원·이더넷 링크(PCC2E 어댑터)를 확인하세요.");
        }

        // ── 토출 개시 (Spit DW = ON) ──────────────────────────────────────
        public override void Start(SpitSettings s)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            lock (_io)
            {
                if (!_opened) Open();

                // ① 노즐 선택 — 사용 노즐의 여집합을 DisabledNozzles 로 등록
                ApplyNozzleSelection(s.Nozzles);

                // ② 파라미터 — 없어도 토출은 된다(엔진이 cfg 기본값을 쓴다)
                if (s.HeadVoltage is int v)
                    SetParamOptional(eCFGPARAMEx.CPEX_HeadVoltage, v);   // 주의: 설정 기본값 대비 오프셋. 절대값은 CPEX_HeadVoltageAbs.
                SetParamOptional(eCFGPARAMEx.CPEX_SpitGreyLevel,   ClampGrey(s.SpitGreyLevel,   nameof(s.SpitGreyLevel)));
                SetParamOptional(eCFGPARAMEx.CPEX_TickleGreyLevel, ClampGrey(s.TickleGreyLevel, nameof(s.TickleGreyLevel)));

                // ③ 헤드 전원 ON
                Check(PrinterInterfaceCLS.PiSetHeadPower((int)eHEADPOWERSTATE.HPS_HEAD), "PiSetHeadPower");

                // ③-2 FireOut — 드랍와처 트리거의 <b>근원</b>
                SetFireOutOptional();

                // ④ 주파수(선택) — 스핏/틱클 공용 주파수
                if (s.FrequencyHz > 0)
                    Check(PrinterInterfaceCLS.PiSetSignal(Sig(SigTypes.SIG_SET_TICKLE_FREQ),
                                                          (int)Math.Round(s.FrequencyHz)), "PiSetSignal(FREQ)");

                // ⑤ 발사 — 전 노즐(=disabled 제외) 스핏
                Check(PrinterInterfaceCLS.PiSetSignal(Sig(SigTypes.SIG_SPIT), SpitBurstCount), "PiSetSignal(SPIT)");

                _frequencyHz    = s.FrequencyHz;
                CurrentSettings = s;
                _isSpitting     = true;
                _log?.Invoke($"Spit ON — 사용노즐 {s.Nozzles?.Count ?? 0}개, {s.FrequencyHz}Hz");
            }
        }

        // ── 중단 명령 1회 (SpitBase 가 BUSY 재시도·idle 폴링) ────────────────
        protected override SpitAbortResult TryAbort()
        {
            lock (_io)
            {
                if (!_opened) return SpitAbortResult.Ok;

                var r = PrinterInterfaceCLS.PiAbort();
                _isSpitting = false;
                return r switch
                {
                    eRET.RVAL_OK      => SpitAbortResult.Ok,
                    eRET.RVAL_ABORTED => SpitAbortResult.Ok,   // 이미 중단됨 — 성공 취급
                    eRET.RVAL_BUSY    => SpitAbortResult.Busy,
                    _                 => SpitAbortResult.Failed,
                };
            }
        }

        // ── 정리 ─────────────────────────────────────────────────────────
        public override void Dispose()
        {
            lock (_io)
            {
                if (!_opened) return;

                // ★우리가 연 것만 닫는다. 상태 모니터가 연 세션을 여기서 닫으면, 모니터는
                //   자기가 아직 열려 있다고 믿는 채로 죽은 핸들에 대고 상태를 묻는다 —
                //   화면이 아무 설명 없이 조용히 멎는다.
                if (_weOpenedPrinter)
                {
                    try { PrinterInterfaceCLS.PiClosePrinter(); } catch { /* 종료 경로 — 무시 */ }
                    _weOpenedPrinter = false;
                }
                _opened = false;
            }
        }

        // ── 헬퍼 ─────────────────────────────────────────────────────────

        /// <summary>사용 노즐의 여집합을 DisabledNozzles 로 등록하고 설정을 리로드한다.</summary>
        private void ApplyNozzleSelection(IReadOnlyList<int>? used)
        {
            var usedSet = new HashSet<int>(used ?? Array.Empty<int>());
            var disabled = new List<int>();
            for (int n = _firstNozzle; n < _firstNozzle + _nozzleCount; n++)
                if (!usedSet.Contains(n)) disabled.Add(n);

            string str = FormatDisabled(disabled);

            // ★여집합 방식이라 <b>적게 고를수록 문자열이 길어진다</b>. S800(800노즐)에서는 길어야
            //   3KB 남짓이었지만 S3200 은 노즐 8개만 고르면 3,192개를 나열해 15KB 가 된다.
            //
            //   문자열이 조용히 잘리면 잘린 뒤의 노즐은 disabled 목록에 없으니 <b>그대로 켜진다</b> —
            //   8개만 쏘려 했는데 3,200개가 다 나간다. 화면은 "노즐 8개"라고 말한다. 그래서 길이를
            //   로그에 남기고, 지나치게 길면 쏘기 전에 멈춘다(2026-09-29 S3200 실장 준비).
            _log?.Invoke($"DisabledNozzles {disabled.Count}개 · {str.Length}자");

            if (str.Length > MaxDisabledNozzleChars)
                throw new InvalidOperationException(
                    $"사용하지 않을 노즐 목록이 너무 깁니다({str.Length}자, 한도 {MaxDisabledNozzleChars}자). " +
                    $"노즐 {disabled.Count}개를 끄려 합니다 — 더 많은 노즐을 선택하면 목록이 짧아집니다. " +
                    "이대로 보내면 목록이 잘려 고르지 않은 노즐까지 토출될 수 있습니다.");

            Check(PrinterInterfaceCLS.PiSetStringEx(
                      (uint)eCfgStringPool.KSP_DisabledNozzles, (uint)_colourPlane, str, 0UL),
                  "PiSetStringEx(DisabledNozzles)");
            Check(PrinterInterfaceCLS.PiReloadConfigValues(
                      (uint)MeteorConsts.BM_CFG_RELOAD_DISABLED_NOZZLES),
                  "PiReloadConfigValues");
        }

        /// <summary>
        /// DisabledNozzles 문자열 길이 한도.
        ///
        /// <para><b>SDK 가 말해 주지 않는 숫자다</b> — MeteorConsts 에 MAX_FNAME_LEN(256) 같은
        /// 한도는 있어도 문자열 풀 한도는 없다. 그래서 여기 값은 <b>검증된 한도가 아니라
        /// 안전선</b>이다: S800 전 노즐을 끄는 경우(약 3.4KB)는 지금까지 실제로 돌았으므로
        /// 그보다 넉넉히 잡되, 15KB 같은 값이 조용히 지나가지 않게 막는다.</para>
        ///
        /// <para>실장에서 이보다 긴 목록이 정상 동작하는 것이 확인되면 올리면 된다. 반대로
        /// 더 짧은 데서 잘리는 것이 확인되면 내려야 한다 — <b>그때는 여집합 나열 대신 범위
        /// 표기</b>(예 <c>1-3192</c>)를 쓸 수 있는지부터 보는 편이 낫다.</para>
        /// </summary>
        public const int MaxDisabledNozzleChars = 6000;

        /// <summary>
        /// DisabledNozzles 목록 문자열 포맷.
        /// ※ TODO(실장 확인): 정확한 구분자를 제어PC .cfg 의 [Planes] DisabledNozzlesPlane0 항목으로 대조할 것.
        ///   현재는 쉼표 구분(예: "40,41,42"). 공백/범위 표기면 여기만 고치면 된다.
        /// </summary>
        private static string FormatDisabled(IReadOnlyList<int> disabled)
            => string.Join(",", disabled.Select(n => n.ToString(CultureInfo.InvariantCulture)));

        /// <summary>SignalId 조립 — Byte2=Pcc, Byte1=Hdc, Byte0=SigType (Byte3 XAddr=0).</summary>
        private int Sig(SigTypes type) => (_pcc << 16) | (_hdc << 8) | (int)type;

        /// <summary>
        /// FireOut 이 <b>어느 HDC 의 발사 펄스를 복제할지</b> 알려 준다.
        ///
        /// <para><b>cfg 만으로는 안 나간다</b>: <c>[ControllerN] FireOut = N</c> 은 "어느 GP 출력
        /// 핀으로 낼지" 만 정한다(값은 on/off 가 아니라 <b>핀 번호</b>다 — PL3 pin1=GPOut1 …).
        /// 어느 HDC 를 복제할지는 <c>SIG_FIREOUT_CONTROL</c> 의 <c>EFOCtrl_SetHDC</c> 로 따로
        /// 정해야 한다. 둘 중 하나만 있으면 핀은 조용하다.</para>
        ///
        /// <para>이 신호의 SignalId 는 배치가 다르다 — <b>Byte3 = 제어코드</b>이고
        /// <b>Byte1(HDC) 은 0</b> 이어야 한다(HDC 번호는 <c>state</c> 로 간다).</para>
        ///
        /// <para>실패해도 <b>토출은 막지 않는다</b> — FireOut 은 드랍와처 촬영에만 필요하고,
        /// 잉크를 내는 것과는 무관하다. 대신 로그에 남긴다.</para>
        /// </summary>
        private void SetFireOutOptional()
        {
            int sig = ((int)TFireOutControl.EFOCtrl_SetHDC << 24)
                    | (_pcc << 16)
                    | (0 << 8)                       // hdcnum 은 0 — 대상 HDC 는 state 로 보낸다
                    | (int)SigTypes.SIG_FIREOUT_CONTROL;

            var r = PrinterInterfaceCLS.PiSetSignal(sig, _hdc);

            _log?.Invoke(r == eRET.RVAL_OK
                ? $"FireOut 소스 = HDC {_hdc} (cfg 의 [Controller{_pcc}] FireOut = GP출력번호 와 짝이다)"
                : $"FireOut 설정 실패({r}) — 드랍와처 트리거 펄스가 안 나올 수 있습니다. " +
                  "토출 자체에는 영향이 없습니다.");
        }

        private void SetParamEx(eCFGPARAMEx param, long value)
            => Check(PrinterInterfaceCLS.PiSetParamEx(_peAddress, param, value), $"PiSetParamEx({param})");

        /// <summary>
        /// 계조 최대값 — <c>BitsPerPixel</c> 이 정한다. bpp 2 면 0~3, bpp 1 이면 0~1.
        /// cfg 를 못 읽으면 1(=이진)로 둔다. 큰 값을 넘겨 거절당하는 것보다 작게 쏘는 편이 낫다.
        /// </summary>
        private int MaxGreyLevel
        {
            get
            {
                if (_maxGrey is int m) return m;

                int bpp = 1;
                try
                {
                    int b = Print.Meteor.MeteorConfigFile.Load(_configFile).BitsPerPixel;
                    if (b is 1 or 2 or 4) bpp = b;     // Meteor 는 이 셋뿐이다
                }
                catch { /* 못 읽으면 보수적으로 이진 */ }

                _maxGrey = (1 << bpp) - 1;
                return _maxGrey.Value;
            }
        }
        private int? _maxGrey;

        /// <summary>
        /// 계조를 이 헤드가 받을 수 있는 범위로 줄인다.
        ///
        /// <para><b>왜 필요한가</b>: 화면 기본값이 <c>255</c> 였다 — 8비트 이미지 감각으로 붙인
        /// 숫자인데, 이 장비의 cfg 는 <c>BitsPerPixel = 2</c> 라 계조가 <b>0~3</b> 뿐이다.
        /// 지금까지는 파라미터가 엔진에 등록되어 있지 않아 그 값이 <b>갈 곳이 없어서</b> 드러나지
        /// 않았다. cfg 에 줄을 넣는 순간 255 가 실제로 나가고, 거절당하면 스핏이 통째로 실패한다
        /// (2026-09-29).</para>
        /// </summary>
        private int ClampGrey(int value, string what)
        {
            int max = MaxGreyLevel;
            if (value <= max) return Math.Max(0, value);

            _log?.Invoke($"{what} {value} 는 이 헤드의 계조 범위(0~{max})를 넘어 {max} 로 낮춥니다.");
            return max;
        }

        /// <summary>
        /// 값을 넣되, <b>엔진에 등록되지 않은 파라미터면 넘어간다</b>.
        ///
        /// <para>Meteor 는 cfg 의 <c>[DefaultParameterValues]</c> 에 <b>적혀 있는 항목만</b> 받는다.
        /// 없으면 <c>RVAL_PARAMID_NOT_REGISTERED</c> 가 돌아온다 — 파형을 고를 때 cfg 의
        /// <c>Waveform1~N</c> 에 있어야 하는 것과 같은 규칙이다.</para>
        ///
        /// <para><b>왜 실패시키지 않나</b>: 이 셋(스핏/틱클 계조·헤드 전압)은 토출의 <b>세기</b>를
        /// 다듬는 값이지 토출의 <b>조건</b>이 아니다. 등록이 안 되어 있으면 엔진이 cfg 기본값으로
        /// 쏜다 — "잉크가 나오는가" 를 보는 데는 그걸로 충분하다. 여기서 던지면 설정 한 줄 때문에
        /// 헤드 확인 자체를 못 한다(2026-09-29 S3200 실장에서 그랬다).</para>
        ///
        /// <para>대신 <b>무엇을 어디에 적어야 하는지</b>를 로그에 남긴다 — 그냥 넘어가면 계조를
        /// 바꿨는데 아무 변화가 없는 이유를 영영 모른다. 다른 오류 코드는 그대로 실패시킨다.</para>
        /// </summary>
        private void SetParamOptional(eCFGPARAMEx param, long value)
        {
            var r = PrinterInterfaceCLS.PiSetParamEx(_peAddress, param, value);
            if (r == eRET.RVAL_OK) return;

            if (r == eRET.RVAL_PARAMID_NOT_REGISTERED)
            {
                // ★cfg 에 넣으라고 안내하면 안 된다 — <b>넣어도 안 먹는다</b>.
                //   이 파라미터들은 엡손 헤드의 설정 항목이 아니다(기술노트
                //   HeadInfo/Epson/S3200/ConfigParameters.txt 목록에 없다). 넣으면 엔진이
                //   "Key ... was not referenced" 만 남기고 무시한다(2026-09-29 실장 확인).
                //   cfg 이름은 CPEX 이름에서 접두사를 뗀 것도 아니다
                //   (CPEX_WF_FileIdx → "WaveformFileIdx", CPEX_WF_VScaleMode → "WF_VScale_Mode").
                string key = param.ToString().Replace("CPEX_", "");
                _log?.Invoke(
                    $"{key} 는 이 헤드가 받지 않는 설정이라 건너뜁니다 — 파형 자체의 계조로 토출합니다. " +
                    "정상이며, cfg 에 넣어도 달라지지 않습니다.");
                return;
            }

            throw new InvalidOperationException($"Meteor PiSetParamEx({param}) 실패: {r}");
        }

        private static void Check(eRET r, string call)
        {
            if (r != eRET.RVAL_OK)
                throw new InvalidOperationException($"Meteor {call} 실패: {r}");
        }
    }
}
