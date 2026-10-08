using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.Infrastructure.Config;
using static IJPSystem.Platform.HMI.Common.Loc;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;

namespace IJPSystem.Platform.HMI.ViewModels
{
    public class MainDashboardViewModel : ViewModelBase
    {
        private double _tactTime;
        private string _currentStepName = "IDLE";
        private double _processProgress;
        private DispatcherTimer _procTimer;
        private readonly Action<string, LogLevel> _logAction;
        private readonly Action<bool> _onAlarmChanged;
        private readonly Action<string>? _raiseAlarm;
        // (pointName, axisName) → mm — 활성 레시피의 스캔축 티칭 좌표 조회용
        private readonly Func<string, string, double?>? _getPointAxisMm;

        /// <summary>레시피의 피듀셜 마크 간격 Y[mm] — 마크2 자리를 계산하는 데 쓴다.</summary>
        private readonly Func<double>? _getFiducialPitchYMm;
        private readonly Func<bool>? _hasActiveAlarm;
        // 활성 레시피의 프린팅수(Swath) / 스와스 간격 — 오토프린트 시퀀스 생성용
        private readonly Func<int>? _getSwathCount;
        private readonly Func<double>? _getSwathPitchMm;
        private readonly Func<int>? _getPrintDirection;   // 0=단방향, 1=양방향

        /// <summary>
        /// 이번 사이클의 인쇄 설정과, 시작하면 안 되는 이유. 운전 모드(Dry Run / Print Run)와
        /// 적재 상태를 아는 것은 MainViewModel 쪽이라 위임으로 받는다.
        /// </summary>
        private readonly Func<(Application.Sequences.PrintRunOptions Opts, string? Blocked)>? _getPrintRun;

        /// <summary>활성 레시피가 Dry Run 인가 — 연속 운전 토글의 사용 조건.</summary>
        private readonly Func<bool>? _isDryRun;

        /// <summary>START 옆에 띄울 인쇄 데이터 한 줄. 적재 상태를 아는 것은 MainViewModel 쪽이다.</summary>
        private readonly Func<PrintDataInfo>? _getPrintDataInfo;

        /// <summary>운전 한 번의 조건 줄들 — <c>[RUN] ▶</c> 아래에 붙인다(MainViewModel.DescribeRunContext).</summary>
        private readonly Func<System.Collections.Generic.IEnumerable<string>>? _describeRun;

        // 실장 구조 — 헤드: X(갠트리, 크로스스캔) + Z(승강) / 스테이지: Y(스캔 이송) + T(정렬 회전).
        // 메인 대시보드 애니메이션은 이 축들의 실측 위치·티칭 좌표로 구동한다.
        private const string ScanAxis  = "Y";   // 스캔(스테이지 이송)
        private const string StepAxis  = "X";   // 스와스 스텝오버(갠트리 크로스스캔)
        private const string LiftAxis  = "Z";   // 헤드 승강
        // 정렬축(T)은 대시보드 애니메이션에서 다루지 않는다 — 보정각이 화면에서 식별되지 않는 반면
        // 글라스를 회전시키면 인쇄 표시가 깨진다. T 는 MOTOR POSITION 패널의 숫자로 확인.

        private readonly IMachine _machine;
        private readonly IMotionService _motion;
        private CancellationTokenSource? _cts;
        private CancellationTokenSource? _stepCts;   // 스텝 단위 취소 (일시정지 시 사용)

        // 초기화(INITIALIZE) 수행에 의한 오토런 리셋 진행 플래그.
        // 진행 중이던 런을 취소한 뒤, 런의 finally 에서 ABORTED 대신 IDLE 초기상태로 정리하기 위함.
        private bool _resettingForInit;

        public ObservableCollection<SequenceStep> Steps { get; } = new();

        // 시퀀스 시작 시 캐싱되는 스캔축(ScanAxis) 티칭 좌표. View 가 GetLiveScanMm() 로
        // 스테이지 픽셀 위치·인쇄 진행률을 매핑할 때 사용:
        //   scan ∈ [PrintStart, PrintEnd] → 진행률 0..1 (스테이지가 고정 헤드 밑을 통과)
        public double ReadyScanMm      { get; private set; } = double.NaN;
        public double PrintStartScanMm { get; private set; } = double.NaN;

        /// <summary>
        /// 글라스 정렬 자리(마크1)의 스캔축 좌표[mm]. 티칭이 없으면 NaN.
        ///
        /// <para>정렬 구간은 인쇄 구간보다 훨씬 멀리 있다 — 이 장비는 인쇄가 Y 120~270mm 인데
        /// 정렬 자리가 274mm, 마크2 는 434mm 다. 대시보드가 인쇄 축척(2.9px/mm)으로 그리면
        /// 마크2 가 화면 밖 650px 지점이라 <b>정렬 이동이 통째로 안 보인다</b>. 그래서 정렬
        /// 구간만 따로 그리고, 그 기준점이 이 값이다.</para>
        /// </summary>
        public double GlassAlignScanMm { get; private set; } = double.NaN;

        /// <summary>
        /// 마크2 자리의 스캔축 좌표[mm]. 티칭이나 레시피 간격이 없으면 NaN.
        ///
        /// <para><b>왜 좌표로 들고 있나</b>: 대시보드는 정렬 왕복을 그릴 때 "지금 마크1 쪽인가
        /// 마크2 쪽인가"를 알아야 한다. 예전에는 그것을 <c>실측Y &gt; 마크1Y</c> 로 판단했는데,
        /// 그건 <b>마크2 가 +Y 쪽</b>일 때만 맞는 식이다. 이 장비는 마크2 가 -Y 쪽이라
        /// 그 가지에 영영 못 들어갔고, 정렬 내내 글라스가 제자리에 붙어 있었다(2026-08-28).</para>
        ///
        /// <para>방향은 <c>GlassAlign.StageMoveToMark2</c> 한 곳에서만 정한다 — 여기서 부호를
        /// 다시 쓰면 언젠가 한쪽만 고치고, 그때 화면이 반대로 움직인다.</para>
        /// </summary>
        public double GlassAlignMark2ScanMm { get; private set; } = double.NaN;
        public double PrintEndScanMm   { get; private set; } = double.NaN;
        public bool   HasPrintRange => !double.IsNaN(PrintStartScanMm)
                                    && !double.IsNaN(PrintEndScanMm)
                                    && Math.Abs(PrintEndScanMm - PrintStartScanMm) > 0.001;
        public bool   HasReadyMapping => !double.IsNaN(ReadyScanMm)
                                      && !double.IsNaN(PrintStartScanMm)
                                      && Math.Abs(PrintStartScanMm - ReadyScanMm) > 0.001;

        // ── 헤드 승강(Z) 티칭 좌표 ─────────────────────────────────────────
        // PRINT HEAD UP / DOWN 포인트의 Z 값. 있으면 애니메이션이 실측 Z 에 동기되고,
        // 없으면 View 가 기존 스크립트(스텝 진입 후 0.7초 Lerp)로 폴백한다.
        public double HeadUpLiftMm   { get; private set; } = double.NaN;
        public double HeadDownLiftMm { get; private set; } = double.NaN;
        public bool   HasLiftMapping => !double.IsNaN(HeadUpLiftMm)
                                     && !double.IsNaN(HeadDownLiftMm)
                                     && Math.Abs(HeadDownLiftMm - HeadUpLiftMm) > 0.001;

        // ── 스와스 스텝오버(X) 매핑 ────────────────────────────────────────
        // X 는 절대 티칭 좌표가 없고 패스 사이 상대이동(MoveAxisRelative swathPitch)이라,
        // 시퀀스 시작 시점의 X 를 원점으로 잡아 (현재X − 시작X) / 전체이동량 으로 진행률을 만든다.
        //   전체이동량 = 스와스간격 × (swath − 1)
        // ※ 스와스간격 = 노즐 피치 × 총 노즐 수 (2026-09-03). 예전에는 레시피의 [헤드 길이]를
        //   그대로 썼는데, 그건 사양서 치수라 노즐이 실제로 덮은 폭과 달랐다.
        public double StepOriginMm { get; private set; } = double.NaN;
        public double StepSpanMm   { get; private set; } = double.NaN;
        public bool   HasStepMapping => !double.IsNaN(StepOriginMm)
                                     && !double.IsNaN(StepSpanMm)
                                     && Math.Abs(StepSpanMm) > 0.001;

        // ── 축 실측 샘플 ─────────────────────────────────────────────────
        //
        // ★읽기를 <b>화면 스레드 밖</b>에서 한다.
        //
        //   예전에는 View 의 프레임 콜백(CompositionTarget.Rendering)이 GetLiveScanMm() 을 부르면
        //   그 안에서 곧바로 EtherCAT 을 읽었다. 그 콜백은 WPF 가 프레임을 <b>합성하기 직전</b>에
        //   도는 자리라, 읽기에 걸린 시간이 그대로 프레임 지연이 된다 — 한 번이 16.7ms 를 넘으면
        //   그 프레임은 사라진다. GetActualPosition 한 번은 네이티브 호출 네 개다
        //   (GetPosition·GetFlags·IsBusy·GetDI).
        //
        //   2026-09-20 에 넣은 위치 보간(GetSmoothScanMm)은 <b>계단</b>을 고치는 것이지
        //   빠진 프레임을 되살리지 못한다. 그래서 "덜 끊기지만 여전히 끊긴다" 였다(2026-10-02).
        //
        //   이제 폴러가 따로 돌며 샘플을 만들어 두고, 화면은 <b>캐시만</b> 읽는다.
        //   화면 쪽 호출은 어느 것도 하드웨어를 건드리지 않는다.
        //
        //   읽기 주기는 둘로 나눈다 — 4축을 전부 25Hz 로 읽으면 스캔 중 버스 경합이 4배가 된다.
        //     · 스캔축(Y) : 40ms(≈25Hz) — 애니메이션이 매 프레임 따라가야 하는 유일한 축
        //     · X/Z       : 200ms(5Hz)  — 스텝오버·승강은 이산적이고 느려 5Hz 로 충분

        /// <summary>스캔축 폴링 주기 [ms].</summary>
        private const double ScanPollMs = 40;

        /// <summary>느린 축은 이 배수마다 한 번 읽는다(40ms × 5 = 200ms).</summary>
        private const int SlowEveryNth = 5;

        /// <summary>
        /// 속도 평활 계수(0~1). 1 이면 평활 없음.
        ///
        /// <para>두 표본만으로 낸 속도는 폴링 지터를 그대로 탄다 — 40ms 주기가 42ms 로만 벌어져도
        /// 속도가 5% 흔들리고, 그 흔들림이 앞질러 그리는 양에 곱해져 화면이 떤다.</para>
        /// </summary>
        private const double VelocityBlend = 0.35;

        /// <summary>
        /// 한 번에 통째로 갈아 끼우는 스캔축 샘플. 불변으로 쓰므로 락 없이 건네도 찢어지지 않는다
        /// (만들어 채운 뒤 <see cref="_scan"/> 에 한 번 대입한다).
        /// </summary>
        private sealed class ScanSample
        {
            public double Mm;           // 실측 위치
            public double AtMs;         // 그 값을 <b>읽고 난</b> 시각
            public double MmPerMs;      // 평활된 속도
            public double IntervalMs;   // 직전 샘플과의 간격 — 앞질러 그릴 한도
        }

        private sealed class SlowSample
        {
            public double StepMm;
            public double LiftMm;
        }

        private volatile ScanSample? _scan;
        private volatile SlowSample? _slow;

        // 시각은 Stopwatch 로 잰다. Environment.TickCount64 는 분해능이 ~15.6ms 라
        // 폴링 간격도 보간량도 15.6ms 단위로만 변해, 애써 메워 넣은 위치가 다시
        // 계단이 된다(초당 60프레임 중 실제로는 3~4가지 위치만 나옴).
        private static double NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0
                                         / System.Diagnostics.Stopwatch.Frequency;

        private Timer? _axisPoll;
        private int    _polling;        // 재진입 방지 — 한 주기가 40ms 를 넘으면 다음 콜백이 겹친다
        private int    _slowTick;
        private double _prevMm = double.NaN;
        private double _prevAtMs;

        /// <summary>
        /// 축 폴링 시작. View 가 프레임 콜백을 걸 때 같이 켠다 — 화면이 안 그리는 동안
        /// 하드웨어를 두드릴 이유가 없다.
        /// </summary>
        public void StartLivePolling()
        {
            if (_axisPoll != null) return;
            _prevMm   = double.NaN;
            _slowTick = SlowEveryNth;        // 첫 주기에 느린 축도 함께 채운다

            // 첫 샘플은 여기서 바로 만든다 — 폴러를 기다리면 첫 프레임이 0 으로 그려져 튄다.
            PollAxes();
            _axisPoll = new Timer(_ => PollAxes(), null, (int)ScanPollMs, (int)ScanPollMs);
        }

        /// <summary>축 폴링 정지.</summary>
        public void StopLivePolling()
        {
            var t = _axisPoll;
            _axisPoll = null;
            t?.Dispose();
        }

        private void PollAxes()
        {
            // 앞 주기가 아직 안 끝났으면 건너뛴다. 겹쳐 돌면 같은 포트를 두 스레드가 두드린다.
            if (Interlocked.Exchange(ref _polling, 1) == 1) return;
            try
            {
                var motion = _machine.Motion;
                if (motion == null) return;

                // ★시각은 읽고 <b>난 뒤</b>에 찍는다. 읽기 전에 찍으면 읽는 데 걸린 시간만큼
                //   위치와 시각이 어긋나고, 그 편차가 흔들리면 속도 추정이 그대로 흔들린다.
                double t0 = NowMs();
                double mm = motion.GetActualPosition(ScanAxis);
                double at = NowMs();

                double interval = double.IsNaN(_prevMm) ? ScanPollMs : at - _prevAtMs;
                double v = 0.0;
                if (!double.IsNaN(_prevMm) && interval > 0)
                {
                    double raw = (mm - _prevMm) / interval;
                    var prev = _scan;
                    v = prev == null ? raw : prev.MmPerMs + (raw - prev.MmPerMs) * VelocityBlend;
                }
                _prevMm   = mm;
                _prevAtMs = at;

                _scan = new ScanSample { Mm = mm, AtMs = at, MmPerMs = v, IntervalMs = interval };

                if (++_slowTick >= SlowEveryNth)
                {
                    _slowTick = 0;
                    _slow = new SlowSample
                    {
                        StepMm = motion.GetActualPosition(StepAxis),
                        LiftMm = motion.GetActualPosition(LiftAxis),
                    };
                }

                // 상세 로그가 켜져 있을 때만 — 읽기가 얼마나 걸리고 주기가 얼마나 흔들리는지는
                // 현장에서 이 줄 말고는 알 길이 없다. 끊김의 원인이 읽기인지 그리기인지 가른다.
                LoggerService.WriteVerbose(() =>
                    $"[DASH] 축 읽기 {at - t0:F1}ms · 주기 {interval:F1}ms · " +
                    $"Y {mm:F3}mm ({v * 1000:F1}mm/s)");
            }
            catch (Exception ex)
            {
                LoggerService.WriteVerbose(() => $"[DASH] 축 읽기 실패 — {ex.GetType().Name}: {ex.Message}");
            }
            finally { Interlocked.Exchange(ref _polling, 0); }
        }

        /// <summary>
        /// 축 실측 위치[mm]. <b>캐시만 읽는다</b> — 프레임 콜백에서 매 프레임 불러도 안전하다.
        /// 폴러가 아직 안 돌았으면(화면 밖 호출) 그때 한 번만 직접 읽는다.
        /// </summary>
        public double GetLiveAxisPos(string axisNo)
        {
            if (axisNo == ScanAxis)
            {
                var s = _scan;
                if (s != null) return s.Mm;
            }
            else
            {
                var s = _slow;
                if (s != null)
                {
                    if (axisNo == StepAxis) return s.StepMm;
                    if (axisNo == LiftAxis) return s.LiftMm;
                }
            }
            return _machine.Motion?.GetActualPosition(axisNo) ?? 0.0;
        }

        public double GetLiveScanMm()   => GetLiveAxisPos(ScanAxis);

        /// <summary>
        /// 스캔축 위치를 <b>지금 이 프레임 시각</b>으로 맞춘 값[mm] — 그림 전용.
        ///
        /// <para>실측은 25Hz(40ms)인데 화면은 60fps 다. 실측값을 그대로 그리면 같은 자리에서
        /// 2~3프레임 멈췄다 한 번에 튀어, 인쇄 이송(Y)이 계단처럼 끊겨 보인다. 읽기를 60Hz 로
        /// 올리면 스캔 중 EtherCAT 버스 경합이 늘어 더 끊기므로, 읽는 횟수는 두고
        /// <b>직전 샘플의 속도로 사이를 메운다</b>.</para>
        ///
        /// <para>앞질러 그리는 양은 한 샘플 주기로 제한한다. 축이 갑자기 서면 그만큼만 넘어갔다가
        /// 다음 샘플에서 제자리로 돌아온다 — 등속 구간(인쇄 이송)에서는 어긋남이 없다.
        /// 판정(마크1 도달 등)은 이 값이 아니라 실측값으로 해야 한다.</para>
        /// </summary>
        public double GetSmoothScanMm()
        {
            var s = _scan;
            if (s == null) return GetLiveScanMm();
            if (Math.Abs(s.MmPerMs) < 1e-9) return s.Mm;      // 정지 — 메울 것이 없다

            // 한도는 '실제 샘플 간격'이다. 상수로 묶으면 주기가 조금만 벌어져도 남는 시간 동안
            // 그림이 멈췄다 다음 샘플에서 튄다. 폴러가 한 번 크게 밀린 경우까지 따라가지는 않는다.
            double limit = Math.Clamp(s.IntervalMs, ScanPollMs, ScanPollMs * 3);
            double ahead = Math.Clamp(NowMs() - s.AtMs, 0.0, limit);
            return s.Mm + s.MmPerMs * ahead;
        }
        public double GetLiveStepMm()   => GetLiveAxisPos(StepAxis);
        public double GetLiveLiftMm()   => GetLiveAxisPos(LiftAxis);

        private void CachePrintRange()
        {
            ReadyScanMm      = _getPointAxisMm?.Invoke(PointNames.Ready,      ScanAxis) ?? double.NaN;
            PrintStartScanMm = _getPointAxisMm?.Invoke(PointNames.PrintOrigin, ScanAxis) ?? double.NaN;
            PrintEndScanMm   = _getPointAxisMm?.Invoke(PointNames.PrintEnd,   ScanAxis) ?? double.NaN;
            GlassAlignScanMm = _getPointAxisMm?.Invoke(PointNames.GlassAlign, ScanAxis) ?? double.NaN;

            // 마크2 자리 = 마크1 + 스테이지 이동량. 부호는 GlassAlign 이 정한다(위 설명 참고).
            double pitchY = _getFiducialPitchYMm?.Invoke() ?? 0.0;
            GlassAlignMark2ScanMm = double.IsNaN(GlassAlignScanMm) || pitchY <= 0
                ? double.NaN
                : GlassAlignScanMm + Infrastructure.Vision.GlassAlign.StageMoveToMark2(0, pitchY).Dy;

            OnPropertyChanged(nameof(ReadyScanMm));
            OnPropertyChanged(nameof(GlassAlignScanMm));
            OnPropertyChanged(nameof(GlassAlignMark2ScanMm));
            OnPropertyChanged(nameof(PrintStartScanMm));
            OnPropertyChanged(nameof(PrintEndScanMm));
            OnPropertyChanged(nameof(HasPrintRange));
            OnPropertyChanged(nameof(HasReadyMapping));

            // 헤드 승강(Z) — 티칭 포인트에서 직접.
            HeadUpLiftMm   = _getPointAxisMm?.Invoke(PointNames.PrintHeadUp,   LiftAxis) ?? double.NaN;
            HeadDownLiftMm = _getPointAxisMm?.Invoke(PointNames.PrintHeadDown, LiftAxis) ?? double.NaN;
            OnPropertyChanged(nameof(HeadUpLiftMm));
            OnPropertyChanged(nameof(HeadDownLiftMm));
            OnPropertyChanged(nameof(HasLiftMapping));

            // 스와스 스텝오버(X) — 현재 X 를 원점으로, 전체 이동량은 스와스간격 × (swath−1).
            int    swath  = Math.Max(1, _getSwathCount?.Invoke() ?? 1);
            double swathPitch = _getSwathPitchMm?.Invoke() ?? 0.0;
            StepOriginMm = _machine.Motion != null ? GetLiveAxisPos(StepAxis) : double.NaN;
            StepSpanMm   = (swath > 1 && swathPitch > 0) ? swathPitch * (swath - 1) : double.NaN;
            OnPropertyChanged(nameof(StepOriginMm));
            OnPropertyChanged(nameof(StepSpanMm));
            OnPropertyChanged(nameof(HasStepMapping));
        }

        // 일시정지 게이트 — OCE 없이 폴링으로 대기. 알람과 STOP 의미가 다르다:
        //   알람: 모터 즉시 정지 + 진행 step 취소 → 재개 시 같은 step 재실행
        //   STOP: 현재 step 은 끝까지 완료, 다음 step 진입 전 정지 → 재개 시 다음 step 부터
        private bool _isPaused;
        public bool IsPaused
        {
            get => _isPaused;
            private set
            {
                if (SetProperty(ref _isPaused, value))
                {
                    // 정지 상태든 일시정지 상태든 START 로 활성화되어야 하므로 둘 다 재평가
                    (StartCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (StopCommand  as RelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        // 알람으로 멈춘 것인지(=STOP 버튼으로 멈춘 것과 구분). 알람 해제 시 자동 재개하지 않기 위해 필요.
        private bool _pausedByAlarm;
        // 현재 알람이 떠 있는지 — 알람 상태에서 START 를 눌러 재개하는 것을 막는다.
        private bool _alarmActive;

        // MainViewModel 이 AlarmVM.HasActiveAlarm 변경 시 호출
        public void OnAlarmActiveChanged(bool isAlarmActive)
        {
            _alarmActive = isAlarmActive;
            (StartCommand as RelayCommand)?.RaiseCanExecuteChanged();

            if (!IsRunning) return;

            if (isAlarmActive && !IsPaused)
            {
                IsPaused = true;
                _pausedByAlarm = true;
                StopAllMotion();
                // 진행 중 step 의 await 를 즉시 깨움 → 외부 루프가 게이트에서 대기
                _stepCts?.Cancel();
                _logAction?.Invoke(T("Log_AutoPrintAlarmPause"), LogLevel.Warning);
            }
            else if (!isAlarmActive && IsPaused && _pausedByAlarm)
            {
                // ★알람이 풀려도 자동으로 재개하지 않는다(실장 2026-08-04).
                //   예전엔 여기서 게이트를 열어, 알람 이력 화면에서 해제하는 순간
                //   조작자가 메인 화면을 보고 있지 않은 상태로 설비가 다시 움직였다.
                //   재개는 반드시 사람이 메인 화면에서 START 를 누르거나 초기화를 실행해야 한다.
                _pausedByAlarm = false;
                _logAction?.Invoke(T("Log_AutoPrintAlarmResume"), LogLevel.Warning);
            }
        }

        private void StopAllMotion()
        {
            try
            {
                var allAxes = _machine.Motion?.GetAllStatus();
                if (allAxes == null) return;
                foreach (var ax in allAxes)
                    _ = _machine.Motion!.Stop(ax.AxisNo);
            }
            catch (Exception ex)
            {
                _logAction?.Invoke(T("Log_AutoPrintStopMotionError", ex.Message), LogLevel.Error);
            }
        }

        private string _selectedRecipeName = "None";
        public string SelectedRecipe
        {
            get => _selectedRecipeName;
            set => SetProperty(ref _selectedRecipeName, value);
        }
        
        #region Properties
        private int _totalCount;
        public int TotalCount
        {
            get => _totalCount;
            set => SetProperty(ref _totalCount, value);
        }

        // 활성 레시피의 프린팅수(Swath) — 메인화면 표시용. 센서 폴링에서 갱신.
        private int _swathCount = 1;
        public int SwathCount
        {
            get => _swathCount;
            set => SetProperty(ref _swathCount, value);
        }

        // 프린팅 방향(애니메이션이 참조) — 시퀀스 생성 시 1회 확정. true=양방향(왕복 프린트), false=단방향(프린트 후 복귀).
        private bool _isBidirectional = true;
        public bool IsBidirectional
        {
            get => _isBidirectional;
            set => SetProperty(ref _isBidirectional, value);
        }

        /// <summary>
        /// 패스 한 번에 스캔축이 <b>실제로 지나갈 거리</b>[mm]. 0 이면 티칭된 PRINT END 까지 간다.
        ///
        /// <para><b>화면 눈금과 다른 값이다.</b> 대시보드는 티칭된 PRINT ORIGIN↔PRINT END 로
        /// 눈금을 만드는데, Print Run 의 주행 거리는 <b>패턴 길이</b>가 정한다 — 2026-10-08 실장에서
        /// 티칭 150mm 구간에 패턴은 100.03mm 였다. 둘을 같다고 보면 인쇄 영역 표시가 안 찍은
        /// 자리까지 덮는다. 찍지 않은 곳을 찍은 것처럼 보여 주는 것이 이 장비에서 가장 나쁜 표시다.</para>
        /// </summary>
        private double _printTravelMm;
        public double PrintTravelMm
        {
            get => _printTravelMm;
            set => SetProperty(ref _printTravelMm, value);
        }

        public double TactTime
        {
            get => _tactTime;
            set => SetProperty(ref _tactTime, value);
        }

        public string CurrentStepName
        {
            get => _currentStepName;
            set => SetProperty(ref _currentStepName, value);
        }

        public double ProcessProgress
        {
            get => _processProgress;
            set => SetProperty(ref _processProgress, value);
        }

        private bool _isError;
        public bool IsError
        {
            get => _isError;
            set => SetProperty(ref _isError, value);
        }

        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    (StartCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (StopCommand  as RelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        // 진행 중인 시퀀스 스텝 번호(1-based, 대기=0). 화면 전환 후 재진입한 View 가
        // 애니메이션을 현재 스텝 기준으로 복원할 때 사용한다(AutoPrintStepChanged 와 동기).
        public int CurrentStepNumber { get; private set; }
        private string _activeRecipeName = string.Empty;
        public string ActiveRecipeName
        {
            get => _activeRecipeName;
            set => SetProperty(ref _activeRecipeName, value);
        }

        // 연속 운전 모드(UI 토글, 단일 소스). 런 루프가 매 사이클 이 값을 실시간으로 읽으므로
        // 단일/연속 운전 중에 토글을 바꾸면 다음 사이클부터 즉시 반영된다.
        private bool _isContinuousMode;
        public bool IsContinuousMode
        {
            get => _isContinuousMode;
            set => SetProperty(ref _isContinuousMode, CanUseContinuous && value);
        }

        /// <summary>
        /// 연속 운전을 쓸 수 있는가 — <b>Dry Run 에서만</b>.
        ///
        /// <para>Print Run 에서 무한 반복은 같은 그림을 같은 자리에 계속 겹쳐 찍는 것이다.
        /// 글라스는 한 장인데 사이클만 도니 잉크만 쌓인다. 모션 확인용으로 돌리는 Dry Run
        /// 에서만 뜻이 있다.</para>
        /// </summary>
        public bool CanUseContinuous => _isDryRun?.Invoke() ?? true;

        /// <summary>
        /// 운전 모드가 바뀌었을 때 부른다. Print Run 으로 넘어가면 <b>토글을 끈다</b> —
        /// 회색으로 비활성만 시키고 값을 켠 채로 두면, 런 루프는 그 값을 그대로 읽어 반복한다.
        /// </summary>
        public void RefreshRunModeGating()
        {
            if (!CanUseContinuous && _isContinuousMode)
                SetProperty(ref _isContinuousMode, false, nameof(IsContinuousMode));
            OnPropertyChanged(nameof(CanUseContinuous));
            RefreshPrintDataInfo();
        }

        // ── 인쇄 데이터 표시 ──────────────────────────────────────────────
        //
        // START 옆에서 "무엇을 찍는가" 에 답한다. 예전에는 이 화면에서 알 길이 없어
        // 패턴 인쇄 화면까지 건너가야 했고, Print Run 인데 안 올라가 있으면 모션만 돈 것을
        // 인쇄한 줄 알았다.

        private string _printDataTitle = "인쇄 데이터";
        public string PrintDataTitle { get => _printDataTitle; private set => SetProperty(ref _printDataTitle, value); }

        private string _printDataDetail = "";
        public string PrintDataDetail { get => _printDataDetail; private set => SetProperty(ref _printDataDetail, value); }

        /// <summary>찍을 것이 없는데 Print Run 인가 — 이때만 눈에 띄게 칠한다.</summary>
        private bool _printDataBlocked;
        public bool PrintDataBlocked { get => _printDataBlocked; private set => SetProperty(ref _printDataBlocked, value); }

        // 시작·종료·폭·스와스 — 패턴 생성 창의 Print Info 와 같은 네 줄이다.
        // START 를 누르기 직전에 "어디서 어디까지, 얼마나 넓게" 를 여기서 답한다.
        private string _printDataStart = "-";
        public string PrintDataStart { get => _printDataStart; private set => SetProperty(ref _printDataStart, value); }

        private string _printDataEnd = "-";
        public string PrintDataEnd { get => _printDataEnd; private set => SetProperty(ref _printDataEnd, value); }

        /// <summary>종료가 티칭 주행을 넘거나 티칭이 없는가 — 그대로 돌리면 뒤가 안 찍힌다.</summary>
        private bool _printDataRangeWarn;
        public bool PrintDataRangeWarn { get => _printDataRangeWarn; private set => SetProperty(ref _printDataRangeWarn, value); }

        private string _printDataWidth = "-";
        public string PrintDataWidth { get => _printDataWidth; private set => SetProperty(ref _printDataWidth, value); }

        private string _printDataSwath = "-";
        public string PrintDataSwath { get => _printDataSwath; private set => SetProperty(ref _printDataSwath, value); }

        /// <summary>스와스가 2 이상인가 — 지금은 첫 폭만 나간다.</summary>
        private bool _printDataSwathWarn;
        public bool PrintDataSwathWarn { get => _printDataSwathWarn; private set => SetProperty(ref _printDataSwathWarn, value); }

        /// <summary>
        /// 인쇄 정보 네 줄을 보일 것인가 — Dry Run 이나 미적재면 의미가 없어 통째로 숨긴다.
        ///
        /// <para>비주얼라이저의 <see cref="HasPrintRange"/> 와 다른 것이다. 그쪽은 티칭 좌표로
        /// 그림을 그릴 수 있는가이고, 이쪽은 적재된 데이터가 있는가다.</para>
        /// </summary>
        private bool _hasPrintDataRange;
        public bool HasPrintDataRange { get => _hasPrintDataRange; private set => SetProperty(ref _hasPrintDataRange, value); }

        /// <summary>적재 상태가 바뀌었을 때 부른다(로드·언로드·운전 모드 변경).</summary>
        public void RefreshPrintDataInfo()
        {
            var info = _getPrintDataInfo?.Invoke();
            if (info == null) return;

            PrintDataTitle   = info.Title;
            PrintDataDetail  = info.Detail;
            PrintDataBlocked = info.Blocked;

            PrintDataStart     = info.Start;
            PrintDataEnd       = info.End;
            PrintDataRangeWarn = info.RangeWarn;
            PrintDataWidth     = info.Width;
            PrintDataSwath     = info.Swath;
            PrintDataSwathWarn = info.SwathWarn;
            HasPrintDataRange  = info.Start != "-";
        }

        #endregion

        #region Commands
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ResetCommand { get; }

        public ICommand OpenDoorCommand { get; }
        public ICommand CloseDoorCommand { get; }
        public ICommand VacuumOnCommand { get; }
        public ICommand VacuumOffCommand { get; }
        #endregion

        #region View 동기화 이벤트
        // View 가 시각 애니메이션을 시퀀스 사이클에 동기화하기 위해 구독.
        // Started → 매 스텝마다 StepChanged → 종료 시 Completed 또는 Aborted.
        public event Action? AutoPrintStarted;
        public event Action? AutoPrintAborted;
        public event Action? AutoPrintCompleted;
        public event Action<int>? AutoPrintStepChanged;
        #endregion

        #region 센서 / 모터 상태

        private bool _isDoorLocked;
        public bool IsDoorLocked
        {
            get => _isDoorLocked;
            set => SetProperty(ref _isDoorLocked, value);
        }

        private bool _isVacuumOn;
        public bool IsVacuumOn
        {
            get => _isVacuumOn;
            set => SetProperty(ref _isVacuumOn, value);
        }

        private bool _isGlassDetected;
        public bool IsGlassDetected
        {
            get => _isGlassDetected;
            set => SetProperty(ref _isGlassDetected, value);
        }

        private bool _isEmoActive;
        public bool IsEmoActive
        {
            get => _isEmoActive;
            set => SetProperty(ref _isEmoActive, value);
        }

        // 온도 알람 (2호기 X008/X009). 1호기는 미배선이라 항상 false.
        private bool _isTempHighAlarm;
        public bool IsTempHighAlarm
        {
            get => _isTempHighAlarm;
            set => SetProperty(ref _isTempHighAlarm, value);
        }

        private bool _isTempLowAlarm;
        public bool IsTempLowAlarm
        {
            get => _isTempLowAlarm;
            set => SetProperty(ref _isTempLowAlarm, value);
        }

        // 온도 알람 rising-edge 추적(100ms 폴링에서 알람 1회만 발생시키기 위함)
        private bool _tempHighPrev;
        private bool _tempLowPrev;

        // MOTOR POSITION 패널 — 축 개수와 무관하게 설정(MotionAxisList) 기반으로 표시.
        // 1호기(3축)/2호기(6축)를 같은 바이너리로 지원하기 위해 고정 X/Y/Z/T 속성 대신 컬렉션 사용.
        public System.Collections.ObjectModel.ObservableCollection<MotorPositionVm> MotorPositions { get; }
            = new System.Collections.ObjectModel.ObservableCollection<MotorPositionVm>();
        private readonly System.Collections.Generic.Dictionary<string, MotorPositionVm> _motorPosMap = new();
        private bool _motorPosBuilt;

        // ── 드라이브(서보) 준비 표시등 ──────────────────────────────
        // 냉부팅 직후엔 서보 드라이브가 폴트로 올라올 수 있어, 이 상태에서 초기화를 누르면
        // ServoOn 이 EtherCAT 에러(-20280)로 실패한다. 작업자가 누르기 전에 눈으로 확인하도록
        // 모터 포지션 패널에 3색 표시등을 둔다. "Fault"=🔴 / "Connecting"=🟡 / "Ready"=🟢.
        private string _motorReadyState = "Connecting";
        public string MotorReadyState
        {
            get => _motorReadyState;
            set => SetProperty(ref _motorReadyState, value);
        }

        // 패널에 짧게 표기할 캡션
        private string _motorReadyText = "연결 대기중";
        public string MotorReadyText
        {
            get => _motorReadyText;
            set => SetProperty(ref _motorReadyText, value);
        }

        // 툴팁에 표기할 상세(폴트 축 등)
        private string _motorReadyDetail = "드라이브 연결 대기중";
        public string MotorReadyDetail
        {
            get => _motorReadyDetail;
            set => SetProperty(ref _motorReadyDetail, value);
        }
        #endregion

        public MainDashboardViewModel(
            Action<string, LogLevel> logAction,
            Action<bool> onAlarmChanged,
            IMachine machine,
            string initialActiveRecipe,
            IMotionService motion,
            Action<string>? raiseAlarm = null,
            Func<string, string, double?>? getPointAxisMm = null,
            Func<bool>? hasActiveAlarm = null,
            Func<int>? getSwathCount = null,
            Func<double>? getSwathPitchMm = null,
            Func<int>? getPrintDirection = null,
            Func<double>? getFiducialPitchYMm = null,
            Func<(Application.Sequences.PrintRunOptions Opts, string? Blocked)>? getPrintRun = null,
            Func<bool>? isDryRun = null,
            Func<PrintDataInfo>? getPrintDataInfo = null,
            Func<System.Collections.Generic.IEnumerable<string>>? describeRun = null)
        {
            _describeRun       = describeRun;
            _getPrintRun       = getPrintRun;
            _isDryRun          = isDryRun;
            _getPrintDataInfo  = getPrintDataInfo;
            _getFiducialPitchYMm = getFiducialPitchYMm;
            _logAction       = logAction;
            _onAlarmChanged  = onAlarmChanged;
            _raiseAlarm      = raiseAlarm;
            _getPointAxisMm  = getPointAxisMm;
            _hasActiveAlarm  = hasActiveAlarm;
            _getSwathCount   = getSwathCount;
            _getSwathPitchMm = getSwathPitchMm;
            _getPrintDirection = getPrintDirection;
            _machine = machine;
            _motion = motion;

            // 메모리 회수(압축 GC)는 모든 스레드를 세운다 — 운전 중에는 못 하게 막는다.
            // 정렬은 오토런 밖(글라스 화면)에서도 도니 둘 다 본다.
            Common.MemoryWatchdog.IsMachineBusy =
                () => IsRunning || IJPSystem.Platform.Application.Sequences.GlassAlignServices.IsRunning;

            ActiveRecipeName = initialActiveRecipe;

            // 정렬은 이 화면 밖에서도 시작된다(글라스 화면의 [Auto Align], 시퀀스 화면의 GLASS ALIGN).
            // 예전에는 자동 인쇄가 돌린 정렬만 알아서, 다른 두 길로 돌리면 메인 화면의 글라스가
            // 파킹 자리에 붙어 있었다(2026-08-28 실장). 이제 누가 돌리든 여기로 알려 온다.
            Application.Sequences.GlassAlignServices.RunningChanged += OnExternalAlignChanged;

            // 시작 — 정지 상태면 시퀀스 시작, 일시정지 상태면 재개.
            // 연속 여부는 IsContinuousMode 토글로 결정(별도 연속 버튼 없음).
            StartCommand = new RelayCommand(async _ =>
            {
                // 알람이 떠 있는 동안에는 시작도 재개도 막는다 — 원인을 두고 다시 움직이면 안 된다.
                if (_alarmActive)
                {
                    _logAction?.Invoke(T("Log_AutoPrintAlarmBlocked"), LogLevel.Warning);
                    return;
                }
                if (IsRunning && IsPaused)
                {
                    IsPaused = false;
                    _pausedByAlarm = false;
                    _logAction?.Invoke(T("Log_AutoPrintResume"), LogLevel.Info);
                    return;
                }
                if (!IsRunning)
                {
                    // 반복 여부는 런 루프가 IsContinuousMode 를 실시간으로 읽어 결정
                    if (IsContinuousMode)
                        _logAction?.Invoke(T("Log_AutoPrintContinuousStart"), LogLevel.Info);
                    await RunAutoPrintAsync();
                }
            }, _ => !_alarmActive && (!IsRunning || IsPaused));   // 알람 중에는 버튼 자체를 비활성

            // STOP 은 취소가 아니라 일시정지 — 현재 step 끝까지 마무리 후 다음 step 진입 전 멈춤. 재시작은 START.
            // 연속 토글도 함께 끔 → 재개 시 현재 사이클까지만 마치고 반복 종료(연속 취소를 시각적으로도 반영).
            StopCommand = new RelayCommand(_ =>
            {
                if (IsRunning && !IsPaused)
                {
                    IsContinuousMode = false;      // 연속 반복 중지(토글 OFF)
                    IsPaused = true;
                    _logAction?.Invoke(T("Log_AutoPrintStopPause"), LogLevel.Warning);
                }
            }, _ => IsRunning && !IsPaused);

            ResetCommand = new RelayCommand(_ =>
            {
                IsError = false;
                _onAlarmChanged?.Invoke(false);
                _machine.SetSystemStatus(MachineState.Standby);
                _logAction?.Invoke(T("Log_ErrorReset"), LogLevel.Info);
            });

            OpenDoorCommand = new RelayCommand(_ =>
            {
                // 가동 중 도어 오픈은 안전상 차단
                if (IsRunning)
                {
                    _logAction?.Invoke(T("Log_DoorOpenBlocked"), LogLevel.Warning);
                    return;
                }
                _machine.OpenDoor();
                IsDoorLocked = false;
                _logAction?.Invoke(T("Log_DoorOpen"), LogLevel.Info);
            });

            CloseDoorCommand = new RelayCommand(_ =>
            {
                _machine.CloseDoor();
                IsDoorLocked = true;
                _logAction?.Invoke(T("Log_DoorClose"), LogLevel.Info);
            });

            VacuumOnCommand = new RelayCommand(_ =>
            {
                _machine.VacuumOn();
                IsVacuumOn = true;
                _logAction?.Invoke(T("Log_VacuumOn"), LogLevel.Info);
            });

            VacuumOffCommand = new RelayCommand(_ =>
            {
                _machine.VacuumOff();
                IsVacuumOn = false;
                _logAction?.Invoke(T("Log_VacuumOff"), LogLevel.Info);
            });

            // 시작 전에도 우측 패널에 절차를 미리 표시
            BuildSteps();

            // 100ms 주기 센서 폴링 — 타이머의 유일한 책임
            _procTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _procTimer.Tick += (_, _) => UpdateSensorStatus();
            _procTimer.Start();

            StartEmoWatch();
        }

        /// <summary>운전 중 EMO 감시 — 화면 타이머 밖(스레드 풀)에서 돈다. 앱이 떠 있는 동안 계속.</summary>
        private Application.Safety.ConditionWatch? _emoWatch;

        /// <summary>
        /// 운전 중 EMO 가 들어오면 메인 CTS 를 <b>즉시</b> 취소해 step 을 깨운다.
        ///
        /// <para>예전에는 100ms 화면 타이머(UpdateSensorStatus) 안에서 했다. 화면 스레드가 막히면 취소도 같이
        /// 밀린다. 그래서 가장 급한 <b>취소만 감시 스레드에서 바로</b> 하고, 진공 OFF·램프·알람·로그는 지금까지처럼
        /// 화면 스레드에서 하되 최우선(Send)으로 넘긴다 — IO 드라이버를 부르는 스레드는 바꾸지 않는다.</para>
        ///
        /// <para>조건은 "EMO 눌림 그리고 운전 중" 이 참이 되는 순간이다. START 전에 눌려 있던 EMO 도 운전이
        /// 시작되는 순간 잡힌다. 예전처럼 매 틱 반복해 알람을 다시 부르지는 않는다.</para>
        /// </summary>
        private void StartEmoWatch()
        {
            if (_machine == null) return;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;

            _emoWatch = new Application.Safety.ConditionWatch(
                condition: () => _isRunning && _machine.IsEmoActive(),
                onRaised: () =>
                {
                    var cts = _cts;
                    try { cts?.Cancel(); } catch (ObjectDisposedException) { /* 막 끝난 운전 */ }

                    void Rest()
                    {
                        _machine.VacuumOff();
                        _machine.SetSystemStatus(MachineState.Emergency);
                        _onAlarmChanged?.Invoke(true);
                        _logAction?.Invoke(T("Log_EmoStopped"), LogLevel.Fatal);
                        _raiseAlarm?.Invoke("SNS-EMO");
                    }

                    if (dispatcher != null) dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)Rest);
                    else Rest();
                },
                periodMs: 50,
                onError: ex => LoggerService.WriteToFile("ERROR", $"[SAFETY] EMO 감시 오류 — {ExceptionText.Summary(ex)}"));

            _emoWatch.Start();
        }

        // def.Name 은 번역 키 (Step_AutoPrint_*). NameKey 를 보존해 언어 변경 시
        // RefreshStepNames() 로 재번역할 수 있게 한다.
        private void BuildSteps()
        {
            Steps.Clear();

            // 인쇄 설정은 MainViewModel 이 판정한다(운전 모드·적재 상태를 아는 쪽). 위임이 없으면
            // 예전처럼 레시피 값만으로 모션 시퀀스를 만든다 — 그 경우는 언제나 Dry Run 이다.
            var opts = _getPrintRun?.Invoke().Opts
                ?? new Application.Sequences.PrintRunOptions
                {
                    SwathCount    = _getSwathCount?.Invoke() ?? 1,
                    SwathPitchMm  = _getSwathPitchMm?.Invoke() ?? 0,
                    Bidirectional = (_getPrintDirection?.Invoke() ?? 1) == 1,
                };

            // 애니메이션(OnFrameTick)이 참조하는 SwathCount/IsBidirectional 을 시퀀스 생성 시 1회 확정.
            // (센서 100ms 폴링으로 매번 읽지 않음 — 값은 사이클 시작 때만 바뀌므로 폴링 불필요)
            SwathCount = Math.Max(1, opts.SwathCount);
            IsBidirectional = opts.Bidirectional;
            // 부호는 방향이고, 화면은 길이만 쓴다. Dry Run 은 0 = 티칭 끝까지.
            PrintTravelMm = Math.Abs(opts.ScanTravelMm);
            foreach (var def in AutoPrintSequence.Build(_machine, _motion, opts))
            {
                Steps.Add(new SequenceStep
                {
                    Number  = def.Number,
                    NameKey = def.Name,
                    Name    = Common.Loc.T(def.Name),
                    Action  = def.Action,
                });
            }
        }

        // 사이클 시작 파라미터 1줄 — 재현에 필요한 값(레시피·프린팅수·헤드길이·방향·드라이버)을
        // 한 줄로 남긴다. 이게 없으면 로그만 받아서는 어떤 조건으로 돌았는지 알 수 없다.
        private void LogCycleParameters(int cycle, int totalSteps)
        {
            var dm = AppSettingsService.Current?.DriverMode;

            // Print Run 에서는 레시피의 프린팅수·스와스간격이 쓰이지 않는다 — 인쇄 데이터가 정한다.
            // 예전에는 여기 레시피 값을 그대로 적어, 실제로 쓰이지 않은 숫자가 로그에 남았다.
            bool dry = _isDryRun?.Invoke() ?? true;
            string swath = dry
                ? $"프린팅수 {SwathCount}, 스와스간격 {(_getSwathPitchMm?.Invoke() ?? 0):F3}mm"
                : "스와스·간격은 인쇄 데이터 기준([RUN] 데이터 줄 참고)";

            _logAction(
                $"[SEQ] AutoPrint 사이클 {cycle} 시작 — 레시피 '{ActiveRecipeName}', {swath}, " +
                $"{(IsBidirectional ? "양방향" : "단방향")}, 연속운전 {(IsContinuousMode ? "ON" : "OFF")}, " +
                $"스텝 {totalSteps}개, 드라이버 IO={dm?.IO}/Motion={dm?.Motion}/Vision={dm?.Vision}",
                LogLevel.Info);
        }


        /// <summary>
        /// 번역 키로 스텝 번호를 찾는다. 없으면 0.
        ///
        /// <para><b>화면이 번호를 코드에 박지 않게 하려고 둔다.</b> 대시보드 애니메이션은
        /// "8번이 인쇄" 같은 상수로 돌아갔는데, 시퀀스 앞에 단계가 하나라도 끼면 전부 어긋난다 —
        /// 실제로 글라스 정렬 16단계를 넣자 애니메이션이 통째로 밀렸다(2026-08-26).</para>
        /// </summary>
        public int StepNumberOf(string nameKey)
        {
            foreach (var s in Steps)
                if (string.Equals(s.NameKey, nameKey, StringComparison.Ordinal)) return s.Number;
            return 0;
        }

        /// <summary>스텝 번호 → 번역 키. 없으면 null.</summary>
        public string? StepKeyOf(int number)
        {
            foreach (var s in Steps)
                if (s.Number == number) return s.NameKey;
            return null;
        }

        /// <summary>
        /// 주행(인쇄 스캔) 스텝 번호 — 나온 순서대로. 한 칸이 패스 하나다.
        ///
        /// <para><b>패스 한 묶음이 몇 스텝인지는 운전 모드가 정한다.</b> Print Run 은 패스마다
        /// Step_Print_StartSwath 가 하나 더 붇고(단방향 7스텝), 인터레이스는 Step_Print_PassStep
        /// 둘이 더 붇는다. 화면이 묶음 크기를 가정하고 나누면 그중 하나만 달라져도 주행 스텝을
        /// 못 알아본다 — 2026-10-08 실장에서 두 번째 패스부터 인쇄 밴드가 시작과 동시에 꽉
        /// 찼다. 몇 번 주행하며 어디서 주행하는가는 이 목록이 그 자체로 말해 준다.</para>
        /// </summary>
        public int[] ScanStepNumbers()
        {
            var list = new List<int>();
            foreach (var s in Steps)
                if (string.Equals(s.NameKey, "Step_Print_Scan", StringComparison.Ordinal))
                    list.Add(s.Number);
            list.Sort();
            return list.ToArray();
        }

        private bool _isAligning;

        /// <summary>
        /// 지금 글라스 정렬 구간인가.
        ///
        /// <para>정렬은 인쇄 경로 밖에서 ±피듀셜 간격만큼 오간다. 그 움직임을 인쇄 진행률로
        /// 옮기면 대시보드에서 글라스가 튄다 — 정렬 중에는 화면을 그대로 둔다.</para>
        /// </summary>
        public bool IsAligning
        {
            get => _isAligning;
            private set => SetProperty(ref _isAligning, value);
        }

        /// <summary>
        /// 이 화면 밖에서 정렬이 시작·종료됐다 — 글라스 화면의 [Auto Align], 시퀀스 화면의 GLASS ALIGN.
        ///
        /// <para>자동 인쇄가 도는 중이면 손대지 않는다. 그쪽은 단계마다 <see cref="IsAligning"/> 을
        /// 정확히 켜고 끄므로, 여기서 끼어들면 정렬이 끝난 뒤에도 켜진 채로 남는다.</para>
        ///
        /// <para>정렬 자리 좌표(<see cref="GlassAlignScanMm"/> 등)는 자동 인쇄 시작 때만 읽어
        /// 두었다. 밖에서 시작한 판은 그 시점을 지나오지 않으므로 여기서 한 번 읽는다 —
        /// 안 읽으면 값이 NaN 이라 화면이 "티칭 없음"으로 보고 파킹 자리에 그대로 둔다.</para>
        /// </summary>
        private void OnExternalAlignChanged(bool running)
        {
            // 이벤트는 시퀀스 스레드에서 온다 — 화면 값은 UI 스레드에서 건드린다.
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(() => OnExternalAlignChanged(running)));
                return;
            }

            if (IsRunning) return;              // 자동 인쇄가 주인일 때는 그쪽 판단을 따른다

            if (running)
            {
                CachePrintRange();
                _logAction?.Invoke(
                    $"[DASH] 정렬 애니메이션 — 마크1 Y={GlassAlignScanMm:F3} · 마크2 Y={GlassAlignMark2ScanMm:F3} · " +
                    $"READY Y={ReadyScanMm:F3} · 티칭매핑={HasReadyMapping}",
                    LogLevel.Info);
            }
            IsAligning = running;
        }
        /// <summary>언어 변경 시 호출 — 진행 중이어도 표시명만 갱신</summary>
        public void RefreshStepNames()
        {
            foreach (var s in Steps)
                s.Name = Common.Loc.T(s.NameKey);
        }

        private void MarkRunningStepAs(StepStatus status)
        {
            var running = Steps.FirstOrDefault(s => s.Status == StepStatus.Running);
            if (running != null) running.Status = status;
        }

        private async Task RunAutoPrintAsync()
        {
            // 가동 중 재진입은 CanExecute 에서 막히므로 여기서는 사전 조건만 확인
            if (!CheckSafetyBeforeStart()) return;

            IsRunning  = true;
            IsError    = false;
            ProcessProgress = 0;
            IsAligning = false;
            CurrentStepNumber = 0;
            CurrentStepName = "STARTING";
            CachePrintRange();

            // ── 운전 기록 시작 ──
            // 이 운전의 로그를 번호 하나로 묶는다 — 여기부터 끝(finally)까지 파일·DB 로그 줄 끝에
            // 번호가 붙는다(RunContext). 불량 신고가 오면 번호로 그 운전의 줄만 골라낸다.
            // 조건 줄은 [RUN] ▶ 바로 아래 — 무엇으로 찍었나를 한자리에서 읽게.
            string runId   = RunContext.Begin();
            var    runStart = DateTime.Now;
            string outcome = "끝남(사유 미상)";
            _logAction?.Invoke($"[RUN] ▶ {runId} AutoPrint 시작{SessionUser.Tag}", LogLevel.Info);
            // 조건 수집이 실패해도 운전은 시작한다 — 이 자리는 try 밖이라, 여기서 예외가 새면
            // IsRunning 이 켜진 채로 남아 다시는 START 가 안 된다.
            try
            {
                if (_describeRun != null)
                    foreach (var line in _describeRun())
                        _logAction?.Invoke($"[RUN]   {line}", LogLevel.Info);
            }
            catch (Exception ex)
            {
                _logAction?.Invoke($"[RUN]   (조건 수집 실패: {ExceptionText.Summary(ex)})", LogLevel.Warning);
            }

            // 정렬 애니메이션이 무엇을 근거로 그리는지 한 줄 남긴다 — 글라스가 안 움직인다는
            // 신고가 올 때, 티칭이 없는 것인지 피듀셜 간격이 0 인 것인지 로그만으로 갈린다.
            _logAction?.Invoke(
                $"[DASH] 정렬 애니메이션 — 마크1 Y={GlassAlignScanMm:F3} · 마크2 Y={GlassAlignMark2ScanMm:F3} · " +
                $"READY Y={ReadyScanMm:F3} · 티칭매핑={HasReadyMapping}",
                LogLevel.Info);

            _machine.SetSystemStatus(MachineState.Running);
            _logAction?.Invoke(T("Log_Start"), LogLevel.Success);

            _cts = new CancellationTokenSource();
            var startTime = DateTime.Now;
            bool success = false;
            int cycle = 0;

            try
            {
                // ── 연속 운전 루프 — IsContinuousMode(토글)를 매 사이클 실시간 확인해 반복 ──
                do
                {
                cycle++;
                startTime = DateTime.Now;

                // 스텝을 <b>먼저</b> 만든다 — 화면이 시작 신호를 받고 스텝 구성을 보고
                // 애니메이션 기준 번호를 잡기 때문이다. 순서가 반대면 <b>지난 사이클의 구성</b>을
                // 보게 되고, 정렬 사용 여부를 바꾼 직후 기준 번호가 전부 어긋나 글라스가
                // 통째로 안 움직였다(2026-08-26).
                BuildSteps();
                AutoPrintStarted?.Invoke();
                int total = Steps.Count;

                LogCycleParameters(cycle, total);

                for (int i = 0; i < Steps.Count; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();

                    var step = Steps[i];
                    bool stepCompleted = false;

                    // 알람 일시정지로 step 이 중단되면 IsPaused 가 풀린 후 같은 step 을 재시도
                    while (!stepCompleted)
                    {
                        // OCE 대신 폴링으로 IsPaused/CTS 를 감지 — UI 스레드 부담 최소화
                        if (IsPaused)
                        {
                            CurrentStepName = $"[{step.Number}/{total}] {step.Name}  (PAUSED)";
                            while (IsPaused && !_cts.Token.IsCancellationRequested)
                                await Task.Delay(100);
                        }
                        _cts.Token.ThrowIfCancellationRequested();   // STOP → 외부 catch

                        CurrentStepName = $"[{step.Number}/{total}] {step.Name}";
                        CurrentStepNumber = step.Number;   // 재진입 View 애니메이션 복원용
                        IsAligning = step.NameKey.StartsWith("Step_GlassAlign_", StringComparison.Ordinal);
                        ProcessProgress = (double)i / total * 100;
                        AutoPrintStepChanged?.Invoke(step.Number);

                        step.Status  = StepStatus.Running;
                        step.Elapsed = "-";

                        _stepCts?.Dispose();
                        _stepCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            await SequenceStepLogger.RunAsync(
                                step.Number, step.NameKey, step.Action,
                                "AutoPrint", _stepCts.Token, _logAction!);   // 생성자가 null 아닌 값을 받는다 — 위의 ?.Invoke 때문에 컴파일러만 null 로 본다
                            sw.Stop();
                            step.Elapsed = $"{sw.Elapsed.TotalSeconds:F1}s";
                            step.Status  = StepStatus.Done;
                            stepCompleted = true;
                        }
                        catch (OperationCanceledException)
                        {
                            // 메인 CTS 가 취소된 경우(STOP) 는 외부 catch 로 위임,
                            // 그 외(=_stepCts 만 취소)는 알람 일시정지 → 재개 후 같은 step 재시도
                            _cts.Token.ThrowIfCancellationRequested();
                            step.Status = StepStatus.Aborted;
                            _logAction?.Invoke(T("Log_AutoPrintStepAborted", step.Number), LogLevel.Warning);
                        }
                    }
                }

                // ── 한 사이클 완료 ──
                ProcessProgress = 100;
                IsAligning = false;
                TotalCount++;
                if (TotalCount >= 1000) TotalCount = 0;
                TactTime = Math.Round((DateTime.Now - startTime).TotalSeconds, 1);
                CurrentStepName = IsContinuousMode ? $"CYCLE {cycle} DONE  ·  TOTAL {TotalCount}" : "COMPLETED";
                _logAction?.Invoke(T("Log_AutoPrintCompleted", TactTime), LogLevel.Success);

                // 연속 토글이 켜져 있으면 다음 사이클 전 짧은 대기(취소 감지 포함)
                if (IsContinuousMode && !_cts.Token.IsCancellationRequested)
                    await Task.Delay(500, _cts.Token);
                }
                while (IsContinuousMode && !_cts.Token.IsCancellationRequested);

                CurrentStepName = "COMPLETED";
                _machine.SetSystemStatus(MachineState.Standby);
                success = true;
                outcome = "완료";
            }
            catch (OperationCanceledException)
            {
                // 어느 단계에서 멈췄는지를 결과 줄에 남긴다 — 아래에서 표시를 덮어쓰기 전에 잡는다.
                outcome = (_resettingForInit ? "초기화로 중단" : "중단(STOP)") + $" @ {CurrentStepName}";
                MarkRunningStepAs(StepStatus.Aborted);
                CurrentStepName = "ABORTED";
                _machine.SetSystemStatus(MachineState.Standby);
            }
            catch (TimeoutException ex)
            {
                outcome = $"타임아웃 @ {CurrentStepName} — {ExceptionText.Summary(ex)}";
                MarkRunningStepAs(StepStatus.Failed);
                IsError = true;
                CurrentStepName = "TIMEOUT";
                _machine.SetSystemStatus(MachineState.Alarm);
                _logAction?.Invoke(T("Log_AutoPrintTimeoutMsg", ex.Message), LogLevel.Error);
                LoggerService.WriteException("[RUN] AutoPrint 타임아웃", ex);
                _raiseAlarm?.Invoke("SEQ-MOTION-TIMEOUT");
            }
            catch (Exception ex)
            {
                outcome = $"실패 @ {CurrentStepName} — {ExceptionText.Summary(ex)}";
                MarkRunningStepAs(StepStatus.Failed);
                IsError = true;
                CurrentStepName = "ERROR";
                _machine.SetSystemStatus(MachineState.Alarm);
                _logAction?.Invoke(T("Log_AutoPrintFailureMsg", ex.Message), LogLevel.Error);
                LoggerService.WriteException("[RUN] AutoPrint 실패", ex);
                _raiseAlarm?.Invoke("SEQ-AUTO-PRINT-FAIL");
            }
            finally
            {
                // ── 운전 기록 끝 ── 번호를 지우기 전에 남긴다(이 줄까지 같은 번호로 묶이게).
                _logAction?.Invoke(
                    $"[RUN] ■ {runId} AutoPrint {outcome} · 사이클 {cycle} · " +
                    $"총 {(DateTime.Now - runStart).TotalSeconds:F1}s · 마지막 택트 {TactTime:F1}s",
                    success ? LogLevel.Info : LogLevel.Warning);
                RunContext.End(runId);

                IsRunning = false;
                IsPaused  = false;     // 다음 런을 위해 게이트 해제
                _pausedByAlarm = false;
                CurrentStepNumber = 0;
                IsVacuumOn = _machine.IsGlassDetected();
                _stepCts?.Dispose();
                _stepCts = null;
                _cts?.Dispose();
                _cts = null;

                // 초기화 요청으로 취소된 경우, ABORTED 표시 대신 IDLE 초기상태로 정리.
                if (_resettingForInit)        ApplyInitReset();
                else if (success)             AutoPrintCompleted?.Invoke();
                else                          AutoPrintAborted?.Invoke();
            }
        }

        /// <summary>
        /// 초기화(INITIALIZE) 수행 시 호출 — 진행/일시정지 중이던 오토런을 완전히 중단하고
        /// 대시보드를 초기 상태(IDLE·진행률 0·카운트 0)로 되돌린다.
        /// STOP 은 일시정지(IsRunning 유지)이므로, 오토런을 멈춘 채 초기화하면 백그라운드 런과
        /// 화면 상태가 남는다. 초기화와 함께 오토런도 초기화해 정합성을 맞춘다.
        /// </summary>
        public void ResetForInitialize()
        {
            _resettingForInit = true;
            IsContinuousMode  = false;   // 연속 토글 OFF(반복 중단)
            IsPaused          = false;   // 일시정지 게이트 해제 → 루프가 취소를 감지
            _pausedByAlarm    = false;   // 알람으로 멈춘 런도 초기화로 확실히 끝낸다
            _stepCts?.Cancel();
            _cts?.Cancel();

            // 진행 중 런이 없으면 즉시 정리(런이 있으면 런의 finally 에서 ApplyInitReset 실행).
            if (!IsRunning) ApplyInitReset();
        }

        private void ApplyInitReset()
        {
            IsError         = false;
            ProcessProgress = 0;
            IsAligning      = false;
            TactTime        = 0;
            TotalCount      = 0;
            CurrentStepName = "IDLE";
            BuildSteps();                 // 스텝 상태(Done/Running/Aborted 표시) 리셋
            AutoPrintAborted?.Invoke();   // View 애니메이션도 초기 위치로 복귀
            _resettingForInit = false;
        }

        /// <summary>
        /// 가동 전 사전 조건 (디버그/릴리즈 공통):
        /// 미해제 알람 없음, 전체 축 원점복귀 완료(INITIAL 시퀀스 수행), 전체 축 서보 ON.
        /// </summary>
        private bool CheckPrerequisites()
        {
            var allAxes = _machine.Motion?.GetAllStatus();
            if (allAxes == null || allAxes.Count == 0)
            {
                _logAction?.Invoke(T("Log_AxisInfoMissing"), LogLevel.Error);
                return false;
            }

            // 사용자 요청(2026-07): 오토런 사전 체크는 '초기화(원점복귀) 완료' 하나만 유지.
            // 미해제 알람·서보ON·EMO·도어·압력스위치 체크는 제외.
            var notHomed = allAxes.Where(ax => !ax.IsHomeDone)
                                  .Select(ax => ax.AxisNo).ToList();
            if (notHomed.Count > 0)
            {
                string msg = T("Log_PrereqNotHomed", string.Join(", ", notHomed));
                _logAction?.Invoke(msg.Replace("\n\n", " — "), LogLevel.Error);
                Dialogs.Show(msg, T("Log_PrereqDialogTitle"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return false;
            }

            // Print Run 인데 올릴 데이터가 없으면 여기서 멈춘다. 그냥 돌면 모션만 돈 것을
            // 인쇄한 것으로 오해한다 — 잉크가 안 나간 줄 모르고 다음 공정으로 넘어간다.
            string? blocked = _getPrintRun?.Invoke().Blocked;
            if (blocked != null)
            {
                _logAction?.Invoke("[SEQ] AUTO PRINT — 중단 (" + blocked.Replace("\n\n", " — ") + ")",
                                   LogLevel.Error);
                Dialogs.Show(blocked, "AUTO PRINT",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return false;
            }

            return true;
        }

        // 오토런 전 체크는 초기화(원점복귀) 완료만 확인.
        // 기존 EMO/도어/압력스위치/알람/서보 체크는 사용자 요청으로 제외됨.
        private bool CheckSafetyBeforeStart()
        {
            return CheckPrerequisites();
        }

        public void UpdateSensorStatus()
        {
            if (_machine == null) return;

            IsGlassDetected = _machine.IsGlassDetected();
            IsDoorLocked = _machine.IsDoorLocked();
            IsEmoActive = _machine.IsEmoActive();

            // (SwathCount 는 BuildSteps 에서 1회 확정 — 100ms 폴링 제거)

            // HMI 표기는 X/Y/Z/Q 인데 모션 드라이버는 회전축을 "T" 로 식별
            if (_machine.Motion != null)
            {
                UpdateMotorPositions();
                UpdateMotorReadyState();
            }

            // (운전 중 EMO 처리는 이 타이머가 아니라 _emoWatch 가 한다 — 화면 스레드가 막혀도 취소가 늦지 않게)

            // ── 온도 알람 (2호기 X008/X009) — rising-edge 에서 1회만 발생 ──
            // 1호기는 미배선이라 항상 false → 아무 것도 하지 않음(동일 코드로 무해).
            IsTempHighAlarm = _machine.IsTempHighAlarm();
            IsTempLowAlarm  = _machine.IsTempLowAlarm();

            if (IsTempHighAlarm && !_tempHighPrev)
            {
                _machine.SetSystemStatus(MachineState.Alarm);
                _onAlarmChanged?.Invoke(true);
                _logAction?.Invoke(T("Log_TempHighAlarm"), LogLevel.Error);
                _raiseAlarm?.Invoke("SNS-TEMP-HIGH");
            }
            _tempHighPrev = IsTempHighAlarm;

            if (IsTempLowAlarm && !_tempLowPrev)
            {
                _machine.SetSystemStatus(MachineState.Alarm);
                _onAlarmChanged?.Invoke(true);
                _logAction?.Invoke(T("Log_TempLowAlarm"), LogLevel.Error);
                _raiseAlarm?.Invoke("SNS-TEMP-LOW");
            }
            _tempLowPrev = IsTempLowAlarm;
        }

        /// <summary>
        /// MOTOR POSITION 패널 갱신 — 설정된 축을 최초 1회 구성한 뒤 매 폴링마다 위치만 갱신.
        /// 축 목록이 MotionAxisList(설정) 기준이라 3축/6축을 코드 변경 없이 표시한다.
        /// </summary>
        private void UpdateMotorPositions()
        {
            var motion = _machine?.Motion;
            if (motion == null) return;

            if (!_motorPosBuilt)
            {
                var axes = _machine?.Config?.MotionAxisList;
                if (axes != null && axes.Count > 0)
                {
                    foreach (var a in axes)
                    {
                        if (string.IsNullOrEmpty(a.AxisNo)) continue;
                        var vm = new MotorPositionVm(a.AxisNo);
                        _motorPosMap[a.AxisNo] = vm;
                        MotorPositions.Add(vm);
                    }
                    _motorPosBuilt = true;
                }
            }

            foreach (var kv in _motorPosMap)
                kv.Value.Position = motion.GetActualPosition(kv.Key);
        }

        /// <summary>
        /// 드라이브(서보) 준비 표시등 상태 갱신.
        /// 🔴 Fault      : 연결됐지만 폴트(ServoFault|CtlrFault)인 축이 있음 → 초기화 금지.
        /// 🟡 Connecting : 연결 전 / 상태 미수신 → 대기.
        /// 🟢 Ready      : 연결 OK + 모든 축 폴트 없음 → 초기화 가능.
        /// (냉부팅 직후 Y드라이브가 ServoFault 로 올라오는 구간을 작업자에게 보여주기 위함.)
        /// </summary>
        private void UpdateMotorReadyState()
        {
            var motion = _machine?.Motion;
            if (motion == null || !motion.IsConnected)
            {
                MotorReadyState  = "Connecting";
                MotorReadyText   = "연결 대기중";
                MotorReadyDetail = "드라이브 연결 대기중";
                return;
            }

            var all = motion.GetAllStatus();
            if (all == null || all.Count == 0)
            {
                MotorReadyState  = "Connecting";
                MotorReadyText   = "연결 대기중";
                MotorReadyDetail = "드라이브 상태 수신 대기중";
                return;
            }

            var faulted = all.Where(s => s.IsAlarm).Select(s => s.AxisNo).ToArray();
            if (faulted.Length > 0)
            {
                MotorReadyState  = "Fault";
                MotorReadyText   = "드라이브 폴트";
                MotorReadyDetail = $"드라이브 폴트({string.Join(",", faulted)}) — 폴트 정리 후 초기화";
            }
            else
            {
                MotorReadyState  = "Ready";
                MotorReadyText   = "초기화 가능";
                MotorReadyDetail = "드라이브 폴트 없음 — 초기화 가능";
            }
        }

    }

    /// <summary>MOTOR POSITION 패널 한 축의 표시 항목(축 라벨 + 현재 위치).</summary>
    public sealed class MotorPositionVm : IJPSystem.Platform.Domain.Common.ViewModelBase
    {
        public string Label { get; }
        public MotorPositionVm(string label) => Label = label;

        private double _position;
        public double Position { get => _position; set => SetProperty(ref _position, value); }
    }

}