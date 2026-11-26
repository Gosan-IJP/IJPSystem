using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.Vision;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace IJPSystem.Platform.HMI.ViewModels
{
    /// <summary>
    /// Drop Watcher 화면 — LabVIEW 'Sample DW.vi' 레이아웃(좌측 카메라 이미지 + 중앙 파라미터/버튼)으로 재구성.
    /// 현재 단계는 UI 레이아웃 + 파라미터 바인딩이며, 실제 측정 알고리즘은 추후 연결한다(버튼은 placeholder).
    /// </summary>
    public class DropWatcherViewModel : ViewModelBase, IDisposable
    {
        private const string CamId = "CAM_DW";

        private readonly IVisionDriver _vision;
        private readonly MainViewModel _mainVM;

        /// <summary>조그 팝업처럼 같은 축을 써야 하는 창이 받아 간다.</summary>
        public MainViewModel MainVM => _mainVM;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _liveTimer;   // Live View 연속 캡쳐
        private int _liveInvalidCount;                 // 라이브 무효 프레임 연속 횟수
        private const int LiveInvalidStopCount = 15;   // 약 3초(200ms×15) 실패 지속 시 정지+알림
        private bool _liveFirstTickLogged;             // 크래시 지점 특정용 브레드크럼(1회성)
        private bool _liveFirstFrameLogged;
        private bool _liveGrabbing;                     // 캡쳐 중복 방지

        // 라이브 표시용 재사용 버퍼. DW 프레임은 8.1MB 라 매번 새로 만들면 32비트 주소공간이
        // 몇 분 만에 마른다. [[project-dw-live-memory]]
        private readonly Vision.LiveFrameBuffer _liveBuffer = new();

        // OpenCV 액적 분석기. 파라미터는 Config/DropWatcherConfig.json 에서 로드(없으면 기본값).
        // MicronsPerPixel 은 실장 교정값 — 부피/직경/속도 절대값이 여기 비례.
        // _procCfg 는 _proc 와 같은 인스턴스를 공유하므로, 캘리브레이션에서 값을 바꾸면 즉시 분석에 반영된다.
        private readonly DropWatcherProcessorConfig _procCfg;
        private readonly DropWatcherProcessor _proc;
        private readonly string _cfgPath;   // 캘리브레이션 저장 대상(JSON)

        // 스트로브 지연 제어 + 2점 측정 시퀀스.
        // Time Interval Measure 는 Delay1/Delay2 두 지연에서 찍은 프레임의 ΔY 로 속도를 낸다
        // → 노즐면(NozzleYPixel) 교정값에 의존하지 않는 측정(단일 프레임 Measure Velocity 와의 차이).
        // 가상 모드에선 가상 카메라에 지연을 흘려보내 낙하 위치를 바꾼다(파이프라인 검증용).
        private readonly IStrobeController _strobe;
        private readonly StrobeConfig? _strobeCfg;   // 실장 설정(로그 표시용) — 가상 모드는 null
        private readonly DropVelocitySequence _twoPoint;
        private bool _strobeReady;

        // 헤드 토출(스핏) — 화면의 "Spit DW" 토글 대상.
        // 헤드는 장비에 하나뿐이라 SpitService 를 거친다(패턴 인쇄·P&ID·웨이브폼과 같은 것을 쓴다).
        // 실물/가상 선택과 노즐 범위 검증은 그쪽이 한다.
        private static ISpit Spit => SpitService.Current;

        // 하드웨어 트리거 체인 — 토출 펄스를 분주해 LED/카메라를 동기시킨다.
        // 기동 중에는 측정 촬영이 자유 촬영(CaptureAsync)이 아니라 트리거 동기 프레임을 쓴다.
        private readonly ITriggerChain _trigger;
        private readonly TriggerChainSettings _trigCfg;

        // 진행 중인 측정 취소용. Abort 는 이 토큰을 취소해 촬영/검출 루프를 실제로 끊는다
        // (플래그만 내리면 Task 는 계속 돌아 다음 프레임을 찍는다).
        private CancellationTokenSource? _measureCts;

        // 측정 결과 요약(화면 표시용).
        private string _lastResultText = Common.Loc.T("Dw_Res_NotMeasured");
        public string LastResultText
        {
            get => _lastResultText;
            private set => SetProperty(ref _lastResultText, value);
        }

        // ── 결과 카드(이미지 아래) 표시용 지표 ────────────────────────────────
        // LastResultText 한 줄로만 두면 값이 길어 잘리고 눈에 안 들어와서, 측정이 성공했을 때만
        // 카드로 펼쳐 보여준다. HasResult=false 면 카드와 오버레이 범례를 모두 숨긴다.
        private bool _hasResult;
        public bool HasResult
        {
            get => _hasResult;
            private set => SetProperty(ref _hasResult, value);
        }

        private string _resultNozzles = "-";
        public string ResultNozzles { get => _resultNozzles; private set => SetProperty(ref _resultNozzles, value); }

        private string _resultDiameter = "-";
        public string ResultDiameter { get => _resultDiameter; private set => SetProperty(ref _resultDiameter, value); }

        private string _resultVolume = "-";
        public string ResultVolume { get => _resultVolume; private set => SetProperty(ref _resultVolume, value); }

        private string _resultVelocity = "-";
        public string ResultVelocity { get => _resultVelocity; private set => SetProperty(ref _resultVelocity, value); }

        private string _resultSpread = "-";
        public string ResultSpread { get => _resultSpread; private set => SetProperty(ref _resultSpread, value); }

        /// <summary>선택된 Vision 드라이버 표기(VIRTUAL/IMAQDX/EBUS). 가상인데 CONNECTED 로만 보이는 혼동 방지.</summary>
        public string DriverModeText =>
            (AppSettingsService.Current?.DriverMode?.Vision ?? "Virtual").Trim().ToUpperInvariant();

        // 드랍와처 검사용 Raw 샘플 이미지 — 이 파일이 있으면 캡쳐 대신 사용한다.
        // 실제 카메라 연동 전, 실측 Raw 이미지로 화면/검사 로직을 확인하기 위함.
        // 파일 위치: Config/Samples/DropWatcher_Raw.png  (Config/Samples/README.md 참고)
        private static readonly string SampleImagePath =
            PathUtils.GetConfigPath(Path.Combine("Samples", "DropWatcher_Raw.png"));

        // ── 카메라 상태 / 이미지 ──────────────────────────────────────────────
        private CameraStatus? _camStatus;
        public CameraStatus? CamStatus
        {
            get => _camStatus;
            private set
            {
                if (SetProperty(ref _camStatus, value))
                    OnPropertyChanged(nameof(CaptureTimeText));
            }
        }

        public string CaptureTimeText => CamStatus?.LastCaptureTime == null
            ? "-"
            : CamStatus.LastCaptureTime.Value.ToString("HH:mm:ss.fff");

        // 측정이 분석할 "원본" 이미지 경로 — 화면에 떠 있는 그림의 출처.
        // CurrentImagePath 와 분리한 이유: 측정 후에는 CurrentImagePath 가 오버레이가 그려진 결과 이미지로
        // 바뀌므로, 그대로 두면 재측정 때 오버레이 위에 또 분석하게 된다.
        // 라이브 중에는 null → 측정 시 그 자리에서 1장 캡쳐.
        private string? _measureSourcePath;

        // 디스크에 있는 마지막 이미지 경로(측정 결과/열기/샘플). 라이브 프레임은 파일이 없으므로 갱신하지 않는다.
        // 설정 시 화면 프레임(CurrentFrame)도 함께 파일에서 로드한다.
        private string? _currentImagePath;
        public string? CurrentImagePath
        {
            get => _currentImagePath;
            private set
            {
                if (!SetProperty(ref _currentImagePath, value)) return;
                CurrentFrame = string.IsNullOrEmpty(value) ? null : LoadFrozen(value);
            }
        }

        // 화면에 그려지는 프레임. 라이브는 픽셀 버퍼에서 직접(파일 없음), 그 외는 파일에서 로드.
        private BitmapSource? _currentFrame;
        public BitmapSource? CurrentFrame
        {
            get => _currentFrame;
            private set
            {
                if (!SetProperty(ref _currentFrame, value)) return;
                OnPropertyChanged(nameof(HasImage));
                OnPropertyChanged(nameof(HasNoImage));
                ApplyFovScale(value);
                RaiseGuideChanged();      // 프레임이 바뀌면 ROI 도 그 프레임 기준으로 다시 계산
            }
        }

        /// <summary>
        /// 시야(FOV) ÷ 프레임 픽셀수 로 µm/px 를 맞춘다.
        /// <para>
        /// 시야는 광학계가 정하는 고정값이므로 프레임 해상도가 얼마든 이 식이 성립한다.
        /// 반대로 µm/px 를 고정해 두면 해상도가 달라지는 순간(비닝·크롭·가상 드라이버) 눈금이
        /// 실제와 다른 크기를 말한다 — 사양 1.9564 × 1.9509 mm 인데 화면은 1112 × 849 µm 로
        /// 나오던 건(2026-08-07). 그래서 프레임이 바뀔 때마다 다시 맞춘다.
        /// </para>
        /// </summary>
        private void ApplyFovScale(BitmapSource? frame)
        {
            if (frame == null) return;

            double? sy = _procCfg.ScaleYFromFov(frame.PixelHeight);
            if (Math.Abs(MicronsPerPixelY - (sy ?? 0)) > 1e-9)
            {
                _micronsPerPixelY = sy ?? 0;
                OnPropertyChanged(nameof(MicronsPerPixelY));
            }

            double? scale = _procCfg.ScaleFromFov(frame.PixelWidth);
            if (scale is not > 0) return;
            if (Math.Abs(_procCfg.MicronsPerPixel - scale.Value) < 1e-6) return;

            _mainVM.AddLog($"[VISION] DropWatcher: 시야 {_procCfg.FieldOfViewXUm:F0}µm ÷ {frame.PixelWidth}px " +
                           $"→ 스케일 {scale.Value:F4}µm/px (기존 {_procCfg.MicronsPerPixel:F4})", LogLevel.Info);
            MicronsPerPixel = scale.Value;
        }

        // 눈금 전용 세로 스케일. 0 이면 눈금자가 가로 스케일을 쓴다.
        // 측정(직경·부피·속도)은 가로 스케일 하나만 쓴다 — 축마다 다른 스케일로 물리량을
        // 계산하면 어느 쪽이 쓰였는지 알 수 없는 숫자가 나온다.
        private double _micronsPerPixelY;
        public double MicronsPerPixelY => _micronsPerPixelY;

        public bool HasImage   => CurrentFrame != null;
        public bool HasNoImage => CurrentFrame == null;

        // 파일 잠금을 피하려고 전부 읽어들인 뒤 Freeze
        private static BitmapSource? LoadFrozen(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption   = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource     = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set => SetProperty(ref _isBusy, value);
        }

        // ── Live View ─────────────────────────────────────────────────────────
        private bool _isLiveView;
        public bool IsLiveView
        {
            get => _isLiveView;
            private set
            {
                if (!SetProperty(ref _isLiveView, value)) return;
                OnPropertyChanged(nameof(LiveViewLabel));
                // Live 중에는 연속 캡쳐가 CurrentImagePath 를 계속 덮어써서 연 이미지가 바로 사라진다.
                ((RelayCommand)OpenImageCommand).RaiseCanExecuteChanged();
            }
        }
        public string LiveViewLabel => IsLiveView ? "■ Stop" : "▶ Live";

        // ── Spit DW 상태 ──────────────────────────────────────────────────────
        private bool _isSpitting;
        public bool IsSpitting
        {
            get => _isSpitting;
            private set
            {
                if (!SetProperty(ref _isSpitting, value)) return;
                OnPropertyChanged(nameof(SpitLabel));
            }
        }
        public string SpitLabel => IsSpitting ? "■ Spit DW (ON)" : "Spit DW";

        /// <summary>
        /// 설정은 Meteor 인데 어댑터 준비가 실패해 가상으로 내려갔는가.
        ///
        /// <para>이 상태에서는 Spit 버튼이 멀쩡히 켜지고 로그도 정상처럼 흐르는데 <b>잉크만
        /// 안 나온다.</b> 누르기 전에 화면에 떠야 한다 — 실장 브링업에서 제일 오래 헤맬 자리다.</para>
        ///
        /// <para>설정부터 가상인 경우는 false 다. 그건 정상이고, 경고를 띄우면 개발 PC 에서
        /// 늘 떠 있어 아무도 안 보게 된다.</para>
        /// </summary>
        public bool HeadFellBack => SpitService.DidFallBack;

        /// <summary>가상으로 내려간 이유(예외 종류 포함). 정상이면 빈 문자열.</summary>
        public string HeadFallbackReason => SpitService.FallbackReason ?? "";

        // ── Drop Watcher Parameter ────────────────────────────────────────────
        // 값은 _procCfg 에 둔다 — 재시작해도 마지막 값이 남도록 [Set Delay Time]·Spit 시작 때
        // SaveRunValues 가 이 키들만 파일에 적는다.
        public int FrequencyHz
        {
            get => _procCfg.SpitFrequencyHz;
            set { if (_procCfg.SpitFrequencyHz == value) return; _procCfg.SpitFrequencyHz = value; OnPropertyChanged(); }
        }

        public double DelayTimeUs
        {
            get => _procCfg.DelayTimeUs;
            set => SetCfg(v => _procCfg.DelayTimeUs = v, _procCfg.DelayTimeUs, value);
        }

        public double DurationSec
        {
            get => _procCfg.SpitDurationSec;
            set => SetCfg(v => _procCfg.SpitDurationSec = v, _procCfg.SpitDurationSec, value);
        }

        // 스트로브에 <b>실제로</b> 걸려 있는 지연. Measure Velocity 가 이 값으로 속도를 낸다.
        // NaN = 아직 모름 — 예전에는 910 을 박아 두어, 기동 직후 스트로브가 다른 값인데도
        // 910 으로 나눈 속도가 나왔다. 스트로브 연결·Set Delay·2점 측정 뒤에 리드백으로 채운다.
        private double _appliedDelayUs = double.NaN;
        public double AppliedDelayUs
        {
            get => _appliedDelayUs;
            private set { if (SetProperty(ref _appliedDelayUs, value)) OnPropertyChanged(nameof(AppliedDelayText)); }
        }
        public string AppliedDelayText => double.IsNaN(AppliedDelayUs) ? "—" : AppliedDelayUs.ToString("F1");

        public double Delay1Us
        {
            get => _procCfg.Delay1Us;
            private set => SetCfg(v => _procCfg.Delay1Us = v, _procCfg.Delay1Us, value);
        }

        public double Delay2Us
        {
            get => _procCfg.Delay2Us;
            private set => SetCfg(v => _procCfg.Delay2Us = v, _procCfg.Delay2Us, value);
        }

        // ── Measure Parameter ─────────────────────────────────────────────────
        // 전부 <b>_procCfg 를 직접</b> 읽고 쓴다. 화면에 따로 값을 들고 있으면 config 를 고쳐도
        // 화면은 옛 기본값을 보여주고, 검출은 config 값을 쓰게 되어 둘이 갈라진다 — 실제로
        // MeasureAreaXUm 을 150 으로 바꿨는데 화면은 60 으로 떠서 분홍 창(88px)과 실제 측정창
        // (219px)이 달랐다(2026-08-07). [교정값 저장]을 누르면 그 60 이 파일에 덮어써진다.
        //
        // 세로 구간은 [ROI 이동 ↑↓]가 픽셀(MeasureTopPx/BottomPx)로 굳힌다. 픽셀이 서 있으면 검출은
        // µm 값을 보지 않으므로, 여기서도 픽셀을 µm 로 되짚어 보여 준다 — 예전에는 칸에 옛 µm 가
        // 그대로 떠 있고, 고쳐도 창이 안 움직였다. 칸을 고치면 픽셀 고정을 풀고 µm 로 돌아간다.
        private bool BandFixedInPx => _procCfg.MeasureTopPx > 0 || _procCfg.MeasureBottomPx > 0;

        public double MeasureStartUm
        {
            get => BandFixedInPx ? (GuideTopPx - _procCfg.NozzleYPixel) * Upp : _procCfg.MeasureStartUm;
            set { bool released = ReleaseBandPx(); if (SetCfg(v => _procCfg.MeasureStartUm = v, _procCfg.MeasureStartUm, value) | released) RaiseGuideChanged(); }
        }

        public double MeasureEndUm
        {
            get => BandFixedInPx ? (GuideBottomPx - _procCfg.NozzleYPixel) * Upp : _procCfg.MeasureEndUm;
            set { bool released = ReleaseBandPx(); if (SetCfg(v => _procCfg.MeasureEndUm = v, _procCfg.MeasureEndUm, value) | released) RaiseGuideChanged(); }
        }

        /// <summary>픽셀로 굳은 세로 구간을 지금 자리 그대로 µm 로 옮기고 픽셀 고정을 푼다.</summary>
        private bool ReleaseBandPx()
        {
            if (!BandFixedInPx) return false;
            double start = MeasureStartUm, end = MeasureEndUm;   // 풀기 전에 현재 자리를 µm 로 읽어 둔다
            _procCfg.MeasureStartUm  = Math.Round(start, 1);
            _procCfg.MeasureEndUm    = Math.Round(end, 1);
            _procCfg.MeasureTopPx    = 0;
            _procCfg.MeasureBottomPx = 0;
            return true;
        }

        public double MeasureAreaXUm
        {
            get => _procCfg.MeasureAreaXUm;
            set { if (SetCfg(v => _procCfg.MeasureAreaXUm = v, _procCfg.MeasureAreaXUm, value)) RaiseGuideChanged(); }
        }

        /// <summary>_procCfg 필드용 setter 보조 — 값이 실제로 바뀌었을 때만 알림을 내보낸다.</summary>
        private bool SetCfg(Action<double> assign, double current, double value,
                            [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (Math.Abs(current - value) < 1e-9) return false;
            assign(value);
            OnPropertyChanged(name);
            return true;
        }

        // ── 화면 가이드라인 (ImageScaleRuler 오버레이) ────────────────────────
        // 분홍 측정창은 라이브든 불러온 이미지든 항상 같은 자리에 떠 있어야 한다 — 액적이 창 안에
        // 드는지, 창이 어긋났는지를 '측정하기 전에' 눈으로 판단하는 것이 이 가이드의 목적이다.
        // 값은 전부 이미지 픽셀. 설정(NozzlePitchPx 등)이 있으면 그것을 쓰고, 없으면 마지막 측정에서
        // 실측한 격자를 쓴다 — 한 번 측정하고 나면 그 뒤로는 라인이 그 자리에 고정된다.
        private (double OriginXPx, double PitchPx, int Count)? _lastGrid;

        private double Upp => Math.Max(0.0001, _procCfg.MicronsPerPixel);

        // 우선순위: 설정 픽셀값 → 시야·피치에서 계산(µm ÷ 스케일).
        // 검출(DropWatcherProcessor)이 쓰는 규칙과 <b>같은 순서</b>다 — 다르면 화면의 창은 액적 위에
        // 얹혀 있는데 측정은 딴 자리를 뒤진다(실장 2026-08-06: 가이드 113px / 검출 371px → 15개 중 5개).
        // 실측 격자(_lastGrid)는 여기서 쓰지 않고, 측정 때 설정값이 비어 있으면 설정에 적어 넣는다.
        public double GuidePitchPx  => _procCfg.NozzlePitchPx   > 0 ? _procCfg.NozzlePitchPx
                                     : _procCfg.NozzlePitchUm > 0 ? _procCfg.NozzlePitchUm / Upp : 0;
        public double GuideOriginPx => _procCfg.NozzleOriginXPx > 0 ? _procCfg.NozzleOriginXPx : GuidePitchPx / 2.0;
        public double GuideWindowPx => _procCfg.MeasureAreaXPx  > 0 ? _procCfg.MeasureAreaXPx  : MeasureAreaXUm / Upp;
        public double GuideTopPx    => _procCfg.MeasureTopPx    > 0 ? _procCfg.MeasureTopPx    : _procCfg.NozzleYPixel + MeasureStartUm / Upp;
        public double GuideBottomPx => _procCfg.MeasureBottomPx > 0 ? _procCfg.MeasureBottomPx : _procCfg.NozzleYPixel + MeasureEndUm   / Upp;

        /// <summary>화면에 실제로 서 있는 ROI 요약 — 스케일·피치가 맞는지 눈으로 검산하는 줄.</summary>
        public string GuideSummary
        {
            get
            {
                double pitch = GuidePitchPx;
                if (pitch < 2) return Common.Loc.T("Dw_Roi_NoScale");

                int w = CurrentFrame?.PixelWidth ?? _procCfg.ExpectedImageWidth;
                string cols = w > 0
                    ? " · " + Common.Loc.T("Dw_Roi_Windows", (int)Math.Max(0, (w - GuideOriginPx) / pitch) + 1)
                    : "";
                // 실측 간격을 나란히 보여 준다 — 설정값과 크게 다르면 피치나 스케일이 틀렸다는 뜻이고,
                // 그 판단을 화면에서 바로 할 수 있어야 [격자 자동 맞춤]을 누를지 결정할 수 있다.
                string meas = _lastGrid is { PitchPx: > 0 } g
                    ? " · " + Common.Loc.T("Dw_Roi_Measured", g.PitchPx.ToString("F1"))
                    : "";

                // 창 폭은 간격 대비 비율로 같이 보여 준다 — 절대 픽셀만 보면 좁은지 알 수 없는데,
                // 너무 좁으면 ROI 가 조금만 어긋나도 액적이 창 밖으로 빠져 안 잡힌다.
                double win = Math.Min(GuideWindowPx, pitch);
                return Common.Loc.T("Dw_Roi_Summary",
                           pitch.ToString("F1"), _procCfg.NozzlePitchUm.ToString("F0"),
                           win.ToString("F0"), (win / pitch * 100).ToString("F0"),
                           Upp.ToString("F3"),
                           GuideTopPx.ToString("F0"), GuideBottomPx.ToString("F0"))
                       + cols + meas;
            }
        }

        private void RaiseGuideChanged()
        {
            OnPropertyChanged(nameof(GuidePitchPx));
            OnPropertyChanged(nameof(GuideOriginPx));
            OnPropertyChanged(nameof(GuideWindowPx));
            OnPropertyChanged(nameof(GuideTopPx));
            OnPropertyChanged(nameof(GuideBottomPx));
            OnPropertyChanged(nameof(GuideSummary));
            // 픽셀로 굳은 구간이면 µm 칸이 스케일·노즐면·↑↓ 에 따라 달라진다.
            OnPropertyChanged(nameof(MeasureStartUm));
            OnPropertyChanged(nameof(MeasureEndUm));
        }

        // ── ROI 미세 이동 ─────────────────────────────────────────────────────
        // 라이브로 토출을 보면서 액적이 창 한가운데 오도록 맞추는 용도. 설정 파일을 열거나
        // µm 를 되짚어 계산하지 않고 화면을 보며 바로 맞출 수 있어야 쓸모가 있다.
        // 이동량은 픽셀 — 스케일이 바뀌어도 화면에서 움직인 만큼 그대로 남는다.
        private double _guideStepPx = 5;
        public double GuideStepPx { get => _guideStepPx; set => SetProperty(ref _guideStepPx, Math.Max(1, value)); }

        /// <summary>ROI 를 상하좌우로 <see cref="GuideStepPx"/> 만큼 옮긴다. 인자: L/R/U/D.</summary>
        private void NudgeGuide(string dir)
        {
            double step = Math.Max(1, GuideStepPx);
            switch (dir)
            {
                case "L": NozzleOriginXPx = Math.Max(0, GuideOriginPx - step); break;
                case "R": NozzleOriginXPx = GuideOriginPx + step;              break;
                case "U": ShiftBand(-step); break;
                case "D": ShiftBand(+step); break;
            }
        }

        /// <summary>측정 구간(초록 기준선)을 통째로 옮긴다 — 폭은 유지된다.</summary>
        private void ShiftBand(double dy)
        {
            // µm 로만 잡혀 있던 구간을 픽셀로 굳힌 뒤 옮긴다. 이후로는 스케일이 바뀌어도
            // 사용자가 눈으로 맞춘 자리에 그대로 남는다.
            int top = (int)Math.Round(Math.Max(0, GuideTopPx    + dy));
            int bot = (int)Math.Round(Math.Max(top + 4, GuideBottomPx + dy));

            _procCfg.MeasureTopPx    = top;
            _procCfg.MeasureBottomPx = bot;
            RaiseGuideChanged();
        }

        private IReadOnlyList<Vision.NozzleMeasureMark>? _measureMarks;
        /// <summary>측정 결과 마커(초록). 측정 전이나 미검출이면 null 이라 분홍 가이드만 남는다.</summary>
        public IReadOnlyList<Vision.NozzleMeasureMark>? MeasureMarks
        {
            get => _measureMarks;
            private set => SetProperty(ref _measureMarks, value);
        }

        // 가이드 격자를 픽셀로 고정하는 입력값 — _procCfg 와 같은 인스턴스를 보므로
        // [교정값 저장]이 그대로 파일에 기록한다. 0 이면 마지막 실측 격자를 쓴다.
        public double NozzlePitchPx
        {
            get => _procCfg.NozzlePitchPx;
            set
            {
                if (Math.Abs(_procCfg.NozzlePitchPx - value) < 1e-9) return;
                _procCfg.NozzlePitchPx = value;
                OnPropertyChanged();
                RaiseGuideChanged();
            }
        }

        public double NozzleOriginXPx
        {
            get => _procCfg.NozzleOriginXPx;
            set
            {
                if (Math.Abs(_procCfg.NozzleOriginXPx - value) < 1e-9) return;
                _procCfg.NozzleOriginXPx = value;
                OnPropertyChanged();
                RaiseGuideChanged();
            }
        }

        // ── 캘리브레이션 ───────────────────────────────────────────────────────
        // 부피/직경/속도/낙하위치의 절대값이 µm/px 에 비례하므로 실장에서 반드시 교정한다.
        // 교정법: 실제 노즐 피치(µm)를 입력 → 검출 액적들의 평균 픽셀 피치로 µm/px 산출.

        // 헤드 사양상 인접 노즐 간 실제 거리[µm]. (예: 100dpi ≈ 254µm) — 실제 헤드값으로 입력.
        // 여기도 _procCfg 직결 — 화면에 따로 들고 있으면 config 값과 갈라진다(위 Measure Parameter 참고).
        public double NozzlePitchUm
        {
            get => _procCfg.NozzlePitchUm;
            set
            {
                if (!SetCfg(v => _procCfg.NozzlePitchUm = v, _procCfg.NozzlePitchUm, value)) return;
                // 장비 설정에도 즉시 반영 — 레시피 화면의 '노즐 정보'와 같은 값이어야 한다.
                // 여기서 교정으로 피치를 확정하고 저쪽에서 옛값을 보면 그 순간 다시 갈라진다.
                if (IJPSystem.Platform.Infrastructure.Config.MachineSettings.IsReady && value > 0)
                    IJPSystem.Platform.Infrastructure.Config.MachineSettings.Current
                        .Set(MachineSettingsStore.Keys.NozzlePitchUm, value);
                RaiseGuideChanged();
            }
        }

        // µm/px — _procCfg 와 동기(같은 인스턴스라 분석에 즉시 반영). 교정 버튼으로 자동 산출되거나 직접 입력.
        public double MicronsPerPixel
        {
            get => _procCfg.MicronsPerPixel;
            set
            {
                if (Math.Abs(_procCfg.MicronsPerPixel - value) < 1e-9) return;
                _procCfg.MicronsPerPixel = value;
                OnPropertyChanged();
                RaiseGuideChanged();   // µm 로 잡힌 가이드(창 폭·측정 구간)가 스케일에 딸려 움직인다
            }
        }

        // 노즐면(토출 시작) Y[px] — 낙하거리/속도의 기준. 화면 상단이 노즐면이 아니면 조정.
        public double NozzleYPixel
        {
            get => _procCfg.NozzleYPixel;
            set
            {
                if (Math.Abs(_procCfg.NozzleYPixel - value) < 1e-9) return;
                _procCfg.NozzleYPixel = value;
                OnPropertyChanged();
                RaiseGuideChanged();   // µm 로 잡힌 세로 구간은 노즐면 기준이다
            }
        }

        // ── 측정 그래프 (노즐별 Velocity / Drop Position / Volume) ─────────────
        // 측정 전에는 비어 있고, 측정하면 BuildDropletCharts 가 오버레이와 같은 데이터로 채운다.
        // 값만 넘기고 그리는 것은 CategoryLineChart(WPF) 가 한다 — 제어 PC 는 Skia 텍스트 렌더가
        // 깨져 축 숫자가 통째로 사라진다. [[project-control-pc-skia-font]]
        public double[] VelocityValues { get; private set; } = Array.Empty<double>();
        public double[] PositionValues { get; private set; } = Array.Empty<double>();
        public double[] VolumeValues   { get; private set; } = Array.Empty<double>();

        /// <summary>X 축 라벨(노즐 번호) — 세 차트가 같은 축을 쓴다.</summary>
        public string[] ChartLabels { get; private set; } = Array.Empty<string>();

        // 한 프레임에 노즐들이 가로로 늘어선 구조 → X축은 항상 노즐 번호(시간축 아님).
        private const string XAxisName = "Nozzle #";

        // 차트 헤더 제목 — 축 이름만으로는 무슨 그래프인지 안 보인다(실장 피드백 2026-07-23).
        // 각 차트 위에 명시적인 제목을 표시한다. 가운데 차트는 측정 방식에 따라 의미가 바뀐다.
        public string VelocityChartTitle => Common.Loc.T("Dw_Chart_Velocity");
        public string VolumeChartTitle   => Common.Loc.T("Dw_Chart_Volume");

        private string _positionChartTitle = Common.Loc.T("Dw_Chart_Position");
        public string PositionChartTitle
        {
            get => _positionChartTitle;
            private set => SetProperty(ref _positionChartTitle, value);
        }

        // 가운데 차트의 Y 축 이름 — 단일프레임은 '낙하 위치', 2점 측정은 'Δt 낙하거리'라 바뀐다.
        private string _positionYAxisTitle = "Drop Position (um)";
        public string PositionYAxisTitle
        {
            get => _positionYAxisTitle;
            private set => SetProperty(ref _positionYAxisTitle, value);
        }

        // ── 커맨드 ────────────────────────────────────────────────────────────
        public ICommand SetDelay1Command           { get; }
        public ICommand SetDelay2Command           { get; }
        public ICommand AbortCommand               { get; }
        public ICommand OpenImageCommand           { get; }
        public ICommand MeasureVelocityCommand     { get; }
        public ICommand TimeIntervalMeasureCommand { get; }
        public ICommand ToggleLiveViewCommand      { get; }
        public ICommand CalibrateScaleCommand      { get; }
        public ICommand SaveCalibrationCommand     { get; }
        /// <summary>화면의 액적에서 격자(간격·1번 X)를 읽어 가이드라인을 그 자리에 고정한다.</summary>
        public ICommand AutoFitGridCommand         { get; }
        public ICommand NudgeGuideCommand          { get; }
        public ICommand ToggleSpitCommand          { get; }
        public ICommand CaptureFocusReferenceCommand { get; }
        public ICommand ToggleStrobeCommand        { get; }

        public DropWatcherViewModel(MainViewModel mainVM)
        {
            // 실장 크래시(2026-07-23, 화면 진입 즉사) 지점 특정용 브레드크럼 — 원인 확정 후 정리 예정.
            LoggerService.WriteToFile("INFO", "[DW] VM init 시작");
            _mainVM = mainVM;
            _vision = mainVM.GetController().GetMachine().Vision;
            _cfgPath = PathUtils.GetConfigPath("DropWatcherConfig.json");
            _procCfg = new ConfigLoader().LoadDropWatcherConfig(_cfgPath);

            // 노즐 피치는 <b>장비 설정</b>이 기준이다 — 레시피 화면의 '노즐 정보'와 같은 값을 본다.
            // 같은 물리량을 두 곳에서 들고 있으면 반드시 갈라진다(2026-08-07 에만 같은 종류의
            // 버그를 두 번 잡았다: 가이드 113px vs 검출 371px, 화면 60µm vs 설정 150µm).
            // 장비 설정이 비어 있으면(미입력) config 값을 그대로 쓴다 — 기존 현장이 안 깨진다.
            if (IJPSystem.Platform.Infrastructure.Config.MachineSettings.IsReady)
            {
                double machinePitch = IJPSystem.Platform.Infrastructure.Config.MachineSettings.Current
                    .GetDouble(MachineSettingsStore.Keys.NozzlePitchUm);
                if (machinePitch > 0) _procCfg.NozzlePitchUm = machinePitch;
            }
            _proc   = new DropWatcherProcessor(_procCfg);

            // 실장은 iCore Modbus, 가상은 지연을 가상 카메라로 흘려보내는 대역.
            if (_vision is IJPSystem.Drivers.Vision.VirtualVisionDriver vvd)
            {
                _strobe = new VirtualStrobe(us => vvd.VirtualStrobeDelayUs = us);
            }
            else
            {
                // 한 포트(COM12)에 조명 컨트롤러가 2대라 카메라로 대상을 지목한다(sID 는 config).
                _strobeCfg = new ConfigLoader().LoadStrobeConfig(PathUtils.GetConfigPath("StrobeConfig.json"));
                _strobe    = new ICoreStrobe(_strobeCfg, CamId);
            }

            // 트리거 체인 — 실장은 NI-DAQmx 어댑터, 가상은 가상 카메라의 트리거 시뮬레이션을 구동.
            _trigCfg = new ConfigLoader().LoadTriggerChainConfig(PathUtils.GetConfigPath("TriggerChainConfig.json"));
            _trigger = _vision is IJPSystem.Drivers.Vision.VirtualVisionDriver v
                ? new VirtualTriggerChain(_trigCfg, () => v.SimulateHardwareTrigger(CamId))
                : new NiDaqTriggerChain(_trigCfg,
                        msg => _mainVM.AddLog($"[VISION] DropWatcher: {msg}", LogLevel.Warning));

            LoggerService.WriteToFile("INFO", "[DW] 디바이스 어댑터(스트로브/트리거) 준비 완료");
            _twoPoint = new DropVelocitySequence(_strobe, GrabAsync, _proc, _procCfg);

            SetDelay1Command           = new RelayCommand(_ => ExecuteSetDelay(1));
            SetDelay2Command           = new RelayCommand(_ => ExecuteSetDelay(2));
            AbortCommand               = new RelayCommand(async _ => await ExecuteAbortAsync());
            OpenImageCommand           = new RelayCommand(_ => ExecuteOpenImage(), _ => !IsLiveView);
            MeasureVelocityCommand     = new RelayCommand(async _ => await ExecuteMeasureAsync("Measure Velocity"),      _ => !IsBusy);
            TimeIntervalMeasureCommand = new RelayCommand(async _ => await ExecuteTwoPointMeasureAsync(), _ => !IsBusy);
            ToggleLiveViewCommand      = new RelayCommand(_ => ToggleLiveView());
            CalibrateScaleCommand      = new RelayCommand(async _ => await ExecuteCalibrateScaleAsync(), _ => !IsBusy);
            SaveCalibrationCommand     = new RelayCommand(_ => ExecuteSaveCalibration());
            AutoFitGridCommand         = new RelayCommand(async _ => await ExecuteAutoFitGridAsync(), _ => !IsBusy);
            // 라이브 중에도 눌러야 의미가 있다(액적을 보면서 맞추는 것이 목적) → CanExecute 제한 없음.
            NudgeGuideCommand          = new RelayCommand(p => NudgeGuide(p as string ?? ""));
            ToggleSpitCommand          = new RelayCommand(async _ => await ExecuteToggleSpitAsync());
            CaptureFocusReferenceCommand = new RelayCommand(_ => ExecuteCaptureFocusReference(), _ => !IsBusy);
            ToggleStrobeCommand        = new RelayCommand(_ => ExecuteToggleStrobe());

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _pollTimer.Tick += (_, _) =>
            {
                CamStatus = _vision.GetStatus(CamId);
                RefreshTriggerStatus();
            };
            _pollTimer.Start();

            _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };  // 약 5 fps
            _liveTimer.Tick += async (_, _) => await LiveGrabAsync();

            CamStatus = _vision.GetStatus(CamId);

            bool isVirtual = _vision is IJPSystem.Drivers.Vision.VirtualVisionDriver;
            if (isVirtual && File.Exists(SampleImagePath))
            {
                // 가상 모드: 샘플 Raw 를 바로 표시 — 카메라 없이 측정 연습용(보이는 것 = 측정 대상)
                _measureSourcePath = SampleImagePath;
                CurrentImagePath   = SampleImagePath;
            }
            else if (!isVirtual && CamStatus.IsConnected)
            {
                // 실장: 진입 즉시 Live 자동 시작 — 샘플 정지 이미지가 실영상처럼 보여
                // "카메라가 안 산다"는 혼동을 준 실장 피드백(2026-07-23) 반영. 이탈 시 Dispose 가 정지.
                ToggleLiveView();
            }
            // 실장 + 카메라 미연결: 아무것도 띄우지 않는다(연결 배지가 상태를 말해준다).

            LoggerService.WriteToFile("INFO", "[DW] 차트 구성 시작");
            BuildCharts();

            // 언어를 바꾸면 Loc.T 로 굳혀 둔 줄들을 다시 푼다. 체인/조명/프레임 줄은 타이머가
            // 매 틱 다시 쓰므로 스스로 따라오고, 여기 적힌 것만 알려 주면 된다.
            Common.Loc.LanguageChanged += OnLanguageChanged;

            LoggerService.WriteToFile("INFO", "[DW] VM init 완료");
        }

        private void OnLanguageChanged()
        {
            OnPropertyChanged(nameof(GuideSummary));
            OnPropertyChanged(nameof(VelocityChartTitle));
            OnPropertyChanged(nameof(VolumeChartTitle));
            // LastResultText / PositionChartTitle 은 측정 결과의 사본이라 건드리지 않는다 —
            // 다음 측정에서 새 언어로 다시 쓰인다.
        }

        // Set Delay Time 버튼 — 현재 Delay Time 을 Delay 1/2 로 저장하고 스트로브에 실제로 적용한다.
        // (스트로브 미연결이면 값만 저장 — 2점 측정 시 다시 시도한다)
        private void ExecuteSetDelay(int which)
        {
            if (which == 1) Delay1Us = DelayTimeUs;
            else            Delay2Us = DelayTimeUs;
            SaveRunValues();

            // Applied Delay 는 스트로브에 실제로 쓴 뒤에만 바꾼다 — 미연결인데 바꾸면
            // 스트로브는 옛 값으로 찍는데 속도는 새 값으로 나눈다.
            if (!EnsureStrobe())
            {
                _mainVM.AddLog($"[VISION] DropWatcher: Delay {which} = {DelayTimeUs:F1}us (값만 저장 — 스트로브 미연결)",
                               LogLevel.Warning);
                return;
            }

            try
            {
                _strobe.SetDelayMicroseconds(DelayTimeUs);
                AppliedDelayUs = DelayTimeUs;   // 리드백이 되면 아래에서 그 값으로 덮는다
                _mainVM.AddLog($"[VISION] DropWatcher: Delay {which} = {DelayTimeUs:F1}us 적용", LogLevel.Info);

                // 커미셔닝 검증 — LabVIEW 원본처럼 쓰기 직후 리드백으로 통신/주소를 확인한다.
                // ★ 비교는 <b>us 로 해석한 값</b>으로 한다. raw 를 그대로 견주면 float32 기종에서
                //   늘 어긋난 것으로 보인다 — 890.0us 의 raw 는 1147043840(0x445E8000)이라
                //   890 과 같을 수가 없다. 2026-09-07 11호기에서 멀쩡히 왕복하는 스트로브를 두고
                //   "주소/스케일 확인" 이 떠서, 잘 붙은 장치를 의심하게 만들었다.
                double? echoed = _strobe.ReadDelayMicroseconds();
                var raw = _strobe.TryReadDelayRaw();
                if (echoed != null)
                {
                    bool match = Math.Abs(echoed.Value - DelayTimeUs) <= 0.5;   // 부동소수 왕복 오차 여유
                    // 어긋나면 리드백 해석(주소/스케일)을 믿을 수 없다 — 쓴 값을 그대로 둔다.
                    if (match) AppliedDelayUs = echoed.Value;
                    _mainVM.AddLog(
                        $"[VISION] DropWatcher: 스트로브 리드백 {echoed.Value:F1}us (raw={raw}) " +
                        (match ? "— 일치" : $"— 쓴 값({DelayTimeUs:F1}us)과 다름. 주소/스케일 확인"),
                        match ? LogLevel.Success : LogLevel.Warning);
                }
                else
                    _mainVM.AddLog("[VISION] DropWatcher: 스트로브 리드백 실패/미지원 — 쓰기 자체는 성공",
                                   LogLevel.Warning);
            }
            catch (Exception ex)
            {
                _strobeReady = false;   // 통신 끊김 → 다음 사용 시 재연결 시도
                // 예외 타입이 진단 키다: TimeoutException=보레이트/UnitId, SlaveException=레지스터 주소.
                _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 지연 적용 실패({ex.GetType().Name}): {ex.Message}",
                               LogLevel.Error);
            }
        }

        // ── 스트로브 조명 수동 온/오프 (커미셔닝용 — 발광 여부를 라이브 배경 밝기로 확인) ──
        private bool _isStrobeOn;
        public bool IsStrobeOn
        {
            get => _isStrobeOn;
            private set
            {
                if (SetProperty(ref _isStrobeOn, value)) OnPropertyChanged(nameof(StrobeLabel));
            }
        }
        // 아이콘은 XAML 의 벡터 Path 가 그린다(이모지는 제어PC 글꼴에 따라 렌더가 달라짐).
        public string StrobeLabel => IsStrobeOn ? "ON" : "OFF";

        private void ExecuteToggleStrobe()
        {
            if (!EnsureStrobe()) return;   // 연결 실패 로그는 EnsureStrobe 가 남긴다
            try
            {
                bool next = !IsStrobeOn;
                _strobe.Enable(next);
                IsStrobeOn = next;
                // Operation(0x300) 을 쓰고 리드백까지 확인한다 — 실패하면 위 Enable 이 예외를 던진다.
                ushort mode = next ? _strobe.ExpectedRunMode : (ushort)0;
                _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 발광 {(next ? "ON" : "OFF")} " +
                               $"(Operation=0x300 ← {mode} {ModeName(mode)}, 리드백 확인됨)", LogLevel.Info);

                // ★여기까지 성공해도 눈에 불이 안 보일 수 있다. Pulse 는 트리거가 와야 한 번 발광하기
                //   때문이다 — 쓰기가 다 맞았는데 어두우면 배선이 아니라 트리거를 봐야 한다.
                if (next && mode == 2) WarnIfPulseWithoutTrigger();
            }
            catch (Exception ex)
            {
                _strobeReady = false;
                _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 온/오프 실패({ex.GetType().Name}): {ex.Message}",
                               LogLevel.Error);
            }
        }

        private static string ModeName(ushort mode) => mode switch
        {
            0 => "OFF",
            1 => "Continuous",
            2 => "Pulse",
            _ => "?"
        };

        /// <summary>
        /// Pulse 로 켠 뒤 "왜 어두운가" 를 로그로 답한다.
        ///
        /// <para>Pulse(2)는 트리거가 들어올 때 한 번 발광한다. 그래서 트리거원이 Digital IO 인데
        /// 트리거 체인이 돌지 않으면 <b>모든 쓰기가 성공하고도 LED 는 계속 어둡다</b> — 고장이 아니라
        /// 정상 동작이다. 이 안내가 없으면 배선·전원·포트를 뒤지게 된다(2026-09-07 11호기, NI 런타임
        /// 미설치로 트리거 체인이 죽어 있었다).</para>
        /// </summary>
        private void WarnIfPulseWithoutTrigger()
        {
            ushort? src = _strobe.ReadTriggerInput();

            if (src == 0)   // Internal — 스스로 발진하므로 트리거와 무관하게 켜져야 한다
            {
                _mainVM.AddLog("[VISION] DropWatcher: 트리거원 Internal(0) — 자체 발진이라 토출과 무동기입니다. " +
                               "액적이 정지해 보이지 않으니 측정 전에 Digital IO(1) 로 되돌릴 것.", LogLevel.Warning);
                return;
            }

            if (src == null)
            {
                _mainVM.AddLog("[VISION] DropWatcher: 트리거원(0x301) 을 읽지 못했습니다 — 어두우면 트리거부터 확인.",
                               LogLevel.Info);
                return;
            }

            // Digital IO(1): 외부 트리거가 있어야만 발광한다.
            if (!_trigger.IsRunning)
                _mainVM.AddLog("[VISION] DropWatcher: 트리거원 Digital IO(1) 인데 트리거 체인이 정지 상태입니다 — " +
                               "Pulse 는 트리거가 와야 발광하므로 불이 안 들어오는 게 정상입니다. " +
                               "먼저 트리거를 시작하세요(NI 런타임 미설치면 그것부터). " +
                               "LED·전원만 확인하려면 StrobeConfig.json 의 CAM_DW RunMode 를 1(Continuous)로 두고 재시작.",
                               LogLevel.Warning);
            else
                _mainVM.AddLog("[VISION] DropWatcher: 트리거원 Digital IO(1) · 트리거 체인 동작 중 — " +
                               "그래도 어두우면 iPulse Configurator 의 LED Enable 채널과 정격전류를 확인하세요.",
                               LogLevel.Info);
        }

        /// <summary>스트로브에서 지연을 되읽어 Applied Delay 를 맞춘다. 읽지 못하면 값을 건드리지 않는다.</summary>
        private bool RefreshAppliedDelay()
        {
            try
            {
                if (_strobe.ReadDelayMicroseconds() is double us) { AppliedDelayUs = us; return true; }
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 지연 리드백 실패({ex.GetType().Name}): {ex.Message}",
                               LogLevel.Warning);
            }
            return false;
        }

        /// <summary>
        /// 화면 운전값(Frequency·Duration·Delay)만 파일에 적는다. 디스크의 설정을 새로 읽어 이 키들만
        /// 바꿔 쓰므로, 아직 [교정값 저장]을 누르지 않은 교정 편집은 파일에 새지 않는다.
        /// </summary>
        private void SaveRunValues()
        {
            try
            {
                var loader = new ConfigLoader();
                var disk = loader.LoadDropWatcherConfig(_cfgPath);
                disk.SpitFrequencyHz = _procCfg.SpitFrequencyHz;
                disk.SpitDurationSec = _procCfg.SpitDurationSec;
                disk.DelayTimeUs     = _procCfg.DelayTimeUs;
                disk.Delay1Us        = _procCfg.Delay1Us;
                disk.Delay2Us        = _procCfg.Delay2Us;
                loader.SaveDropWatcherConfig(_cfgPath, disk);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: 운전값 저장 실패: {ex.Message}", LogLevel.Warning);
            }
        }

        // 스트로브 지연 컨트롤러 연결 보장. 실장 COM 포트가 없어도 화면은 떠야 하므로 지연 초기화 + 실패 허용.
        private bool EnsureStrobe()
        {
            if (_strobeReady) return true;
            try
            {
                _strobe.Init();
                _strobe.Enable(true);
                _strobeReady = _strobe.IsConnected;
                if (_strobeReady)
                {
                    IsStrobeOn = true;   // 연결 시 Enable(true)로 켠 상태와 동기화
                    // sID 는 카메라별 배정이라 config 전체가 아니라 이 컨트롤러 인스턴스에서 읽는다.
                    string port = _strobeCfg != null
                        ? $" ({_strobeCfg.ComPort}, {_strobeCfg.BaudRate}bps, sID {(_strobe as ICoreStrobe)?.UnitId}, " +
                          $"Delay Reg 0x{_strobeCfg.DelayRegister:X3} {(_strobeCfg.DelayIsFloat32 ? "float32" : "int")})"
                        : "";
                    _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 연결됨(포트 열림){port} — 장비 응답은 Delay 적용/리드백으로 확인",
                                   LogLevel.Info);
                    // 컨트롤러에 남아 있던 지연을 읽어 Applied Delay 로 보여 준다(없으면 "—" 유지).
                    RefreshAppliedDelay();
                    // 연결과 동시에 Enable(true) 로 켰다. Pulse 면 여기서도 트리거가 없어 어두울 수 있으므로
                    // 토글과 똑같이 이유를 남긴다(첫 점등이 대개 이 경로다).
                    if (_strobe.ExpectedRunMode == 2) WarnIfPulseWithoutTrigger();
                }
            }
            catch (Exception ex)
            {
                _strobeReady = false;
                // 포트 열기 실패(포트 없음/점유)와 Modbus 무응답(보레이트/UnitId)을 구분할 수 있게 타입도 남긴다.
                _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 연결 실패({ex.GetType().Name}): {ex.Message}",
                               LogLevel.Warning);
            }
            return _strobeReady;
        }

        // ── Spit DW — 토출 개시/중단 토글 ──────────────────────────────────────
        // 화면의 Nozzle Select 결과(NozzleControlGlobal)와 Frequency 입력으로 토출을 시작한다.
        // (LabVIEW 5_WIZ_Set Nozzle and WF with DW.vi 의 "Spit DW" 불리언 컨트롤)
        private async Task ExecuteToggleSpitAsync()
        {
            if (IsSpitting) { await StopSpitAsync(); return; }

            var nozzles = Nozzle.NozzleControlGlobal.Instance.UsingNozzle.UsingNozzles;
            var settings = new SpitSettings { Nozzles = nozzles, FrequencyHz = FrequencyHz };

            // 입력 검사·범위 밖 노즐 경고는 SpitService 가 한다 — 화면마다 되풀이하면 한 곳이 빠진다.
            if (!SpitService.TryStart(settings, out string? reason))
            {
                _mainVM.AddLog($"[VISION] DropWatcher: Spit — {reason}", LogLevel.Warning);
                return;
            }
            SaveRunValues();   // 실제로 토출한 Frequency·Duration 을 다음 실행에도 남긴다

            // 토출이 돌기 시작해야 분주기가 셀 펄스가 생긴다 → 스핏 다음에 트리거 체인 기동.
            try
            {
                ApplyCameraForStrobe();          // 스트로브 촬영용 노출/조명 설정

                // 카메라를 먼저 트리거 대기로 만든 뒤 체인을 켠다 — 순서가 반대면
                // 모드를 바꾸는 사이에 나간 트리거를 카메라가 못 받는다.
                // (트리거 체인과 같은 원칙: 소비자를 arm 한 다음 공급을 켠다)
                _vision.SetHardwareTrigger(CamId, true);
                // 이전 회차의 프레임이 창에 남아 있으면 방금 기동한 체인이 이미 정상인 것처럼 보인다.
                _frameRate.Reset();
                _chainStartFailed = false;
                _trigger.Start(FrequencyHz);
                OnPropertyChanged(nameof(IsTriggerSynced));
                _mainVM.AddLog($"[VISION] DropWatcher: 트리거 체인 기동 — 분주 1/{_trigCfg.DivideRatio}, " +
                               $"실촬영 {_trigger.EffectiveFrameRateHz:F1}fps", LogLevel.Info);

                // 어느 카운터가 어느 핀으로 나가는지 남긴다 — 배선과 대조할 유일한 근거다.
                // (코드 기본값과 config 가 다를 때 이기는 쪽은 config 인데, 그게 안 보이면
                //  LED 가 안 켜졌을 때 배선부터 뜯게 된다)
                _mainVM.AddLog($"[VISION] DropWatcher: 트리거 배선 — {_trigCfg.Describe()}", LogLevel.Info);

                // 프레임 누락 위험은 조용히 넘기면 "그냥 느린 촬영"으로 보여 원인 추적이 어렵다.
                // 로그는 흘러가 버리므로 화면에도 띄운다 — 체인이 도는 내내 보여야 한다.
                TriggerWarning = _trigger.MarginWarning ?? "";
                if (HasTriggerWarning)
                    _mainVM.AddLog($"[VISION] DropWatcher: 트리거 경고 — {_trigger.MarginWarning}", LogLevel.Warning);
            }
            catch (Exception ex)
            {
                // 폴링이 500ms 뒤 덮어쓰므로 플래그로 남긴다 — 안 그러면 기동 실패가
                // "그냥 정지" 로 보여, 화면만 보고는 눌렀는데 안 켜진 건지 알 수 없다.
                _chainStartFailed = true;
                TriggerWarning = "";
                // ★ 카메라를 자유 실행으로 되돌린다. 체인이 죽었는데 트리거 대기로 두면
                //   오지 않는 트리거를 기다리며 화면이 통째로 멎어, 원인이 트리거가 아니라
                //   카메라 고장으로 보인다(제어PC에 NI 런타임이 없을 때가 바로 이 경로다).
                try { _vision.SetHardwareTrigger(CamId, false); } catch { }

                // 트리거 없이도 토출 자체는 유효하다(육안 확인 등). 다만 측정값은 신뢰할 수 없다.
                _mainVM.AddLog($"[VISION] DropWatcher: 트리거 체인 기동 실패: {ex.Message} " +
                               "— 촬영이 토출과 동기되지 않아 속도 측정값을 신뢰할 수 없습니다.", LogLevel.Error);
            }

            IsSpitting = true;

            // Duration 이 설정돼 있으면 그 시간 뒤 자동 정지(잉크 낭비/건조 방지).
            if (DurationSec > 0 && DurationSec < 3600)
                _ = AutoStopSpitAsync(TimeSpan.FromSeconds(DurationSec));
        }

        // 토출 중단 — Spit DW = OFF. 내부적으로 중단 명령 후 실제 idle 을 확인한다.
        /// <summary>
        /// 실적 문장에서 <b>진짜 0발</b>만 찾는다 — 앞자리가 숫자가 아닌 0.
        /// <c>"토출펄스(...) 0발"</c> 은 걸리고 <c>"토출펄스(...) 10020발"</c> 은 안 걸린다.
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex ZeroCountRe =
            new(@"(?<![0-9])0발", System.Text.RegularExpressions.RegexOptions.Compiled);

        private async Task<bool> StopSpitAsync()
        {
            // ★멈추기 <b>전에</b> 몇 발이 나갔는지 읽는다 — 멈춘 뒤에는 못 읽는다.
            //   "체인 기동됨" 은 태스크를 만들었다는 뜻일 뿐이다. 입력이 하나도 없어도 멀쩡히
            //   시작되므로, 이 숫자가 없으면 "펄스가 안 온 것" 과 "와도 안 보이는 것" 을 가를
            //   방법이 없다(스트로브 폭이 1µs 라 눈으로는 판별 불가).
            try
            {
                string? act = _trigger.ActivityText();
                if (!string.IsNullOrEmpty(act))
                    _mainVM.AddLog($"[VISION] DropWatcher: 트리거 실적 — {act}", LogLevel.Info);

                // 설정한 단자에서 하나도 안 잡혔으면, 그 자리에서 <b>모든 PFI 를 훑는다</b>.
                // 토출이 아직 도는 지금이 유일한 기회다 — 멈춘 뒤에는 셀 것이 없다.
                // "헤드가 안 낸다" 와 "다른 핀으로 들어온다" 를 가르는 유일한 방법이고,
                // 몇 초 걸리므로 <b>이미 잘못된 경우에만</b> 한다.
                //
                // ★"0발" 을 Contains 로 찾으면 안 된다 — <b>10020발</b> 에도 들어 있다.
                //   그래서 멀쩡히 1만 발이 들어온 회차에도 5초짜리 훑기가 돌았다
                //   (2026-11-24 10호기 루프백 시험). 앞자리가 숫자가 아닌 0 만 진짜 0 이다.
                if (act != null && ZeroCountRe.IsMatch(act))
                {
                    string? scan = _trigger.ScanInputs();
                    if (!string.IsNullOrEmpty(scan))
                        _mainVM.AddLog($"[VISION] DropWatcher: 입력 훑기 — {scan}", LogLevel.Warning);
                }
            }
            catch { /* 진단용이다. 여기서 실패해도 정지를 막지 않는다 */ }

            // 트리거 공급부터 차단(역순 정지) — 토출이 멎는 동안 헛 트리거가 나가지 않게.
            try { _trigger.Stop(); OnPropertyChanged(nameof(IsTriggerSynced)); }
            catch (Exception ex) { _mainVM.AddLog($"[VISION] DropWatcher: 트리거 체인 정지 실패: {ex.Message}", LogLevel.Warning); }

            // 정지하면 경고·실패 표시도 같이 내린다 — 남겨 두면 다음 기동 때 지난 회차의
            // 경고를 지금 것으로 읽게 된다.
            TriggerWarning    = "";
            _chainStartFailed = false;
            RefreshTriggerStatus();

            // 공급이 끊긴 뒤 카메라를 자유 실행으로 되돌린다 — 트리거 모드로 남으면 라이브뷰가 멎는다.
            try { _vision.SetHardwareTrigger(CamId, false); }
            catch (Exception ex) { _mainVM.AddLog($"[VISION] DropWatcher: 카메라 트리거 해제 실패: {ex.Message}", LogLevel.Warning); }

            bool idle = await SpitService.StopAsync();

            IsSpitting = Spit.IsSpitting;
            if (!idle)
                // 정지 미확인을 성공처럼 넘기면 헤드가 계속 토출 중일 수 있다.
                _mainVM.AddLog("[VISION] DropWatcher: Spit 중단 후에도 정지가 확인되지 않았습니다. 헤드 상태를 확인하세요.",
                               LogLevel.Error);
            return idle;
        }

        private async Task AutoStopSpitAsync(TimeSpan after)
        {
            try
            {
                await Task.Delay(after);
                if (IsSpitting)
                {
                    _mainVM.AddLog($"[VISION] DropWatcher: Duration({DurationSec:F0}s) 경과 — Spit 자동 정지", LogLevel.Info);
                    await StopSpitAsync();
                }
            }
            catch { /* 화면 종료 등 — 무시 */ }
        }

        // Abort — 토출/측정 중단.
        // (LabVIEW METEOR PCC Func 의 Abort → BUSY 재시도 → isBusy 폴링 절차)
        //
        // 순서가 중요하다: 촬영 루프를 먼저 끊어야 중단 도중에 새 프레임을 찍지 않는다.
        //   ① 진행 중인 측정 취소  ② 라이브 뷰 정지  ③ 토출 중단 + 실제 정지 확인  ④ 스트로브 소등
        //
        // ※ 소프트웨어 중단이다. 모션·펌프·밸브는 멈추지 않으며 비상정지를 대체하지 않는다.
        private async Task ExecuteAbortAsync()
        {
            _mainVM.AddLog("[VISION] DropWatcher: Abort 요청", LogLevel.Warning);

            _measureCts?.Cancel();                 // ① 측정 루프 중단(다음 await 지점에서 빠져나온다)
            if (IsLiveView) ToggleLiveView();      // ② 연속 캡쳐 정지

            bool idle = await StopSpitAsync();               // ③ 토출 중단 + idle 확인

            // ④ 발광 소등 — 중단 후 스트로브가 계속 켜져 있을 이유가 없다. 미연결이면 건너뛴다.
            if (_strobeReady)
            {
                try { _strobe.Enable(false); IsStrobeOn = false; }
                catch (Exception ex)
                {
                    _strobeReady = false;
                    _mainVM.AddLog($"[VISION] DropWatcher: 스트로브 소등 실패: {ex.Message}", LogLevel.Warning);
                }
            }

            IsBusy = false;
            RaiseMeasureCanExecute();

            // 개별 사유는 StopSpitAsync 가 이미 로그로 남겼다. 여기선 화면 요약만.
            LastResultText = Common.Loc.T(idle ? "Dw_Res_Aborted" : "Dw_Res_AbortFailed");
            ClearResultCard();
        }

        // Measure Velocity / Time Interval Measure — OpenCV(DropWatcherProcessor)로 액적 분석.
        //
        // 실측 DW Raw 는 "한 프레임에 노즐들이 가로로 늘어선" 구조다(스트로브가 액적을 얼림).
        // 따라서 컬럼 = 노즐이고, 속도 = 낙하거리/스트로브 지연 → 단일 프레임 분석이 맞다.
        // (위상 스윕으로 여러 장을 훑는 방식은 이 장비 구조와 맞지 않아 사용하지 않는다)
        //
        // 대상: 지금 화면에 떠 있는 이미지(_measureSourcePath). 라이브 중이면 그 자리에서 1장 캡쳐.
        // → 보이는 것과 측정 대상이 항상 같다. 샘플을 분석하고 싶으면 샘플 파일을 열면 된다.
        private async Task ExecuteMeasureAsync(string action)
        {
            // 라이브와 동시에 캡쳐하면 같은 카메라 스트림을 두 곳에서 만져 드라이버가 죽는다.
            bool wasLive = IsLiveView;
            if (wasLive) ToggleLiveView();
            await WaitLiveGrabDoneAsync();

            IsBusy = true;
            RaiseMeasureCanExecute();
            var cts = NewMeasureCts();
            try
            {
                VisionImage frame;
                string src;
                if (!string.IsNullOrEmpty(_measureSourcePath) && File.Exists(_measureSourcePath))
                {
                    frame = new VisionImage { CameraId = CamId, FilePath = _measureSourcePath, IsValid = true };
                    src   = string.Equals(_measureSourcePath, SampleImagePath, StringComparison.OrdinalIgnoreCase)
                            ? "Raw 샘플" : Path.GetFileName(_measureSourcePath);
                }
                else
                {
                    // 라이브 화면(파일 없음) → 측정용 1장은 기록으로 남긴다.
                    frame = await _vision.CaptureAsync(CamId, saveToDisk: true);
                    src   = "라이브 캡쳐";
                }

                // 설정 오류(스케일·피치)는 출처와 무관하게 막는다 — 틀린 채로 계산하면
                // "그럴듯하지만 전부 틀린 숫자"가 나와 오히려 판단을 망친다.
                string? setupError = await Task.Run(() => _proc.ValidateSetup(frame), cts.Token);
                if (setupError != null)
                {
                    _mainVM.AddLog($"[VISION] DropWatcher: {action} 중단 — {setupError}", LogLevel.Warning);
                    return;
                }

                // 출처 불일치는 다르게 다룬다. 라이브인데 크기가 안 맞으면 설정이 틀린 것이라 막지만,
                // [이미지 열기]로 일부러 연 파일(0호기 샘플 등)은 분석하려고 연 것이라 막지 않는다.
                // 대신 그 이미지의 µm/px 는 이 카메라 값과 다르므로 반드시 짚어준다.
                string? sourceWarn = await Task.Run(() => _proc.ValidateSource(frame), cts.Token);
                if (sourceWarn != null)
                {
                    bool openedFile = !string.IsNullOrEmpty(_measureSourcePath) && File.Exists(_measureSourcePath);
                    if (!openedFile)
                    {
                        _mainVM.AddLog($"[VISION] DropWatcher: {action} 중단 — {sourceWarn}", LogLevel.Warning);
                        return;
                    }
                    _mainVM.AddLog(
                        $"[VISION] DropWatcher: {sourceWarn} — 연 파일이라 측정은 진행합니다. " +
                        "CALIBRATION 의 Scale 을 이 이미지에 맞춰 교정한 뒤 값을 해석하세요.", LogLevel.Warning);
                }

                // 저장된 픽셀 격자가 다른 해상도의 값이면 창이 액적에서 밀린다 — 막지는 않고 알린다.
                string? gridWarn = _proc.ValidatePixelGrid(frame);
                if (gridWarn != null)
                    _mainVM.AddLog($"[VISION] DropWatcher: {gridWarn}", LogLevel.Warning);

                // 이미지에서 실제로 보이는 노즐 격자 — 측정창을 픽셀로 고정할 값이다.
                // 창이 액적과 어긋났을 때 "얼마로 넣어야 하는지"를 화면에서 바로 알 수 있어야
                // 스케일·피치 교정 없이도 라인을 맞출 수 있다.
                var grid = await Task.Run(() => _proc.EstimateNozzleGrid(frame), cts.Token);
                if (grid is { } g)
                {
                    // 설정에 픽셀 격자가 없으면 이 실측값을 <b>검출에도 함께</b> 쓴다.
                    // 가이드만 실측값을 쓰고 검출은 µm 환산값을 쓰면 둘이 어긋나 — 화면의 창은
                    // 액적 위에 얹혀 있는데 측정은 엉뚱한 자리를 뒤져 개수가 모자란다
                    // (실장 2026-08-06: 가이드 113px / 검출 371px → 15개 중 5개만 잡힘).
                    _lastGrid = g;
                    if (_procCfg.NozzlePitchPx   <= 0) _procCfg.NozzlePitchPx   = g.PitchPx;
                    if (_procCfg.NozzleOriginXPx <= 0) _procCfg.NozzleOriginXPx = g.OriginXPx;
                    OnPropertyChanged(nameof(NozzlePitchPx));
                    OnPropertyChanged(nameof(NozzleOriginXPx));
                    RaiseGuideChanged();
                    _mainVM.AddLog(
                        $"[VISION] DropWatcher: 실측 격자 — 간격 {g.PitchPx:F1}px · 1번 X {g.OriginXPx:F0}px · " +
                        $"액적 {g.Count}개 (DropWatcherConfig.json 의 NozzlePitchPx / NozzleOriginXPx 에 넣으면 창이 고정됩니다)",
                        LogLevel.Info);
                }

                var drops = await Task.Run(() => _proc.DetectDroplets(frame), cts.Token);
                if (double.IsNaN(AppliedDelayUs) && _strobeReady) RefreshAppliedDelay();
                double delayUs = AppliedDelayUs;
                if (double.IsNaN(delayUs))
                {
                    // 스트로브에 실제로 걸린 지연을 모른다 — 입력칸 값으로 계산하되 속도는 참고값이다.
                    delayUs = DelayTimeUs;
                    _mainVM.AddLog($"[VISION] DropWatcher: {action} — 스트로브 지연을 확인하지 못해 Delay Time " +
                                   $"{DelayTimeUs:F1}us 로 속도를 계산합니다. [Set Delay Time] 을 먼저 누르면 정확합니다.",
                                   LogLevel.Warning);
                }

                // 오버레이는 화면(ImageScaleRuler)이 벡터로 그린다 — 예전처럼 OpenCV 로 이미지에
                // 구워 넣으면 그 PNG 위에 화면 가이드가 또 그려져 선이 두 겹으로 보인다(실장 2026-08-06).
                // 원본 프레임을 그대로 두면 라이브·측정 후 화면이 같은 그림이 되고, 확대해도 선이 안 뭉갠다.
                if (!string.IsNullOrEmpty(frame.FilePath)) CurrentImagePath = frame.FilePath;

                ReportDroplets(action, drops, delayUs, src);
            }
            catch (OperationCanceledException)
            {
                // Abort — 사유는 Abort 쪽에서 이미 로그로 남긴다.
                _mainVM.AddLog($"[VISION] DropWatcher: {action} 중단됨", LogLevel.Warning);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: {action} 실패: {ex.Message}", LogLevel.Error);
            }
            finally
            {
                IsBusy = false;
                RaiseMeasureCanExecute();
                // 측정 결과(초록 마커)를 보여줘야 하므로 라이브는 되돌리지 않는다 —
                // 되돌리면 다음 프레임이 결과 화면을 덮어써 무엇을 쟀는지 볼 수 없다.
            }
        }

        // ── 스트로브 촬영용 카메라 설정 ───────────────────────────────────────
        // 드랍와쳐는 "암실 + 짧은 스트로브 발광" 조건이라, 일반 촬영과 노출 전략이 정반대다.
        //   · 노출은 <b>트리거부터 발광이 끝날 때까지</b>를 덮어야 한다 — 짧으면 발광 순간을
        //     놓쳐 새까만 프레임만 들어온다.
        //     (노출이 길어도 어두운 배경이라 흐르지 않는다. 방울을 얼리는 건 셔터가 아니라 발광폭이다)
        //   · 상시 조명은 끈다 — 켜져 있으면 배경이 밝아져 실루엣 대비가 죽는다.
        //
        // ★2026-11-24 수정: 전에는 노출을 <c>CamWidthUs × 3</c> 으로 잡았는데 두 군데가 틀렸다.
        //   ① CamWidthUs 는 <b>이 장비에서 쓰이지 않는 값</b>이다 — 조명과 카메라가 PFI12 한 가닥을
        //      공유해(CamSharesLed) 전용 카메라 카운터가 없다. 즉 아무 근거 없는 수에 3을 곱하고 있었다.
        //   ② 더 중요한 것은 <b>발광 지연을 빼먹은 것</b>이다. 카메라 노출은 트리거 엣지에서 시작하는데
        //      iCore 는 0x314 의 지연(실장 890~900µs) 뒤에 발광한다. 기존 식은 0.05ms(=50µs)를 내므로
        //      셔터가 닫히고 한참 뒤에 불이 켜진다 — 트리거가 완벽해도 프레임은 전부 검게 나온다.
        //      "조명은 깜빡이는데 그림이 안 나온다" 로 보여 카메라를 뒤지게 되는 자리다.
        private void ApplyCameraForStrobe()
        {
            try
            {
                double delayUs    = StrobeDelayToCoverUs();
                double exposureMs = Math.Max(MinExposureMs,
                                             (delayUs + StrobeFlashUs + ExposureJitterUs) / 1000.0);
                _vision.SetExposure(CamId, exposureMs);
                _vision.SetLight(CamId, false);
                _mainVM.AddLog(
                    $"[VISION] DropWatcher: 카메라 설정 — 노출 {exposureMs:F2}ms " +
                    $"(발광지연 {delayUs:F0}µs + 발광 {StrobeFlashUs:F0}µs + 여유 {ExposureJitterUs:F0}µs), 상시조명 OFF",
                    LogLevel.Info);
            }
            catch (Exception ex)
            {
                // 설정 실패해도 촬영 자체는 가능하다 — 다만 이미지 품질을 신뢰할 수 없다.
                _mainVM.AddLog($"[VISION] DropWatcher: 카메라 설정 실패: {ex.Message} — 노출/조명이 " +
                               "스트로브 조건에 맞지 않을 수 있습니다.", LogLevel.Warning);
            }
        }

        /// <summary>
        /// 노출이 덮어야 할 <b>트리거 → 발광까지의 지연</b>[µs].
        ///
        /// <para>지연은 두 층이 더해진다: DAQ 쪽 조(coarse) 지연(<c>LedDelayUs</c>, 보통 0)과
        /// iCore 쪽 미세 지연(0x314). 뒤엣것이 2점 측정에서 훑는 값이라 회차마다 바뀌므로,
        /// 설정에 들어 있는 세 값(운전값·측정점1·측정점2) 중 <b>가장 큰 것</b>을 기준으로 잡아
        /// 스윕 도중에 노출을 다시 걸지 않아도 되게 한다.</para>
        /// </summary>
        private double StrobeDelayToCoverUs()
        {
            double icore = Math.Max(_procCfg.DelayTimeUs,
                                    Math.Max(_procCfg.Delay1Us, _procCfg.Delay2Us));
            return Math.Max(0, _trigCfg.LedDelayUs) + Math.Max(0, icore);
        }

        /// <summary>
        /// iCore 가 Pulse 모드에서 한 번에 발광하는 길이[µs] — 실측값
        /// (2026-08-05 Tools/IPulseProbe: Duration = 10.0µs).
        /// 이 값은 iPulse Configurator 전용이라 설정 파일로 읽을 수 없어 상수로 둔다.
        /// 방울을 얼리는 것은 셔터가 아니라 이 발광폭이다.
        /// </summary>
        private const double StrobeFlashUs = 10.0;

        /// <summary>트리거 지터·전파 지연을 덮는 여유[µs]. 암실이라 넉넉히 줘도 그림이 흐려지지 않는다.</summary>
        private const double ExposureJitterUs = 200.0;

        /// <summary>노출 하한[ms]. 너무 짧으면 카메라가 설정을 무시하거나 프레임을 못 만든다.</summary>
        private const double MinExposureMs = 0.05;

        // ── 측정용 프레임 취득 ────────────────────────────────────────────────
        // 트리거 체인이 돌고 있으면 하드웨어 트리거 동기 프레임을 받는다 — 스트로브가 얼린
        // 그 순간의 액적이다. 체인이 없으면 자유 촬영으로 떨어지는데, 이때 찍히는 것은
        // 임의 위상의 화면이므로 속도값을 신뢰하면 안 된다(로그로 구분해 남긴다).
        private async Task<VisionImage> GrabAsync(CancellationToken ct)
        {
            var image = _trigger.IsRunning
                ? await _vision.WaitForHardwareTriggerAsync(CamId, ct)
                : await _vision.CaptureAsync(CamId, saveToDisk: false);

            // 프레임이 실제로 도착한 것만 센다 — 무효 프레임까지 세면 "오고는 있다" 로 보여
            // 카메라가 트리거를 못 받는 상태를 정상으로 오판하게 된다.
            if (image.IsValid) _frameRate.Mark(System.Diagnostics.Stopwatch.GetTimestamp());
            return image;
        }

        /// <summary>측정 결과에 트리거 동기 여부를 표시 — 비동기 촬영 결과는 참고값이다.</summary>
        public bool IsTriggerSynced => _trigger.IsRunning;

        /// <summary>
        /// 선택된 노즐 요약 — Nozzle Select 버튼 라벨과 툴팁이 바인딩한다.
        /// 장비 전역 값이라 네 화면이 같은 인스턴스를 본다.
        /// </summary>
        public Nozzle.NozzleSelectionWatcher NozzleSel => Nozzle.NozzleSelectionWatcher.Instance;

        // ══ 트리거 상태 표시 ══════════════════════════════════════════════════
        //
        // 램프 하나로 "트리거 OK/NG" 만 띄우면 NG 일 때 어디가 끊겼는지를 여전히 모른다.
        // 체인이 네 구간이라 뜯을 곳도 네 군데다:
        //
        //   PCC2-E ──PFI5──▶ [분주기 ctr1] ──▶ [LED ctr0] ──PFI12──┬─▶ iCore 조명 ─▶ 발광
        //                                                          └─▶ 카메라 OPTO ─▶ 프레임
        //
        // 그래서 구간을 갈라 보여준다. 지금 소프트웨어만으로 잴 수 있는 것은 뒤쪽 세 점이고
        // (체인 기동 / 조명 리드백 / 프레임 도착), 앞쪽 두 점(PFI5 입력·PFI12 출력)은 여유
        // 카운터(ctr2·ctr3)로 에지를 세야 해서 NI-DAQmx 설치 후에 붙인다.

        /// <summary>프레임 도착 계수기 — 분주비대로 오는지까지 본다("오는가"만으로는 부족하다).</summary>
        private readonly RateMeter _frameRate = new();

        /// <summary>조명 리드백 캐시. 폴링 때마다 Modbus 를 때리지 않으려고 들고 있는다.</summary>
        private ushort? _lightMode;
        private int _lightPollSkips;

        /// <summary>체인 기동이 실패한 채로 멈춰 있는가. "안 눌렀다" 와 "눌렀는데 실패했다" 를 가른다.</summary>
        private bool _chainStartFailed;

        private TriggerLamp _chainLamp, _lightLamp, _frameLamp;

        public TriggerLamp ChainLamp { get => _chainLamp; private set { _chainLamp = value; OnPropertyChanged(); } }
        public TriggerLamp LightLamp { get => _lightLamp; private set { _lightLamp = value; OnPropertyChanged(); } }
        public TriggerLamp FrameLamp { get => _frameLamp; private set { _frameLamp = value; OnPropertyChanged(); } }

        private string _chainText = Common.Loc.T("Dw_Chain_Stopped"), _lightText = "-", _frameText = "-";
        private string _triggerDiagnosis = "", _triggerWarning = "";

        /// <summary>체인 줄 — 기동 여부와 분주 결과. "기동했다"는 DAQmx 가 설정을 받아들였다는 뜻이다.</summary>
        public string ChainText { get => _chainText; private set { _chainText = value; OnPropertyChanged(); } }

        /// <summary>조명 줄 — 명령이 아니라 <b>리드백</b>이다. 전원이 빠져 있으면 여기서 드러난다.</summary>
        public string LightText { get => _lightText; private set { _lightText = value; OnPropertyChanged(); } }

        /// <summary>프레임 줄 — 실측 fps 와 기대 fps 를 같이 띄운다(램프만으로는 "느린 정상"을 못 가린다).</summary>
        public string FrameText { get => _frameText; private set { _frameText = value; OnPropertyChanged(); } }

        /// <summary>램프 조합이 가리키는 "볼 곳" 한 줄. 없으면 빈 문자열.</summary>
        public string TriggerDiagnosis
        {
            get => _triggerDiagnosis;
            private set { _triggerDiagnosis = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTriggerDiagnosis)); }
        }
        public bool HasTriggerDiagnosis => !string.IsNullOrEmpty(_triggerDiagnosis);

        /// <summary>
        /// 기동 시 경고(마진·공유 펄스 폭). 지금까지 로그로만 갔는데 로그는 흘러가서 못 본다 —
        /// 체인이 도는 동안 화면에 떠 있어야 한다.
        /// </summary>
        public string TriggerWarning
        {
            get => _triggerWarning;
            private set { _triggerWarning = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTriggerWarning)); }
        }
        public bool HasTriggerWarning => !string.IsNullOrEmpty(_triggerWarning);

        /// <summary>
        /// 프레임을 계속 받고 있는 상태인가. 라이브도 측정도 꺼져 있으면 프레임이 안 오는 것이
        /// <b>정상</b>이다 — 여기서 빨간불을 켜면 "라이브를 껐다"는 이유로 고장 신고가 올라온다.
        /// </summary>
        private bool IsReceivingFrames => IsLiveView || IsBusy;

        /// <summary>폴링 주기(500ms) 대비 조명 리드백 간격 — RS-485 는 느리고 2대가 한 포트를 나눠 쓴다.</summary>
        private const int LightPollEveryNTicks = 4;   // 약 2초

        /// <summary>
        /// 라이브 뷰가 낼 수 있는 최대 프레임율[Hz] — <see cref="_liveTimer"/> 주기(200ms)가 정한다.
        /// 트리거가 이보다 빨라도 화면은 이 이상 못 받으므로, 판정 기준을 여기로 낮춘다.
        /// </summary>
        private const double LiveFrameCeilingHz = 5.0;

        /// <summary>
        /// 트리거 상태 갱신. <see cref="_pollTimer"/> 가 500ms 마다 부른다.
        ///
        /// <para>조명 리드백만 주기를 늦춘다 — Modbus 는 한 포트에 컨트롤러 2대가 물려 있고
        /// 2점 측정도 같은 버스를 쓴다. 500ms 마다 때리면 측정 중 지연 적용과 경합한다.
        /// 측정 중(<see cref="IsBusy"/>)에는 아예 건너뛴다.</para>
        /// </summary>
        private void RefreshTriggerStatus()
        {
            bool running = _trigger.IsRunning;
            double expected = _trigger.EffectiveFrameRateHz;

            // 상세 로그가 켜져 있으면 <b>도는 동안</b>의 펄스 실적을 500ms 마다 남긴다.
            // 지금은 멈출 때 한 번만 읽어서, 9/29 에 "0발" 이라는 결과만 있고 그것이
            // 처음부터 0 이었는지 중간에 끊긴 것인지 가릴 수가 없었다.
            if (running)
                LoggerService.WriteVerbose(() =>
                {
                    try { return $"[VISION] DW 트리거 실적 — {_trigger.ActivityText() ?? "읽기 없음"}"; }
                    catch (Exception ex) { return $"[VISION] DW 트리거 실적 — 읽기 실패({ex.GetType().Name})"; }
                });

            // ── 체인 ──
            ChainLamp = running ? TriggerLamp.Ok
                      : _chainStartFailed ? TriggerLamp.Fail
                      : TriggerLamp.Idle;
            ChainText = running ? Common.Loc.T("Dw_Chain_Running", _trigCfg.DivideRatio, expected.ToString("F1"))
                      : _chainStartFailed ? Common.Loc.T("Dw_Chain_StartFailed")
                      : Common.Loc.T("Dw_Chain_Stopped");

            // ── 조명 ──
            if (!running)
            {
                _lightMode = null;
                LightLamp  = TriggerLamp.Idle;
                LightText  = "-";
            }
            else if (!IsBusy && ++_lightPollSkips >= LightPollEveryNTicks)
            {
                _lightPollSkips = 0;
                try { _lightMode = _strobe.ReadOperationMode(); }
                catch { _lightMode = null; }   // 통신 예외 = 상태를 모른다 → Fail 로 떨어진다
            }

            if (running)
            {
                LightLamp = TriggerHealth.Light(_lightMode, _strobe.ExpectedRunMode);
                LightText = _lightMode switch
                {
                    null => Common.Loc.T("Dw_Light_ReadFail"),
                    0    => "OFF",
                    1    => "Continuous",
                    2    => "Pulse",
                    _    => Common.Loc.T("Dw_Light_Mode", _lightMode),
                };
            }

            // ── 프레임 ──
            // ★기대치를 그대로 쓰면 안 된다. 라이브 뷰는 200ms 타이머라 5fps 가 상한이고,
            //   분주 후 기대가 10fps 면 실측은 늘 절반이라 <b>항상 노란불</b>이 된다.
            //   상시 경고는 아무도 안 보게 되므로, 라이브 중에는 타이머 상한과 비교한다.
            //   (측정 중에는 트리거 대기로 받으므로 상한이 없다)
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double measured = _frameRate.RateHz(now);
            bool capped = !IsBusy && expected > LiveFrameCeilingHz;
            double target = capped ? LiveFrameCeilingHz : expected;

            FrameLamp = TriggerHealth.Frame(running, IsReceivingFrames, measured, target,
                                            _frameRate.SecondsSinceLast(now));
            FrameText = !running || !IsReceivingFrames
                ? (running ? Common.Loc.T("Dw_Frame_LiveOnly") : "-")
                : Common.Loc.T(capped ? "Dw_Frame_Capped" : "Dw_Frame_Expected",
                               measured.ToString("F1"), target.ToString("F1"));

            // 진단문은 디바이스 계층이 "어느 조합인가"만 돌려주고(TriggerAdvice), 문장은 화면 말로 여기서 고른다.
            TriggerDiagnosis = TriggerHealth.Diagnose(ChainLamp, LightLamp, FrameLamp) is TriggerAdvice a
                             ? Common.Loc.T("Dw_Diag_" + a)
                             : "";
        }

        // 새 측정용 취소 토큰. 이전 것은 정리하고 교체한다(Abort 가 이 토큰을 취소한다).
        private CancellationTokenSource NewMeasureCts()
        {
            _measureCts?.Dispose();
            _measureCts = new CancellationTokenSource();
            return _measureCts;
        }

        // 다중노즐 단일 프레임 결과 보고 + 그래프(노즐별 속도/낙하위치/부피) 갱신.
        private void ReportDroplets(string action, IReadOnlyList<DropletInfo> drops, double delayUs, string src)
        {
            if (drops == null || drops.Count == 0)
            {
                LastResultText = Common.Loc.T("Dw_Res_NoDrops");
                ClearResultCard();
                MeasureMarks = null;                     // 초록 마커 지움 — 분홍 가이드는 남는다
                _mainVM.AddLog($"[VISION] DropWatcher: {action}({src}) — 액적 미검출", LogLevel.Warning);
                return;
            }

            double[] vel = _proc.ComputeDropletVelocities(drops, delayUs);

            // 화면 오버레이용 마커 — 이미지에 굽지 않고 벡터로 얹는다(라이브에서도 부담 없다).
            MeasureMarks = drops.Select((d, i) => new Vision.NozzleMeasureMark
            {
                XPixel   = d.CentroidXPixel,
                YPixel   = d.CentroidYPixel,
                Velocity = i < vel.Length ? vel[i] : double.NaN,
                Clipped  = d.ClippedByWindow,
            }).ToList();
            var okVel = vel.Where(v => !double.IsNaN(v)).ToArray();
            double avgDia = drops.Average(d => d.DiameterMicron);
            double avgVol = drops.Average(d => d.VolumePicoLiter);

            // 측정창에 걸린 액적은 면적이 잘려 직경·부피가 작게 나온다 — 요약에 붙이지 않으면
            // 화면만 보고는 알 수 없다(실측 26.9µm/10.4pL ↔ 창을 내리면 35.1µm/22.6pL, 2026-08-10).
            string? clip = Platform.Infrastructure.Devices.DropWatcher.DropWatcherProcessor.ClippedWarning(drops);

            LastResultText = okVel.Length > 0
                ? Common.Loc.T("Dw_Res_Summary", drops.Count, avgDia.ToString("F1"), avgVol.ToString("F1"),
                               okVel.Average().ToString("F2"), (okVel.Max() - okVel.Min()).ToString("F2"))
                : Common.Loc.T("Dw_Res_SummaryNoVel", drops.Count, avgDia.ToString("F1"), avgVol.ToString("F1"));
            if (clip != null) LastResultText += $" ※{clip}";

            ResultNozzles  = drops.Count.ToString();
            ResultDiameter = $"{avgDia:F1}";
            ResultVolume   = $"{avgVol:F1}";
            ResultVelocity = okVel.Length > 0 ? $"{okVel.Average():F2}" : "-";
            ResultSpread   = okVel.Length > 0 ? $"{okVel.Max() - okVel.Min():F2}" : "-";
            HasResult      = true;
            _mainVM.AddLog($"[VISION] DropWatcher: {action}({src}) — {LastResultText}",
                           clip == null ? LogLevel.Info : LogLevel.Warning);

            BuildDropletCharts(drops, vel);
        }

        /// <summary>결과 카드를 비운다 — 실패/중단 후 직전 성공값이 남아 오해를 주지 않게.</summary>
        private void ClearResultCard()
        {
            HasResult      = false;
            ResultNozzles  = "-";
            ResultDiameter = "-";
            ResultVolume   = "-";
            ResultVelocity = "-";
            ResultSpread   = "-";
        }

        // 다중노즐 프레임 그래프 — 오버레이와 동일한 데이터/컬럼 순서(노즐 번호 축).
        private void BuildDropletCharts(IReadOnlyList<DropletInfo> drops, double[] vel)
        {
            int n = drops.Count;
            double um = _procCfg.MicronsPerPixel;
            string[] labels = Enumerable.Range(0, n).Select(i => i.ToString()).ToArray();

            var posUm = new double[n];
            var volPl = new double[n];
            for (int i = 0; i < n; i++)
            {
                posUm[i] = (drops[i].CentroidYPixel - _procCfg.NozzleYPixel) * um;   // 낙하거리
                volPl[i] = drops[i].VolumePicoLiter;
            }

            ApplyCharts(labels, vel, posUm, volPl, "Drop Position (um)",
                        Common.Loc.T("Dw_Chart_Position"));
        }

        // 노즐별 3개 차트(속도/위치/부피)를 한 번에 갱신. 단일프레임·2점 측정이 공유한다.
        private void ApplyCharts(string[] labels, double[] vel, double[] posUm, double[] volPl,
                                 string posAxisTitle, string posChartTitle)
        {
            PositionChartTitle = posChartTitle;
            PositionYAxisTitle = posAxisTitle;

            ChartLabels    = labels;
            VelocityValues = vel;
            PositionValues = posUm;
            VolumeValues   = volPl;

            OnPropertyChanged(nameof(ChartLabels));
            OnPropertyChanged(nameof(VelocityValues));
            OnPropertyChanged(nameof(PositionValues));
            OnPropertyChanged(nameof(VolumeValues));
        }

        // ── Time Interval Measure — 2점 지연 측정 ──────────────────────────────
        // Delay 1 / Delay 2 두 지연에서 각각 촬영해, 같은 노즐 액적의 ΔY 로 속도를 낸다.
        // (LabVIEW 5_WIZ_Set Nozzle and WF with DW.vi 의 Time1 → Time2 → Measure 시퀀스)
        //
        // Measure Velocity(단일 프레임)와의 차이:
        //   단일 프레임 — 낙하거리 = 중심Y − 노즐면Y  → 노즐면 Y 교정값이 틀리면 속도가 통째로 틀어짐.
        //   2점 측정   — 낙하거리 = 두 시점의 ΔY      → 절대 기준이 없어도 옳다. 대신 스트로브 필요.
        private async Task ExecuteTwoPointMeasureAsync()
        {
            const string action = "Time Interval Measure";

            if (Math.Abs(Delay2Us - Delay1Us) < 1e-6)
            {
                LastResultText = Common.Loc.T("Dw_Res_DelaySame");
                ClearResultCard();
                _mainVM.AddLog($"[VISION] DropWatcher: {action} — Delay 1/2 를 서로 다르게 설정하세요.", LogLevel.Warning);
                return;
            }

            if (!EnsureStrobe())
            {
                LastResultText = Common.Loc.T("Dw_Res_NoStrobe");
                ClearResultCard();
                _mainVM.AddLog($"[VISION] DropWatcher: {action} — 스트로브 컨트롤러에 연결할 수 없어 측정을 건너뜁니다. " +
                               "단일 프레임 측정은 Measure Velocity 를 쓰세요.", LogLevel.Warning);
                return;
            }

            bool wasLive = IsLiveView;
            if (wasLive) ToggleLiveView();   // 라이브 캡쳐가 지연 적용 사이에 끼어들지 않도록 정지

            IsBusy = true;
            RaiseMeasureCanExecute();
            var cts = NewMeasureCts();
            try
            {
                // 노즐 번호 매핑에 필요한 정보를 매 측정마다 최신값으로 넘긴다
                // (Nozzle Select 나 피치 교정이 측정 사이에 바뀔 수 있다).
                _twoPoint.ExpectedNozzles = Nozzle.NozzleControlGlobal.Instance.UsingNozzle.UsingNozzles;
                _twoPoint.NozzlePitchUm   = NozzlePitchUm;

                var r = await _twoPoint.MeasureVelocityAsync(Delay1Us, Delay2Us, cts.Token);
                if (!r.Success)
                {
                    LastResultText = r.Message;
                    ClearResultCard();
                    _mainVM.AddLog($"[VISION] DropWatcher: {action} 실패 — {r.Message}", LogLevel.Warning);
                    return;
                }

                // Time2 프레임을 <b>그대로</b> 화면에 올린다(측정 대상과 보이는 것을 일치시킨다).
                //
                // 예전에는 SaveAnnotatedFrame 으로 창·분할선을 이미지에 구워 넣었는데, 그 위에
                // 화면 오버레이(ImageScaleRuler)가 같은 선을 또 그려 두 겹으로 보였다.
                // 단일프레임 측정은 2026-08-06 에 같은 이유로 벡터 오버레이만 쓰도록 바꿨는데
                // 2점 측정 경로만 남아 있었다. 파일도 안 남기니 temp 도 안 쌓인다.
                if (r.Frame2 != null)
                {
                    var frame = _liveBuffer.Write(r.Frame2);   // 8.1MB 프레임을 새로 할당하지 않는다
                    if (frame != null)
                    {
                        CurrentFrame       = frame;
                        _measureSourcePath = null;   // 측정 결과 화면 → 단일프레임 재측정 대상 아님
                    }
                }

                ReportTwoPoint(action, r);
            }
            catch (OperationCanceledException)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: {action} 중단됨", LogLevel.Warning);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: {action} 실패: {ex.Message}", LogLevel.Error);
            }
            finally
            {
                // 2점 측정은 스트로브를 Delay 1 → Delay 2 로 바꿔 두고 끝난다. 되읽어 맞추지 않으면
                // 이어서 누른 Measure Velocity 가 옛 Applied Delay 로 속도를 나눈다.
                // 리드백을 못 하는 컨트롤러면 지금 값을 모른다고 표시한다("—").
                if (_strobeReady && !RefreshAppliedDelay()) AppliedDelayUs = double.NaN;
                IsBusy = false;
                RaiseMeasureCanExecute();
            }
        }

        private void ReportTwoPoint(string action, DropVelocityResult r)
        {
            // 트리거 비동기 상태의 측정은 위상이 보장되지 않는다 — 결과에 명시해 오독을 막는다.
            string sync = IsTriggerSynced ? "" : " ※" + Common.Loc.T("Dw_Res_NotSynced");
            // 품질 저하·불토출 등은 결과를 신뢰하기 어렵게 만드는 요소라 요약에 함께 띄운다.
            string warn = r.Warnings.Count > 0 ? $" ※{string.Join(" / ", r.Warnings)}" : "";

            LastResultText =
                Common.Loc.T("Dw_Res_TwoPoint", r.Nozzles.Count, r.VelocityMps.ToString("F2"),
                             r.VelocitySpreadMps.ToString("F2"), r.DiameterUm.ToString("F1"),
                             r.VolumePl.ToString("F1"), Math.Abs(r.Time2Us - r.Time1Us).ToString("F1"))
                + sync + warn;

            // 목표 4~6 m/s 를 벗어나면 파형/압력 조정이 필요하다는 신호라 경고로 올린다.
            bool clean = r.InTargetRange() && r.Warnings.Count == 0;
            _mainVM.AddLog($"[VISION] DropWatcher: {action}(2점 {r.Time1Us:F1}→{r.Time2Us:F1}us) — {LastResultText}" +
                           (r.InTargetRange() ? "" : " [목표 4~6 m/s 벗어남]"),
                           clean ? LogLevel.Info : LogLevel.Warning);

            // 불토출은 개별 노즐 문제라 따로 남긴다 — 요약 한 줄에 묻히면 놓친다.
            if (r.Grid != null && r.Grid.MissingNozzles.Count > 0)
                _mainVM.AddLog($"[VISION] DropWatcher: 불토출 노즐 — {string.Join(",", r.Grid.MissingNozzles)}" +
                               (r.Grid.AbsoluteMappingConfident ? "" : " (번호 참고값 — 양 끝 불토출 시 밀릴 수 있음)"),
                               LogLevel.Warning);

            // 화면 마커를 이번 결과로 교체한다. 예전에는 2점 측정이 이걸 안 건드려서
            // 직전 단일프레임 측정의 초록 숫자(0.90, 0.87 …)가 새 프레임 위에 그대로 남아 있었다
            // — 5m/s 를 쟀는데 화면에는 0.9 가 적혀 있는 상태.
            MeasureMarks = r.Nozzles.Select(v => new Vision.NozzleMeasureMark
            {
                XPixel   = v.CentroidXPixel,
                YPixel   = v.CentroidY2Pixel,
                Velocity = v.VelocityMps,
                Clipped  = v.ClippedByWindow,
            }).ToList();

            int n = r.Nozzles.Count;
            var labels = Enumerable.Range(0, n).Select(i => i.ToString()).ToArray();
            ApplyCharts(labels,
                        r.Nozzles.Select(v => v.VelocityMps).ToArray(),
                        r.Nozzles.Select(v => v.FallDistanceUm).ToArray(),
                        r.Nozzles.Select(v => v.VolumePl).ToArray(),
                        "Fall in Δt (um)",
                        Common.Loc.T("Dw_Chart_FallDt"));
        }

        // ── Live View: 연속 캡쳐로 최신 프레임을 계속 갱신 ─────────────────────
        private void ToggleLiveView()
        {
            if (IsLiveView)
            {
                _liveTimer.Stop();
                IsLiveView = false;
                _mainVM.AddLog("[VISION] DropWatcher: Live View 정지", LogLevel.Info);
            }
            else
            {
                // 이전 측정의 초록 결과는 다른 프레임의 값이다 — 라이브 화면에 남겨 두면
                // 지금 보고 있는 액적의 속도처럼 읽힌다. 분홍 ROI 는 그대로 둔다(그게 기준선이다).
                MeasureMarks = null;
                IsLiveView = true;
                _liveTimer.Start();
                _mainVM.AddLog("[VISION] DropWatcher: Live View 시작", LogLevel.Info);
            }
        }

        private async Task LiveGrabAsync()
        {
            if (_liveGrabbing || IsBusy) return;   // 측정 중이거나 이전 캡쳐 진행 중이면 건너뜀
            _liveGrabbing = true;
            try
            {
                if (!_liveFirstTickLogged)
                {
                    _liveFirstTickLogged = true;   // 크래시 지점 특정용(2026-07-23) — 원인 확정 후 정리
                    LoggerService.WriteToFile("INFO", "[DW] Live 첫 캡쳐 호출");
                }
                // saveToDisk:false — 라이브는 초당 5장이라 파일로 남기면 디스크가 순식간에 찬다.
                // 픽셀 버퍼를 그대로 화면에 그린다(파일이 없으므로 CurrentImagePath 는 건드리지 않음).
                var image = await _vision.CaptureAsync(CamId, saveToDisk: false);
                if (image.IsValid)
                {
                    _frameRate.Mark(System.Diagnostics.Stopwatch.GetTimestamp());

                    if (!_liveFirstFrameLogged)
                    {
                        _liveFirstFrameLogged = true;
                        LoggerService.WriteToFile("INFO",
                            $"[DW] Live 첫 프레임 수신 ({image.Width}x{image.Height}, {image.PixelData?.Length ?? 0} bytes)");
                    }
                    _liveInvalidCount = 0;

                    // 같은 버퍼에 덮어쓴다 — 프레임마다 BitmapSource 를 새로 만들면 DW 해상도
                    // (2856×2848 = 8.1MB)가 초당 5장씩 대형 객체 힙에 쌓인다. 32비트 프로세스라
                    // 주소공간이 2분 만에 말라 "Insufficient memory" 로 라이브가 죽었다(실장 2026-08-08).
                    // 글라스뷰는 처음부터 이 버퍼를 썼는데 드랍와처만 빠져 있었다.
                    var frame = _liveBuffer.Write(image);
                    if (frame != null)
                    {
                        CurrentFrame       = frame;
                        _measureSourcePath = null;   // 라이브 화면 → 측정은 그 시점에 새로 1장 캡쳐
                    }
                }
                else if (++_liveInvalidCount >= LiveInvalidStopCount)
                {
                    // 실카메라 촬영 실패가 계속되는데 화면은 이전 이미지에 머물러 "라이브가 안 바뀐다"로
                    // 보였던 실장 이슈(2026-07-23) — 조용히 넘기지 말고 알리고 정지한다.
                    _mainVM.AddLog("[VISION] DropWatcher: Live 프레임 획득이 계속 실패합니다 — " +
                                   "VisionConfig 해상도/픽셀포맷 확인 필요 (C:\\Logs 의 [IMAQdx Vision] 참조)",
                                   LogLevel.Error);
                    _liveTimer.Stop();
                    IsLiveView = false;
                    _liveInvalidCount = 0;
                }
                CamStatus = _vision.GetStatus(CamId);
            }
            catch (OutOfMemoryException)
            {
                // 32비트 프로세스라 주소공간이 마르면 이후 모든 작업(측정·자동맞춤)이 알 수 없는
                // 네이티브 예외로 실패한다 — "External component has thrown an exception" 이 그것이다.
                // 원인을 알려주고, 대형 객체 힙을 한 번 정리해 화면이라도 살려 둔다.
                _liveTimer.Stop();
                IsLiveView = false;
                _mainVM.AddLog("[VISION] DropWatcher: 메모리 부족으로 라이브를 정지했습니다 — " +
                               "정리 후 다시 시작하세요.", LogLevel.Error);
                ReclaimMemory();
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: Live 캡쳐 실패: {ex.Message}", LogLevel.Error);
                _liveTimer.Stop();
                IsLiveView = false;
            }
            finally { _liveGrabbing = false; }
        }

        /// <summary>
        /// 대형 객체 힙을 압축해 8MB 짜리 프레임이 들어갈 <b>연속</b> 공간을 되찾는다.
        ///
        /// <para>
        /// 평소에 부를 것은 아니다(멈춤이 길다). 32비트에서 주소공간이 마르면 전체 여유가 있어도
        /// 8MB 연속 블록이 없어 실패하는데, LOH 는 기본적으로 압축하지 않아 스스로 낫지 않는다.
        /// 메모리 부족을 실제로 만난 자리에서만 한 번 부른다.
        /// </para>
        /// </summary>
        private static void ReclaimMemory()
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                    System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            catch { /* 회복 시도라 실패해도 원래 오류를 덮지 않는다 */ }
        }

        // ── 이미지 파일 열기 ──────────────────────────────────────────────────
        // 저장된 캡쳐/샘플 이미지를 불러와 화면에 표시한다(측정은 하지 않음).
        private void ExecuteOpenImage()
        {
            string defaultDir = Path.Combine(@"C:\Logs\Vision", CamId);
            if (!Directory.Exists(defaultDir)) defaultDir = @"C:\Logs\Vision";
            if (!Directory.Exists(defaultDir)) defaultDir = Path.GetDirectoryName(SampleImagePath) ?? "";
            if (!Directory.Exists(defaultDir))
                defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title            = Common.Loc.T("Cm_Dlg_OpenImage"),
                Filter           = Common.Loc.T("Cm_Dlg_ImageFilter"),
                InitialDirectory = defaultDir,
                Multiselect      = false,
            };
            if (dlg.ShowDialog() != true) return;

            _measureSourcePath = dlg.FileName;   // 연 이미지가 곧 측정 대상
            CurrentImagePath   = dlg.FileName;
            _mainVM.AddLog($"[VISION] DropWatcher: 이미지 로드: {Path.GetFileName(dlg.FileName)}", LogLevel.Info);
        }

        private void RaiseMeasureCanExecute()
        {
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                ((RelayCommand)MeasureVelocityCommand).RaiseCanExecuteChanged();
                ((RelayCommand)TimeIntervalMeasureCommand).RaiseCanExecuteChanged();
                ((RelayCommand)CalibrateScaleCommand).RaiseCanExecuteChanged();
            });
        }

        // ── 캘리브레이션 ───────────────────────────────────────────────────────
        // 현재 화면 이미지에서 액적을 검출해, 입력한 노즐 피치(µm)로 µm/px 를 자동 산출한다.
        // 정상 토출 프레임(노즐당 액적 1개)이어야 피치가 정확하다.
        private async Task ExecuteCalibrateScaleAsync()
        {
            if (NozzlePitchUm <= 0)
            {
                _mainVM.AddLog("[VISION] DropWatcher: 노즐 피치(µm)를 먼저 입력하세요.", LogLevel.Warning);
                return;
            }

            // 라이브와 동시 캡쳐 금지 — 카메라 스트림을 두 곳에서 만지면 드라이버가 죽는다.
            bool wasLive = IsLiveView;
            if (wasLive) ToggleLiveView();
            await WaitLiveGrabDoneAsync();

            IsBusy = true;
            RaiseMeasureCanExecute();
            try
            {
                VisionImage frame;
                if (!string.IsNullOrEmpty(_measureSourcePath) && File.Exists(_measureSourcePath))
                    frame = new VisionImage { CameraId = CamId, FilePath = _measureSourcePath, IsValid = true };
                else
                    frame = await _vision.CaptureAsync(CamId, saveToDisk: true);

                var drops = await Task.Run(() => _proc.DetectDroplets(frame));
                double umpp = DropWatcherProcessor.CalibrateMicronsPerPixel(drops, NozzlePitchUm);
                if (double.IsNaN(umpp))
                {
                    _mainVM.AddLog(
                        $"[VISION] DropWatcher: µm/px 교정 실패 (검출 액적 {drops.Count}개 — 2개 이상 필요)",
                        LogLevel.Warning);
                    return;
                }

                MicronsPerPixel = umpp;
                _mainVM.AddLog(
                    $"[VISION] DropWatcher: µm/px 교정 완료 — {umpp:F3} µm/px (노즐 {drops.Count}개, 피치 {NozzlePitchUm:F1}µm)",
                    LogLevel.Success);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: µm/px 교정 실패: {ex.Message}", LogLevel.Error);
            }
            finally
            {
                IsBusy = false;
                RaiseMeasureCanExecute();
            }

            // 교정값으로 즉시 재측정(위 finally 로 IsBusy 해제 후 — 재측정이 IsBusy 를 다시 잡는다)
            await ExecuteMeasureAsync("Calibrate");
        }

        // 현재 캘리브레이션(µm/px, 노즐면 Y 등 전체 파라미터)을 DropWatcherConfig.json 에 저장.
        // 초점 기준 저장 — 지금 화면 이미지의 선명도를 기준값으로 삼는다.
        // 작업자가 "초점이 맞았다"고 확인한 시점에 눌러야 의미가 있다. 이후 측정은 이 기준 대비
        // 비율로 초점 이탈을 판정한다(선명도 절대값은 렌즈·배율마다 자릿수가 달라 기준이 못 된다).
        private void ExecuteCaptureFocusReference()
        {
            try
            {
                VisionImage frame;
                if (!string.IsNullOrEmpty(_measureSourcePath) && File.Exists(_measureSourcePath))
                    frame = new VisionImage { CameraId = CamId, FilePath = _measureSourcePath, IsValid = true };
                else
                {
                    _mainVM.AddLog("[VISION] DropWatcher: 초점 기준 저장 — 기준으로 삼을 이미지가 없습니다. " +
                                   "이미지를 열거나 측정을 먼저 하세요.", LogLevel.Warning);
                    return;
                }

                double sharpness = _proc.CaptureSharpnessReference(frame);
                if (sharpness <= 0)
                {
                    _mainVM.AddLog("[VISION] DropWatcher: 초점 기준 저장 실패 — 선명도를 측정할 수 없습니다.",
                                   LogLevel.Warning);
                    return;
                }

                OnPropertyChanged(nameof(ReferenceSharpness));
                _mainVM.AddLog($"[VISION] DropWatcher: 초점 기준 저장 — 선명도 {sharpness:F1} " +
                               $"(이후 {_procCfg.MinSharpnessRatio * 100:F0}% 미만이면 초점 저하로 표시). " +
                               "'교정값 저장'을 눌러야 파일에 남습니다.", LogLevel.Success);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: 초점 기준 저장 실패: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>저장된 초점 기준 선명도(0 이면 미설정 — 초점 검사 비활성).</summary>
        public double ReferenceSharpness => _procCfg.ReferenceSharpness;

        /// <summary>
        /// 지금 보이는 화면의 액적에서 노즐 격자를 읽어 가이드라인을 고정한다.
        /// 값은 <see cref="NozzlePitchPx"/>/<see cref="NozzleOriginXPx"/> 에 들어가고,
        /// [교정값 저장]을 눌러야 파일에 남는다 — 눌러 보고 마음에 안 들면 그냥 다시 맞추면 된다.
        /// </summary>
        private async Task ExecuteAutoFitGridAsync()
        {
            // 라이브를 먼저 세운다 — 5fps 로 도는 캡쳐와 동시에 한 장을 더 요청하면 같은
            // 카메라 스트림을 두 곳에서 만지게 되고, eBUS 드라이버가 네이티브 예외를 던진다.
            bool wasLive = IsLiveView;
            if (wasLive) ToggleLiveView();
            await WaitLiveGrabDoneAsync();

            IsBusy = true;
            RaiseMeasureCanExecute();
            bool failed = false;
            try
            {
                VisionImage frame;
                if (!string.IsNullOrEmpty(_measureSourcePath) && File.Exists(_measureSourcePath))
                    frame = new VisionImage { CameraId = CamId, FilePath = _measureSourcePath, IsValid = true };
                else
                    frame = await _vision.CaptureAsync(CamId, saveToDisk: false);

                var grid = await Task.Run(() => _proc.EstimateNozzleGrid(frame));
                if (grid is not { } g)
                {
                    _mainVM.AddLog(
                        "[VISION] DropWatcher: 격자 자동 맞춤 실패 — 액적이 2개 이상 보여야 간격을 잴 수 있습니다.",
                        LogLevel.Warning);
                    return;
                }

                NozzlePitchPx   = Math.Round(g.PitchPx, 1);
                NozzleOriginXPx = Math.Round(g.OriginXPx, 1);
                _mainVM.AddLog(
                    $"[VISION] DropWatcher: 격자 자동 맞춤 — 간격 {NozzlePitchPx:F1}px · 1번 X {NozzleOriginXPx:F1}px " +
                    $"(액적 {g.Count}개). 유지하려면 [교정값 저장]을 누르세요.", LogLevel.Success);
            }
            catch (Exception ex)
            {
                failed = true;

                // 8.1MB 프레임을 다루는 32비트 프로세스라, 주소공간이 마르면 OpenCV 네이티브가
                // "External component has thrown an exception" 으로 튄다 — 메시지만 보면 원인을
                // 알 수 없어 실장에서 시간을 버렸다(2026-08-08). 짚어주고 힙을 정리한다.
                _mainVM.AddLog($"[VISION] DropWatcher: 격자 자동 맞춤 실패: {ex.Message} " +
                               "(라이브를 오래 켜 뒀다면 메모리 부족일 수 있습니다 — 정리 후 다시 시도하세요)",
                               LogLevel.Error);
                ReclaimMemory();
            }
            finally
            {
                IsBusy = false;
                RaiseMeasureCanExecute();
                // 실패했으면 라이브를 되살리지 않는다 — 메모리 부족이 원인일 때 다시 켜면
                // 초당 5장씩 8.1MB 를 더 요구해 상황을 악화시킨다(실장 로그 2026-08-08).
                if (wasLive && !failed) ToggleLiveView();   // 보고 있던 라이브는 되돌려 준다
            }
        }

        /// <summary>
        /// 진행 중인 라이브 캡쳐 1장이 끝나기를 기다린다.
        /// 타이머를 세워도 그 순간 날아가 있던 요청은 남아 있어서, 그대로 새 캡쳐를 걸면
        /// 카메라 스트림을 동시에 두 곳에서 만지게 된다.
        /// </summary>
        private async Task WaitLiveGrabDoneAsync()
        {
            for (int i = 0; i < 40 && _liveGrabbing; i++) await Task.Delay(50);   // 최대 2초
        }

        private void ExecuteSaveCalibration()
        {
            try
            {
                new ConfigLoader().SaveDropWatcherConfig(_cfgPath, _procCfg);
                _mainVM.AddLog(
                    $"[VISION] DropWatcher: 캘리브레이션 저장 — {MicronsPerPixel:F3} µm/px, 노즐면 Y={NozzleYPixel:F0}px, " +
                    $"격자 {NozzlePitchPx:F1}px @ {NozzleOriginXPx:F1}px",
                    LogLevel.Success);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VISION] DropWatcher: 캘리브레이션 저장 실패: {ex.Message}", LogLevel.Error);
            }
        }

        // ── 그래프 초기 상태 ────────────────────────────────────────────────
        // 측정 전에는 빈 그래프(축만)로 둔다. 예전에는 데모용 가짜 곡선을 그렸는데,
        // 실측 결과처럼 보여 오해를 부르고 축(Time/Drop 1~5)도 실제 측정 축(Nozzle #)과 달랐다.
        // 측정하면 BuildDropletCharts 가 시리즈/축을 채운다.
        private void BuildCharts()
        {
            // 축 이름은 측정 후와 동일하게 유지 → 측정 전후로 라벨이 바뀌지 않는다.
            PositionYAxisTitle = "Drop Position (um)";

            ChartLabels    = Array.Empty<string>();
            VelocityValues = Array.Empty<double>();
            PositionValues = Array.Empty<double>();
            VolumeValues   = Array.Empty<double>();

            OnPropertyChanged(nameof(ChartLabels));
            OnPropertyChanged(nameof(VelocityValues));
            OnPropertyChanged(nameof(PositionValues));
            OnPropertyChanged(nameof(VolumeValues));
        }

        public void Dispose()
        {
            _liveTimer.Stop();
            _pollTimer.Stop();
            _measureCts?.Cancel();
            _measureCts?.Dispose();
            // 화면을 떠나도 헤드가 계속 토출하면 안 된다. 종료 경로라 무한정 기다리진 않는다.
            try { _trigger.Stop(); } catch { }
            // 카메라는 화면보다 오래 산다 — 트리거 모드로 남겨 두면 다음에 여는 화면이 멎는다.
            try { _vision.SetHardwareTrigger(CamId, false); } catch { }
            _trigger.Dispose();
            // 토출기는 장비 공용(SpitService)이라 여기서 Dispose 하지 않는다 — 화면을 닫았다고
            // 다른 화면의 스핏 버튼까지 죽으면 안 된다. 다만 돌고 있으면 멈춘다.
            try { if (SpitService.IsSpitting) SpitService.StopAsync(1_000).Wait(2_000); } catch { }
            try { _strobe.Enable(false); } catch { /* 이미 끊긴 포트 — 종료 경로라 무시 */ }
            _strobe.Dispose();
        }
    }
}
