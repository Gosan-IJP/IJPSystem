using IJPSystem.Drivers.Motion;
using IJPSystem.Machines.Pulse;
using IJPSystem.Platform.Application.Motion;
using IJPSystem.Platform.Domain;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.IO;
using IJPSystem.Platform.Domain.Models.Log;
using IJPSystem.Platform.Domain.Models.Motion;
using IJPSystem.Platform.Domain.Models.Vision;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Repositories;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using IJPSystem.Platform.Infrastructure.Print;
using IJPSystem.Platform.HMI.Common;
using static IJPSystem.Platform.HMI.Common.Loc;
using IJPSystem.Platform.HMI.Views;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace IJPSystem.Platform.HMI.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        private readonly PulseController _controller;

        private DispatcherTimer _fastTimer;
        private DispatcherTimer _slowTimer;

        private MainDashboardViewModel _mainDashboardVM;
        // 상시 구동(항상 살아있는) 대시보드 VM — 드라이브 준비상태(MotorReadyState 등)는
        // _procTimer(100ms)로 상시 갱신되므로 다른 화면(INITIALIZE)에서도 그대로 바인딩해 쓴다.
        public MainDashboardViewModel DashboardVM => _mainDashboardVM;
        private PatternPrintViewModel? _patternPrintVM;
        private MotorControlViewModel? _motorControlVM;
        public ObservableCollection<AxisViewModel> SharedAxisList { get; } = new();

        /// <summary>자동 운전·시퀀스·포인트 이동 버튼이 같이 쓰는 모션(화면을 모른다).</summary>
        public MotionService Motion { get; }
        private LogWindowView? _logWindowView;

        // Meteor 헤드(PCC) 연결 모니터 — 읽기 전용 attach. 네이티브 DLL 없으면 스스로 비활성(개발PC 안전).
        // 헤드 상태를 어디서 읽을지는 설정이 정한다. 실물이 실패해도 가상으로
        // 떨어지지 않는다 — 안 붙은 헤드가 초록불로 보이는 것이 가장 위험하다.
        private readonly IMeteorStatusSource? _headMonitor = CreateHeadSource();

        private static IMeteorStatusSource? CreateHeadSource()
        {
            string mode = AppSettingsService.Current?.DriverMode?.Head?.Trim() ?? "None";

            if (string.Equals(mode, "Meteor",  StringComparison.OrdinalIgnoreCase)) return new MeteorStatusMonitor();
            if (string.Equals(mode, "Virtual", StringComparison.OrdinalIgnoreCase)) return new VirtualMeteorStatusMonitor();
            return null;   // None — 폴링 자체를 하지 않는다
        }

        /// <summary>PCC-E 화면이 상황을 바꿔 볼 수 있도록 노출한다(가상일 때만 의미가 있다).</summary>
        public IMeteorStatusSource? HeadSource => _headMonitor;

        // ── 인쇄 데이터 적재 ──────────────────────────────────────────────
        //
        // ★두 화면이 <b>같은 하나</b>를 본다. 예전에는 패턴 인쇄 화면이 자기 것을 들고 있었는데,
        //   엔진 버퍼는 프로세스에 하나뿐이라 "어디에 올라가 있는가" 가 화면마다 다르면 안 된다.
        //   게다가 패턴 인쇄 화면은 처음 들어갈 때 만들어져서, 오토런만 누르면 그 화면이
        //   존재하지도 않았다 — 오토런이 무엇을 찍을지 알 길이 없었다.
        private readonly Lazy<PrintJobController> _printJob;

        /// <summary>지금 엔진에 무엇이 올라가 있는가. 패턴 인쇄 화면과 오토런이 같이 본다.</summary>
        public PrintJobController PrintJob => _printJob.Value;

        /// <summary>
        /// 인쇄 명령을 낼 상대. 실물(Meteor)이면 엔진으로 나가고, 가상이면 로그로만 남는다.
        /// <b>헤드가 없는 구성(None)에서만 null</b> 이고, 그때는 시퀀스가 인쇄 단계를 만들지 않는다.
        /// </summary>
        public IJPSystem.Platform.Domain.Models.Printing.IPrintJobCommands? PrintCommands { get; }

        private static string HeadMode() =>
            AppSettingsService.Current?.DriverMode?.Head?.Trim() ?? "";

        private static bool IsMeteorHead() =>
            string.Equals(HeadMode(), "Meteor", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 가상 헤드 구성인가 — <b>일부러 고른</b> 것이라 인쇄 순서를 끝까지 돌려 볼 수 있다.
        ///
        /// <para>실물이 실패해서 여기로 떨어지는 일은 없다. 그건 안 올라간 데이터를 READY 로
        /// 보이게 만드는 쪽이라 훨씬 위험하다 — 설정이 Virtual 일 때만 참이다.</para>
        /// </summary>
        private static bool IsVirtualHead() =>
            string.Equals(HeadMode(), "Virtual", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// RJet(UData) 헤드 구성인가.
        ///
        /// <para>★<b>Meteor 와 같이 쓸 수 없다.</b> RJetDLL 은 x64 전용이고 이 앱은 Meteor
        /// 때문에 x86 이다 — 그래서 이 모드를 고르면 <c>RjetSession</c> 이 열기를 거부하고
        /// 그 사정을 화면에 적는다(x64 로 빌드해야 한다는 것까지). 사정은
        /// <c>lib\Rjet\x64\README.md</c> 에 있다.</para>
        /// </summary>
        private static bool IsRjetHead() =>
            string.Equals(HeadMode(), "Rjet", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 상태 표시줄에 쓸 운전 모드 — <b>무엇으로</b> Print Run 인지까지 말한다.
        ///
        /// <para>"Print Run 이냐" 만으로는 부족하다. 실기에서 Head 를 Virtual 로 잘못 둔 채
        /// "찍은 줄 알았는데 안 찍힘" 이 나는 것을 막는 것은 이 괄호뿐이다.</para>
        /// </summary>
        public string RunModeText => RecipeVM.ActiveIsPrintRun
            ? RecipeVM.ActiveRunModeText + (IsMeteorHead() ? " (실물)" : " (가상)")
            : RecipeVM.ActiveRunModeText;

        /// <summary>잉크가 나가지 않는 운전인가 — Dry Run 이거나 가상 헤드다. 표시 색이 이 값으로 갈린다.</summary>
        public bool IsSimulatedRun => RecipeVM.ActiveIsDryRun || !IsMeteorHead();

        private void RaiseRunModeText()
        {
            OnPropertyChanged(nameof(RunModeText));
            OnPropertyChanged(nameof(IsSimulatedRun));
        }

        /// <summary>
        /// 이번 운전의 인쇄 설정을 만든다 — 오토런과 패턴 인쇄가 <b>같은 판정</b>을 쓴다.
        ///
        /// <para><b>Dry Run</b>: 명령 상대를 넘기지 않는다. 모션은 그대로 돌고 Meteor 단계는
        /// 목록에 생기지도 않는다. 프린팅수는 레시피에서 사람이 정한 값을 쓴다.</para>
        ///
        /// <para><b>Print Run</b>: 올라간 인쇄 데이터가 있어야 한다. 없으면
        /// <paramref name="blockedReason"/> 에 이유를 담아 돌려준다 — 그냥 돌면 모션만 돈 것을
        /// 인쇄한 것으로 오해하게 되고, 그것이 어제 하루 종일 잡은 사고의 형태다.</para>
        /// </summary>
        /// <summary>
        /// 메인화면 START 옆에 띄울 인쇄 데이터 한 줄.
        ///
        /// <para>Dry Run 에서는 "잉크가 안 나간다" 를 말해 주는 것이 더 중요하고, Print Run 에서는
        /// "무엇이 올라가 있는가" 가 중요하다. 올라가 있으면 버퍼 번호까지 적어 엔진 로그와
        /// 대조되게 한다.</para>
        /// </summary>
        private PrintDataInfo DescribePrintData()
        {
            if (RecipeVM.ActiveIsDryRun)
                return new PrintDataInfo("Dry Run", "모션만 동작 — 잉크가 나가지 않습니다");

            var job = PrintJob.CurrentJob;
            if (!PrintJob.HasPrintableBuffer || job == null)
                return new PrintDataInfo("인쇄 데이터 없음",
                                         "패턴 인쇄 화면에서 [Load Print data] 를 먼저 하세요",
                                         Blocked: true);

            string name = System.IO.Path.GetFileName(
                job.Folder.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            string at = PrintJob.LoadedAt is DateTime t ? $" · {t:HH:mm:ss} 적재" : "";

            // 가상이면 제목에서 바로 드러나야 한다 — 상세를 읽어야 아는 것으로는 늦다.
            string title  = IsMeteorHead() ? name : $"[가상] {name}";
            string buffer = IsMeteorHead() ? $" · 버퍼 #{PrintJob.BufferId}" : " · 명령만 로그에 남습니다";

            var (start, end, rangeWarn) = DescribeScanRange(job.Para.HeightMm);

            return new PrintDataInfo(
                Title:     title,
                Detail:    $"{job.Steps}스텝 × {job.Nozzles}노즐{buffer}{at}",
                Blocked:   false,
                Start:     start,
                End:       end,
                RangeWarn: rangeWarn,
                Width:     job.SourceWidthMm > 0
                               ? $"{job.SourceWidthMm:0.#} mm  (헤드 {job.Para.WidthMm:0.#} mm)"
                               : $"{job.Para.WidthMm:0.#} mm",
                Swath:     job.PassCount > 1
                               ? $"{job.SwathCount} 회 × 패스 {job.PassCount}"
                               : $"{job.SwathCount} 회",
                SwathWarn: false);
        }

        /// <summary>
        /// 운전 한 번의 조건을 로그 몇 줄로 — <c>[RUN] ▶</c> 아래에 붙는다.
        ///
        /// <para><b>무엇을 남기나</b>: 불량 신고가 왔을 때 "그때 무엇으로 찍었나" 를 다시 세우는 데
        /// 필요한 것 전부 — 레시피, 운전 모드, 올린 인쇄 데이터와 그 노즐 배치, 헤드 사양, 사용 노즐,
        /// PCC 가 읽는 cfg 의 파형·해상도, 메니스커스.</para>
        ///
        /// <para><b>레시피의 프린팅수·스와스간격을 쓰지 않는 이유</b>: Print Run 에서는 인쇄 데이터가
        /// 스와스와 이동량을 정한다(<see cref="BuildPrintRunOptions"/>). 레시피 값을 적으면 실제로 쓰이지
        /// 않은 숫자가 로그에 남아 분석을 틀리게 이끈다.</para>
        ///
        /// <para>값 하나를 못 읽어도 나머지는 남긴다 — 진단 줄이 운전을 막으면 안 된다.</para>
        /// </summary>
        public IEnumerable<string> DescribeRunContext()
        {
            var lines = new List<string>();

            void Try(Func<string> make)
            {
                try { lines.Add(make()); }
                catch (Exception ex) { lines.Add($"(수집 실패: {ExceptionText.Summary(ex)})"); }
            }

            Try(() =>
                $"레시피 '{RecipeVM.ActiveRecipeName}' · {(RecipeVM.ActiveIsDryRun ? "Dry Run" : "Print Run")} · " +
                $"{(RecipeVM.ActivePrintDirection == 1 ? "양방향" : "단방향")} · " +
                $"자동정렬 {(RecipeVM.ActiveAutoAlign != 0 ? "ON" : "OFF")} · " +
                $"{IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current?.MachineNoText ?? "호기 미지정"} · " +
                $"{BuildInfo.Stamp}");

            Try(() =>
            {
                if (RecipeVM.ActiveIsDryRun)
                    return $"데이터 — (Dry Run: 레시피 프린팅수 {RecipeVM.ActiveSwath} · 스와스간격 {RecipeVM.ActiveSwathPitchMm:F3}mm)";

                var job = PrintJob.CurrentJob;
                if (job == null) return "데이터 — 올라간 인쇄 데이터 없음";

                double pitch = EffectivePitchUm(job.Pattern);
                return $"데이터 — {job.Folder} · {job.Source} · 노즐 {job.Nozzles} · 실효 {pitch:F2}µm · " +
                       $"스텝 {job.Steps}×{job.Pattern.ScanStepUm:F2}µm = {job.Steps * job.Pattern.ScanStepUm / 1000.0:F2}mm · " +
                       $"BPP {job.Para.BitsPerPixel} · 스와스 {job.SwathCount}×패스 {job.PassCount} " +
                       $"(스와스간격 {job.SwathPitchMm:F3}mm, 패스간격 {job.PassPitchMm:F4}mm) · " +
                       $"방울 {job.DropCount:N0} · 버퍼 {PrintJob.BufferIds.Count}개 · 헤드 {(IsMeteorHead() ? "Meteor" : "가상")}";
            });

            Try(() =>
            {
                int used = Nozzle.NozzleControlGlobal.Instance.UsingNozzle.Count;
                return $"헤드 — 노즐 {IJPSystem.Platform.Infrastructure.Config.HeadSpec.Count} " +
                       $"({IJPSystem.Platform.Infrastructure.Config.HeadSpec.ChipCount}칩 × " +
                       $"{IJPSystem.Platform.Infrastructure.Config.HeadSpec.Rows}열) · 사용 노즐 {used}개";
            });

            Try(() =>
            {
                string configured = IJPSystem.Platform.Infrastructure.Config.HeadSpec.ResolveMeteorConfig(
                    IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current?.MeteorConfigPath) ?? "";
                string path = PathUtils.ResolveConfigPath(configured, AppConstants.MeteorConfigFile);
                var cfg = IJPSystem.Platform.Infrastructure.Print.Meteor.MeteorConfigFile.Load(path);
                if (!cfg.Exists) return $"cfg — 없음 ({path})";
                return $"cfg — {System.IO.Path.GetFileName(path)} · {cfg.HeadType} · {cfg.PccType} · " +
                       $"Xdpi {cfg.Xdpi} · BPP {cfg.BitsPerPixel} · 파형 idx {cfg.WaveformFileIdx}";
            });

            Try(() =>
            {
                var pp = _patternPrintVM;
                return pp == null
                    ? "메니스커스 — 패턴 인쇄 화면을 연 적이 없어 값 모름"
                    : $"메니스커스 — 현재 {pp.MeniscusCurrent:F0}Pa · 설정 {pp.MeniscusSetpoint:F0}Pa · {(pp.IsMeniscusOn ? "RUN" : "STOP")}";
            });

            return lines;
        }

        /// <summary>패턴의 실제 노즐 간격 — 이웃 컬럼 X 차의 최솟값. 컬럼이 하나면 0.</summary>
        private static double EffectivePitchUm(IJPSystem.Platform.Infrastructure.Print.PrintPattern p)
        {
            double min = double.MaxValue;
            for (int c = 1; c < p.Columns.Count; c++)
            {
                double d = p.Columns[c].XUm - p.Columns[c - 1].XUm;
                if (d > 1e-6 && d < min) min = d;
            }
            return min == double.MaxValue ? 0 : min;
        }

        /// <summary>인쇄가 어디서 시작해 어디서 끝나는가 — 종료는 <b>계산값</b>이다(시작 + 패턴 길이).</summary>
        private (string Start, string End, bool Warn) DescribeScanRange(double patternLenMm)
        {
            const string ScanAxis = "Y";
            double? originY = _pointAxisMm?.Invoke(
                Application.Sequences.PointNames.PrintOrigin, ScanAxis);
            double? endY = _pointAxisMm?.Invoke(
                Application.Sequences.PointNames.PrintEnd, ScanAxis);

            if (originY == null || endY == null || Math.Abs(endY.Value - originY.Value) < 0.001)
                return ("티칭 없음", $"길이 {patternLenMm:0.#} mm", true);

            double taught = Math.Abs(endY.Value - originY.Value);
            double stop   = originY.Value + Math.Sign(endY.Value - originY.Value) * patternLenMm;
            bool   over   = patternLenMm > taught + 0.001;

            return ($"Y {originY.Value:0.###} mm",
                    $"Y {stop:0.###} mm  (길이 {patternLenMm:0.#} mm)" +
                        (over ? $"  ★티칭 {taught:0.#} mm 초과" : ""),
                    over);
        }

        /// <param name="blockedReason">시작하면 안 되는 이유. 시작해도 되면 null.</param>
        public Application.Sequences.PrintRunOptions BuildPrintRunOptions(out string? blockedReason)
        {
            blockedReason = null;
            bool bidi = RecipeVM.ActivePrintDirection == 1;

            if (!RecipeVM.ActiveIsPrintRun)
            {
                // 드라이런 — 몇 번 왕복할지는 사람이 정한다(찍을 데이터가 없으니 정할 근거도 없다).
                return new Application.Sequences.PrintRunOptions
                {
                    SwathCount    = RecipeVM.ActiveSwath,
                    SwathPitchMm  = RecipeVM.ActiveSwathPitchMm,
                    Bidirectional = bidi,
                    Job           = null,
                };
            }

            // 헤드가 아예 없는 구성(None)에서만 막는다. 가상은 순서를 확인하러 일부러 고른
            // 것이므로 끝까지 돈다 — 대신 화면이 "(가상)" 이라고 말한다.
            if (PrintCommands == null)
            {
                blockedReason =
                    $"Print Run 인데 헤드가 없는 구성입니다 (DriverMode.Head=\"{HeadMode()}\").\n\n" +
                    "· 실제로 찍으려면 \"Meteor\" 로 두세요.\n" +
                    "· 인쇄 순서만 확인하시려면 \"Virtual\" 로 두면 명령이 로그에 남습니다.\n" +
                    "· 모션만 돌리시려면 레시피의 운전 모드를 Dry Run 으로 두세요.";
                return new Application.Sequences.PrintRunOptions();
            }

            if (!PrintJob.HasPrintableBuffer)
            {
                blockedReason =
                    "인쇄 데이터가 올라가 있지 않습니다 — 지금 Print Run 입니다.\n\n" +
                    "패턴 인쇄 화면에서 [Load Print data] 로 먼저 올리세요.\n" +
                    "(모션만 돌려 보시려면 레시피의 운전 모드를 Dry Run 으로 두세요)";
                return new Application.Sequences.PrintRunOptions();
            }

            var job = PrintJob.CurrentJob!;

            double travel = ScanTravelForPattern(job.Para.HeightMm, out blockedReason);
            if (blockedReason != null) return new Application.Sequences.PrintRunOptions();

            // ★스와스·패스·이동량은 <b>전부 데이터가 정한다</b>. 레시피의 프린팅수·스와스피치는
            //   Dry Run 전용이다 — Print Run 에서 사람이 정하면 그림과 어긋난 거리로 간다.
            var buffers = PrintJob.BufferIds;
            int need = Math.Max(1, job.SwathCount) * Math.Max(1, job.PassCount);
            if (buffers.Count < need)
            {
                blockedReason =
                    $"올라간 버퍼가 모자랍니다 — {need}장이 필요한데 {buffers.Count}개뿐입니다.\n\n" +
                    $"(스와스 {job.SwathCount} × 패스 {job.PassCount})\n" +
                    "패턴 인쇄 화면에서 [Load Print data] 로 다시 올리세요.";
                return new Application.Sequences.PrintRunOptions();
            }

            return new Application.Sequences.PrintRunOptions
            {
                SwathCount    = Math.Max(1, job.SwathCount),
                SwathPitchMm  = job.SwathPitchMm,
                PassCount     = Math.Max(1, job.PassCount),
                PassPitchMm   = job.PassPitchMm,
                Bidirectional = bidi,
                ScanTravelMm  = travel,
                Job           = PrintCommands,
                BufferIds     = buffers,
                WidthPx       = job.Nozzles,
                Plane         = 1,          // 단일 plane 구성
                JobId         = 1,
            };
        }

        /// <summary>티칭 표에서 축 좌표를 읽는다("Y AXIS"/"Y" 이름 차이를 흡수한다).</summary>
        private Func<string, string, double?>? _pointAxisMm;

        /// <summary>같은 조회를 다른 화면도 쓴다 — 패턴 생성 창이 인쇄 시작·종료를 적는다.</summary>
        public Func<string, string, double?>? PointAxisMm => _pointAxisMm;

        /// <summary>
        /// Print Run 에서 스캔축이 갈 거리[mm] — <b>패턴 길이가 정한다</b>. 부호가 방향이다.
        ///
        /// <para>끝점을 티칭값으로 두면 진실이 둘이 된다. 패턴을 바꾼 뒤 티칭이 낡아도 아무도
        /// 모르는 채 뒷부분이 안 찍히고, 화면은 정상으로 보인다 — 스와스가 조용히 잘리던 것과
        /// 같은 형태다. 그래서 거리는 데이터에서 뽑고, 티칭한 PRINT END 는 <b>여기까지는 가도
        /// 된다</b>는 한계선으로만 쓴다.</para>
        ///
        /// <para>방향은 여전히 티칭이 정한다 — Y 가 커지는 쪽인지 작아지는 쪽인지는 데이터가
        /// 알 수 없는 장비 사정이다.</para>
        /// </summary>
        private double ScanTravelForPattern(double patternLenMm, out string? blocked)
        {
            blocked = null;
            const string ScanAxis = "Y";

            double? originY = _pointAxisMm?.Invoke(
                Application.Sequences.PointNames.PrintOrigin, ScanAxis);
            double? endY = _pointAxisMm?.Invoke(
                Application.Sequences.PointNames.PrintEnd, ScanAxis);

            if (originY == null || endY == null)
            {
                blocked =
                    "PRINT ORIGIN / PRINT END 티칭값을 읽지 못했습니다.\n\n" +
                    "모터 티칭 화면에서 두 점을 잡고 레시피를 APPLY 하세요.\n" +
                    "(인쇄 거리는 패턴이 정하지만, 어느 방향으로 갈지는 티칭이 정합니다)";
                return 0;
            }

            double taught = endY.Value - originY.Value;
            if (Math.Abs(taught) < 0.001)
            {
                blocked =
                    "PRINT ORIGIN 과 PRINT END 의 Y 가 같습니다 — 인쇄 방향을 알 수 없습니다.\n\n" +
                    $"두 점 모두 Y={originY.Value:F3}mm 입니다. PRINT END 를 인쇄가 끝나는 쪽에 잡으세요.";
                return 0;
            }

            if (patternLenMm > Math.Abs(taught) + 0.001)
            {
                blocked =
                    $"패턴이 티칭된 주행 거리보다 깁니다.\n\n" +
                    $"· 패턴 길이       {patternLenMm:F1} mm\n" +
                    $"· 티칭 주행 거리  {Math.Abs(taught):F1} mm  " +
                    $"(Y {originY.Value:F1} → {endY.Value:F1})\n\n" +
                    $"이대로 돌리면 뒤쪽 {patternLenMm - Math.Abs(taught):F1}mm 가 찍히지 않습니다.\n" +
                    "PRINT END 를 더 멀리 잡거나, 패턴을 짧게 만드세요.";
                return 0;
            }

            return Math.Sign(taught) * patternLenMm;
        }


        private bool _hasActiveAlarm;
        public bool HasActiveAlarm
        {
            get => _hasActiveAlarm;
            set
            {
                _hasActiveAlarm = value;
                OnPropertyChanged(nameof(HasActiveAlarm));
                OnPropertyChanged(nameof(MachineStatusText));
            }
        }

        private bool _isStandby;
        public bool IsStandby
        {
            get => _isStandby;
            set
            {
                _isStandby = value;
                OnPropertyChanged(nameof(IsStandby));
                OnPropertyChanged(nameof(MachineStatusText));
            }
        }

        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                _isRunning = value;
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(MachineStatusText));
            }
        }

        // ── 시퀀스 "실제 실행 중" 상태 (전역, 일시정지/정지 상태는 false) ──
        // 화면 전환 차단에만 사용. SequenceVM/PnidVM 이 자체 상태 변화 시 SetSequenceRunning 호출.
        private bool _isSequenceRunning;
        public bool IsSequenceRunning
        {
            get => _isSequenceRunning;
            private set => SetProperty(ref _isSequenceRunning, value);
        }
        public void SetSequenceRunning(bool active) => IsSequenceRunning = active;

        // 모든 실행 경로를 통합 — Sequence/Pnid 화면(IsSequenceRunning) + 메인 대시보드 Auto Print(IsRunning, paused 아님)
        // MainWindow.Closing 의 운전 중 종료 차단 게이트에 사용
        public bool IsOperationRunning =>
            IsSequenceRunning ||
            (_mainDashboardVM?.IsRunning == true && _mainDashboardVM?.IsPaused != true);

        // ── StatusBar ─────────────────────────────────────────────────────────
        public string MachineStatusText => HasActiveAlarm ? "ALARM"
                                         : IsRunning     ? "RUNNING"
                                         : IsStandby     ? "STANDBY"
                                                         : "IDLE";

        private bool _ioConnected;
        public bool IOConnected
        {
            get => _ioConnected;
            private set => SetProperty(ref _ioConnected, value);
        }

        private bool _motionConnected;
        public bool MotionConnected
        {
            get => _motionConnected;
            private set => SetProperty(ref _motionConnected, value);
        }

        private bool _visionConnected;
        public bool VisionConnected
        {
            get => _visionConnected;
            private set => SetProperty(ref _visionConnected, value);
        }

        // ── 카메라별 링크 상태 ────────────────────────────────────────────
        // 9호기는 카메라마다 드라이버가 다르다(DWC=eBUS/JAI, GVC=Hikrobot/MVS).
        // 한쪽만 끊겨도 VISION 점 하나로는 어느 쪽인지 알 수 없어 따로 표시한다.
        // Present=false(미구성)면 회색 — HEAD 점과 같은 규칙.
        //
        // 아래 두 값은 VisionConfig 의 카메라 Name(하드웨어 식별자)과 맞춘 것이다.
        private const string DwcName = "DWC";
        private const string GvcName = "GVC";

        private bool _dwcPresent, _dwcConnected, _gvcPresent, _gvcConnected;

        public bool DwcPresent   { get => _dwcPresent;   private set => SetProperty(ref _dwcPresent, value); }
        public bool DwcConnected { get => _dwcConnected; private set => SetProperty(ref _dwcConnected, value); }
        public bool GvcPresent   { get => _gvcPresent;   private set => SetProperty(ref _gvcPresent, value); }
        public bool GvcConnected { get => _gvcConnected; private set => SetProperty(ref _gvcConnected, value); }

        // ── DMD(메니스커스 음압) 링크 상태 ─────────────────────────────────
        // 카메라 점과 같은 규칙 — 회색=설정에 없음(또는 아직 연결 전) / 빨강=끊김·무응답 / 초록=통신 중.
        //
        // ★초록은 "포트가 열렸다" 가 아니라 "읽기가 성공하고 있다" 여야 한다. DmdState.Connected 는
        //   COM 포트를 연 것만 뜻해서, DMD 가 대답하지 않아도 true 다(2026-09-17 현장:
        //   "연결은 되는데 읽지를 못한다"). 그 상태를 초록으로 띄우면 점이 거짓말을 한다.
        private bool _dmdPresent, _dmdConnected;
        private string _dmdStatusText = "DMD(음압) — 설정에 없음";

        public bool   DmdPresent    { get => _dmdPresent;    private set => SetProperty(ref _dmdPresent, value); }
        public bool   DmdConnected  { get => _dmdConnected;  private set => SetProperty(ref _dmdConnected, value); }
        public string DmdStatusText { get => _dmdStatusText; private set => SetProperty(ref _dmdStatusText, value); }

        /// <summary>
        /// 상태바 DMD 점 갱신. 연결은 기동 때 백그라운드로 시작하므로, 그 사이 잠깐은 설정에 있어도
        /// 회색이다(끊긴 것이 아니라 아직 붙는 중 — 빨강으로 띄우면 고장으로 읽힌다).
        /// </summary>
        private void UpdateDmdLink()
        {
            bool configured = PatternPrintViewModel.IsMeniscusConfigured(AppSettingsService.Current);
            var st = _patternPrintVM?.MeniscusState;

            if (!configured)
            {
                DmdPresent = DmdConnected = false;
                DmdStatusText = "DMD(음압) — 설정에 없음 (AppConfig DriverMode.Meniscus)";
                return;
            }
            if (st == null)
            {
                // 기동 때 연결을 시작하므로 여기 머무는 것은 잠깐(백그라운드 연결 중)이거나,
                // 기동 준비가 실패한 경우뿐이다 — 후자는 [MENISCUS] 로그에 사유가 있다.
                DmdPresent = DmdConnected = false;
                DmdStatusText = "DMD(음압) — 연결 준비 중 (계속 회색이면 [MENISCUS] 로그 확인)";
                return;
            }

            DmdPresent = true;

            // ★장비 에러(52번=1)도 점을 끈다. 통신은 멀쩡한데 장비가 압력을 못 만든 상태라
            //   초록으로 두면 "압력이 걸려 있다"로 읽힌다 — 그 상태로 다음 단계에 가면 안 된다.
            //   해제는 [Set Value] 재전송이므로 문구로 알려 준다.
            DmdConnected = st.Connected && !st.HasError && !st.DeviceAlarm;
            DmdStatusText =
                DmdConnected     ? $"DMD(음압) 통신 중 — {st.Pressure:F3} kPa · {(st.Running ? "RUN" : "STOP")}"
              : !st.Connected    ? $"DMD(음압) 연결 안 됨 — {st.ErrorMessage}"
              : st.DeviceAlarm   ? $"DMD(음압) 장비 에러 — 목표압력 미도달로 운전이 멈췄습니다. "
                                 + $"[Set Value] 를 다시 누르면 해제됩니다 (현재 {st.Pressure:F3} kPa)"
              :                    $"DMD(음압) 응답 없음 — {st.ErrorMessage}";
        }

        // ── 헤드(Meteor PCC) 연결 상태 ─────────────────────────────────────
        // 상태바 4번째 점(HEAD). MeteorSpit 배선 전엔 데이터 소스가 없어 회색(미연결).
        // 배선 후 SetHeadConnection()으로 PCC 부착 상태를 반영하면 초록으로 켜진다.
        private bool _headConnected;
        public bool HeadConnected
        {
            get => _headConnected;
            private set => SetProperty(ref _headConnected, value);
        }

        private string _headStatusText = "헤드(Meteor) 미연결 — 발사(Spit) 연동 전";
        public string HeadStatusText
        {
            get => _headStatusText;
            private set => SetProperty(ref _headStatusText, value);
        }

        private MeteorHeadStatus? _lastHeadStatus;
        /// <summary>마지막 폴링 결과 원본. PCC-E 화면이 자세한 값을 보려고 쓴다 —
        /// 화면이 따로 폴링하면 프린터 점유를 두 곳에서 잡게 된다(한 프로세스만 소유 가능).</summary>
        public MeteorHeadStatus? LastHeadStatus
        {
            get => _lastHeadStatus;
            private set => SetProperty(ref _lastHeadStatus, value);
        }

        /// <summary>MeteorSpit 배선 시 호출 — PCC 부착 상태를 상태바 HEAD 점/툴팁에 반영.</summary>
        public void SetHeadConnection(bool connected, string status, MeteorHeadStatus? snapshot = null)
        {
            HeadConnected  = connected;
            HeadStatusText = status;
            if (snapshot != null) LastHeadStatus = snapshot;
        }

        private string _lastLogMessage = "System Ready...";
        public string LastLogMessage
        {
            get => _lastLogMessage;
            private set => SetProperty(ref _lastLogMessage, value);
        }

        private UserRole _currentUserRole = UserRole.Engineer;
        public UserRole CurrentUserRole
        {
            get => _currentUserRole;
            set
            {
                SetProperty(ref _currentUserRole, value);
                SessionUser.Role = value.ToString();   // 레시피·알람·IO 로그가 "누가" 를 읽는 자리
                OnPropertyChanged(nameof(UserStatusText));
                OnPropertyChanged(nameof(IsEngineerMode)); // 누락 수정
                OnPropertyChanged(nameof(IsAdminMode));
                OnPropertyChanged(nameof(LoginButtonText));
                (ExitCommand as RelayCommand)?.RaiseCanExecuteChanged(); // 권한 게이트 재평가
                LogVM.CanClearAll = value == UserRole.Admin;             // 로그 창이 떠 있는 채로 권한이 바뀌어도
            }
        }

        public string LoginButtonText =>
            CurrentUserRole == UserRole.Operator ? "LOGIN" : "LOGOUT";

        private object? _currentView;
        public object? CurrentView
        {
            get => _currentView;
            set
            {
                if (ReferenceEquals(_currentView, value)) return;
                // 초기화 화면을 벗어나면 진행 중인 초기화 시퀀스를 중단 —
                // 백그라운드로 계속 대기하다 자동 진행(READY 이동 등)되는 것을 방지.
                if (_currentView is InitializeView oldInit &&
                    oldInit.DataContext is InitializeViewModel oldInitVm)
                    oldInitVm.Abort();
                // 화면 전환 시 이전 ViewModel 의 Timer/이벤트 정리 (메모리 누수 방지)
                // RecipeVM 등 재사용 객체는 IDisposable 미구현이므로 자동으로 건너뜀
                (_currentView as IDisposable)?.Dispose();
                SetProperty(ref _currentView, value);
            }
        }

        private string _currentRecipeName = "Default";
        public string CurrentRecipeName
        {
            get => _currentRecipeName;
            set => SetProperty(ref _currentRecipeName, value);
        }

        private string _selectedMenu = "MAIN";
        public string SelectedMenu
        {
            get => _selectedMenu;
            set
            {
                if (SetProperty(ref _selectedMenu, value))
                {
                    // 서브메뉴가 없는 화면(알람이력)에서는 우측 서브메뉴 영역 자체를 숨김
                    OnPropertyChanged(nameof(IsSubMenuVisible));
                    OnPropertyChanged(nameof(SubMenuColumnWidth));
                }
            }
        }

        // 알람이력 화면은 서브메뉴 버튼이 없으므로 우측 패널/컬럼을 접는다
        public bool IsSubMenuVisible => _selectedMenu != "ALARM";
        public System.Windows.GridLength SubMenuColumnWidth
            => _selectedMenu == "ALARM" ? new System.Windows.GridLength(0) : new System.Windows.GridLength(220);

        private string _selectedSubMenu = "";
        public string SelectedSubMenu
        {
            get => _selectedSubMenu;
            set => SetProperty(ref _selectedSubMenu, value);
        }

        private AlarmViewModel _alarmVM;
        public AlarmViewModel AlarmVM => _alarmVM;

        public LogViewModel LogVM { get; } = new LogViewModel();

        public string UserStatusText => $"USER: {CurrentUserRole.ToString().ToUpper()}";
        public bool IsEngineerMode =>
            CurrentUserRole == UserRole.Engineer ||
            CurrentUserRole == UserRole.Admin;

        /// <summary>
        /// 관리자만. <see cref="IsEngineerMode"/> 보다 한 칸 위다 — <b>장비를 실제로 움직이거나
        /// 쓰기를 내보내는</b> 진단에 쓴다(예: DMD 자가진단은 RUN 을 걸었다 끈다).
        /// </summary>
        public bool IsAdminMode => CurrentUserRole == UserRole.Admin;

        private string[] _languages = { "KO", "EN", "JP" };
        private int _langIndex = 0;          // 초기 언어 = KO

        private string _currentLanguage = "KO";
        public string CurrentLanguage
        {
            get => _currentLanguage;
            set
            {
                if (SetProperty(ref _currentLanguage, value))
                {
                    if (RecipeVM != null)
                        RecipeVM.CurrentLanguage = value;
                    OnPropertyChanged(nameof(UserStatusText));
                }
            }
        }

        // 모터/비전 서브메뉴 펼침 상태는 없앴다 — 유지보수 메뉴가 평면이 되어 접을 것이 없다.

        private bool _isPrintSubMenuVisible;
        public bool IsPrintSubMenuVisible
        {
            get => _isPrintSubMenuVisible;
            set => SetProperty(ref _isPrintSubMenuVisible, value);
        }

        private string _machineTitle = string.Empty;
        public string MachineTitle
        {
            get => _machineTitle;
            set => SetProperty(ref _machineTitle, value);
        }

        public RecipeViewModel RecipeVM { get; }
        public string DisplayMachineName => _controller?.GetMachine()?.MachineName ?? "UNKNOWN DEVICE";
        public string SystemTime => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        public ObservableCollection<IOViewModel> dgInputList { get; } = new();
        public ObservableCollection<IOViewModel> dgOutputList { get; } = new();
        public ObservableCollection<IOViewModel> agInputList { get; } = new();
        public ObservableCollection<IOViewModel> agOutputList { get; } = new();
        public ObservableCollection<LogModel> SystemLogs { get; } = new();

        public ICommand MoveWindowCommand { get; }
        public ICommand ExitCommand { get; }
        public ICommand ClearLogCommand { get; }
        public ICommand LogoutCommand { get; }
        public ICommand ToggleLanguageCommand { get; }
        public ICommand OpenLogWindowCommand { get; }

        public MainViewModel(PulseController controller)
        {
            _controller = controller;
            SessionUser.Role = _currentUserRole.ToString();   // 기동 권한 — setter 를 안 거치므로 여기서 한 번 적는다
            var machine = _controller.GetMachine();
            MachineTitle = _controller.GetMachine().MachineName.ToUpper();

            _slowTimer = new DispatcherTimer();
            _fastTimer = new DispatcherTimer();

            // ★전송기와 명령 상대는 <b>한 번에</b> 고른다 — 같은 헤드를 두 군데서 따로 판정하면
            //   한쪽만 가상인 상태, 즉 가짜 버퍼 번호가 실제 엔진 명령에 실리는 상태가 생긴다.
            //
            //   네 갈래다:
            //     Meteor  실물   엔진 버퍼에 올리고 엔진으로 명령을 낸다
            //     Rjet    실물   PC 에서 변환해 들고 있다가 스와스 직전에 드라이버로 쓴다
            //     Virtual 가상   올린 척하고 명령을 로그로만 남긴다 — 순서를 하드웨어 없이 본다
            //     그 외   없음   버퍼 번호를 안 내주므로 Print Run 자체가 막힌다
            //
            // ※ 실물이 실패해도 가상으로 떨어지지 않는다. 안 올라간 데이터가 READY 로 보이는
            //   쪽이 훨씬 위험하다. 가상은 설정으로 <b>일부러 고른</b> 경우뿐이다.
            bool meteor  = IsMeteorHead();
            bool rjet    = IsRjetHead();
            bool virtualHead = IsVirtualHead();
            void PrintLog(string m) => AddLog("[PRINT] " + m, LogLevel.Info);

            // ★RJet 은 전송기와 명령 객체가 <b>같은 보관함</b>을 봐야 한다. 변환은 적재 때
            //   하고 드라이버 쓰기는 스와스 직전에 하기 때문이다(드라이버 픽셀 메모리가
            //   순차 하나라 번호로 가리킬 버퍼가 없다 — RjetImageStore 주석).
            //   그래서 Lazy 밖에서 미리 만들어 둘이 같이 든다.
            var rjetStore = rjet ? new Infrastructure.Print.Rjet.RjetImageStore() : null;

            _printJob = new Lazy<PrintJobController>(() => new PrintJobController(
                meteor      ? new Infrastructure.Print.Meteor.MeteorImageBufferDownloader(PrintLog)
                : rjet        ? new Infrastructure.Print.Rjet.RjetPrintDataDownloader(rjetStore!, PrintLog)
                : virtualHead ? new Infrastructure.Print.VirtualPrintDataDownloader(PrintLog)
                              : (Infrastructure.Print.IPrintDataDownloader)
                                new Infrastructure.Print.NullPrintDataDownloader()));

            PrintCommands =
                meteor      ? new Infrastructure.Print.Meteor.MeteorPrintJob(PrintLog)
                : rjet        ? new Infrastructure.Print.Rjet.RjetPrintJob(rjetStore!, PrintLog)
                : virtualHead ? new Infrastructure.Print.VirtualPrintJob(PrintLog)
                              : (IJPSystem.Platform.Domain.Models.Printing.IPrintJobCommands?)null;

            InitializeSharedAxes();

            // _alarmVM 을 먼저 생성 — RecipeVM/MainDashboardVM 의 raiseAlarm 람다가
            // 생성자 내에서 호출돼도 알람이 유실되지 않도록 의존성 순서 보장
            // 부저는 알람 창이 떠 있는 동안만 울린다(창을 닫으면 RESET 여부와 무관하게 끈다).
            // 람다라 _controller 가 아직 없어도 안전하다 — 알람이 뜰 때 평가된다.
            _alarmVM = new AlarmViewModel(this.AddLog, on => _controller?.GetMachine()?.SetBuzzer(on));
            _alarmVM.SnapshotProvider = BuildAlarmSnapshot;
            _alarmVM.PropertyChanged += OnAlarmViewModelPropertyChanged;

            // AlarmVM ctor 내 LoadHistoryFromDatabase 가 PropertyChanged 를 발화했지만
            // 구독 전이라 놓쳤을 수 있음. 활성 알람이면 명시적으로 sync 호출해서 초기 상태 반영.
            // (활성 아닐 땐 SyncSystemStatusWithAlarm 가 "Cleared" 로그를 남기므로 호출 회피)
            if (_alarmVM.HasActiveAlarm)
                SyncSystemStatusWithAlarm();

            RecipeVM = new RecipeViewModel(SharedAxisList, this.AddLog, code => _alarmVM.RaiseAlarm(code));

            // 자동 운전·시퀀스의 모션 — 화면 객체를 거치지 않는다. 상태가 없어 하나를 모두가 같이 쓴다.
            // 축 화면의 진행률만 여기서 이어 준다(운전이 입력칸 값을 덮어쓰지 않게 목표만 넘긴다).
            Motion = new MotionService(machine, RecipeVM, this.AddLog);
            Motion.MoveCommanded += (axisNo, targetAbs) =>
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    SharedAxisList.FirstOrDefault(a => a.Info.AxisNo == axisNo)?.TrackMove(targetAbs));

            SubscribeSpitLog();

            // 정렬 서비스를 여기서 먼저 꽂는다 — 인쇄 시퀀스가 단계를 만들 때 레시피의
            // [자동 정렬] 값을 물어보기 때문이다. 화면(글라스뷰)이 뜨면 그때 고른 패턴을
            // 아는 것으로 갈아 끼운다.
            Application.Sequences.GlassAlignServices.Current ??=
                new Infrastructure.Vision.GlassAlignService(new Services.GlassAlignContext(this));

            _pointAxisMm = Motion.GetAxisPositionMm;
            _mainDashboardVM = new MainDashboardViewModel(
                    this.AddLog,
                    this.UpdateSystemStatus,
                    machine,
                    RecipeVM.ActiveRecipeName,
                    Motion,
                    raiseAlarm: code => _alarmVM.RaiseAlarm(code),
                    getPointAxisMm: Motion.GetAxisPositionMm,
                    hasActiveAlarm: () => HasActiveAlarm,
                    getSwathCount: () => RecipeVM.ActiveSwath,
                    getSwathPitchMm: () => RecipeVM.ActiveSwathPitchMm,
                    getPrintDirection: () => RecipeVM.ActivePrintDirection,
                    // 정렬 왕복을 그리려면 마크2 가 어느 쪽에 얼마나 떨어져 있는지를 알아야 한다.
                    getFiducialPitchYMm: () => RecipeVM.FiducialPitchYMm,
                    // 운전 모드(Dry Run / Print Run)와 적재 상태를 아는 것은 이쪽이다.
                    getPrintRun: () =>
                    {
                        var o = BuildPrintRunOptions(out string? blocked);
                        return (o, blocked);
                    },
                    isDryRun: () => RecipeVM.ActiveIsDryRun,
                    getPrintDataInfo: DescribePrintData,
                    // 운전 한 번의 조건([RUN] ▶ 아래 줄) — 레시피·데이터·헤드·cfg 를 다 아는 것은 이쪽이다.
                    describeRun: DescribeRunContext
                );

            // 적재가 바뀌면 메인화면 표시도 바뀐다 — 패턴 인쇄 화면에서 올린 것을 여기서 본다.
            PrintJob.StateChanged += _ => System.Windows.Application.Current?.Dispatcher.Invoke(
                () => _mainDashboardVM.RefreshPrintDataInfo());
            _mainDashboardVM.RefreshPrintDataInfo();

            RecipeVM.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(RecipeViewModel.ActiveRecipeName))
                {
                    CurrentRecipeName = RecipeVM.ActiveRecipeName;
                    _mainDashboardVM.ActiveRecipeName = RecipeVM.ActiveRecipeName;
                    // 레시피가 바뀌면 운전 모드도 같이 바뀐다 — 연속 운전 토글의 사용 조건이다.
                    _mainDashboardVM.RefreshRunModeGating();
                    RaiseRunModeText();
                }
                else if (e.PropertyName == nameof(RecipeViewModel.ActiveRunMode)
                      || e.PropertyName == nameof(RecipeViewModel.ActiveRunModeText))
                {
                    _mainDashboardVM.RefreshRunModeGating();
                    RaiseRunModeText();
                }
            };
            RecipeVM.CurrentLanguage = this.CurrentLanguage;

            _mainDashboardVM.PropertyChanged += OnDashboardViewModelPropertyChanged;

            MoveWindowCommand = new RelayCommand<string>(ExecuteMoveWindow);
            ExitCommand = new RelayCommand(_ => OnExit(), _ => CanExit());
            ClearLogCommand = new RelayCommand(_ => OnClearLog());
            LogoutCommand = new RelayCommand(_ => OnLogOut());
            ToggleLanguageCommand = new RelayCommand(_ => ExecuteToggleLanguage());
            OpenLogWindowCommand = new RelayCommand(_ => ExecuteOpenLogWindow());
            // 리포트는 수십 MB 를 읽는다 — 운전 중에는 막는다(x86 주소공간을 운전과 나눠 쓰지 않게).
            LogVM.IsOperationRunning = () => IsOperationRunning;

            InitializeIOList();
            ExecuteMoveWindow("MAIN");
            StartTimers();

            // 초기 상태: 대기(Standby)
            IsStandby = true;
            _controller.GetMachine().SetSystemStatus(MachineState.Standby);

            AddLog(TLog("Log_SystemInit"), LogLevel.Success);

            // 드라이버 실제 로드 상태를 화면 로그에 표시(실장/가상·연결여부 즉시 확인용)
            LogDriverStatus();

            ConnectMeniscusAtStartup();
        }

        /// <summary>
        /// DMD(음압)를 기동 때 붙인다.
        ///
        /// <para>DMD 연결은 인쇄 화면(PatternPrintViewModel)이 맡는다 — COM 포트 주인은 하나여야 하고,
        /// 그 화면의 압력 제어·VV 패널·종료 처리가 모두 거기 묶여 있다. 예전에는 그 화면을 처음 열 때
        /// 만들어져, 인쇄 화면을 열기 전까지 DMD 가 아예 연결되지 않았다(상태바 DMD 점도 회색).
        /// 그래서 화면 객체만 기동 때 미리 만든다. 이 화면은 원래 한 번 만들면 앱 끝까지 쓰는
        /// 단일 인스턴스라 달라지는 것은 만드는 시점뿐이다.</para>
        ///
        /// <para>DMD 가 설정에 없으면 만들지 않는다 — 지금까지와 똑같이 화면을 열 때 만든다.
        /// 여기서 실패해도 기동은 막지 않는다(인쇄 화면을 열면 그때 다시 만든다).</para>
        /// </summary>
        private void ConnectMeniscusAtStartup()
        {
            if (!PatternPrintViewModel.IsMeniscusConfigured(AppSettingsService.Current)) return;
            try
            {
                _patternPrintVM ??= new PatternPrintViewModel(this);   // 연결·폴링은 생성자가 백그라운드로 시작
            }
            catch (Exception ex)
            {
                _patternPrintVM = null;
                AddLog($"[MENISCUS] 기동 연결 준비 실패 — 인쇄 화면을 열면 다시 시도합니다: {ex.Message}",
                       LogLevel.Warning);
            }
        }

        /// <summary>
        /// 각 드라이버가 실제로 어떤 구현으로 로드됐는지(실장 vs Virtual)와 연결 상태를 화면 로그에 남긴다.
        /// - Virtual* 타입이면 "가상" → AppConfig.json 의 DriverMode 가 실장으로 안 먹은 것.
        /// - 실장 타입인데 미연결이면 SDK/하드웨어 문제(echo 강등) → C:\Logs 의 상세 로그 확인.
        /// </summary>
        private void LogDriverStatus()
        {
            var m = _controller?.GetMachine();
            if (m == null) return;

            // 앱이 실제로 읽은 AppConfig 경로와 파싱된 DriverMode 값을 화면 로그에 표시.
            // → Virtual 로 뜨면 "이 경로의 파일"을 Comizoa 로 고쳐야 함이 즉시 드러남.
            try
            {
                var app = IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current;
                var dm  = app?.DriverMode;
                string cfgPath = IJPSystem.Platform.Common.Utilities.PathUtils.GetConfigPath("AppConfig.json");
                AddLog($"[CONFIG] {app?.MachineNoText ?? "호기 미지정"} · {cfgPath} → " +
                       $"IO={dm?.IO}, Motion={dm?.Motion}, Vision={dm?.Vision}", LogLevel.Info);
            }
            catch { /* 진단 로그 실패는 무시 */ }

            // 설정 파일마다 수정시각·해시·호기별 값 — "그날 어떤 설정으로 돌았나" 를 로그로 확정한다.
            // 수십 줄이라 화면 로그(최근 100줄)에는 흘리지 않는다.
            try
            {
                foreach (var line in IJPSystem.Platform.Infrastructure.Config.ConfigSnapshot.Lines())
                    AddLogQuiet(line);
            }
            catch (Exception ex)
            {
                AddLogQuiet($"[CONFIG] 스냅샷 실패 — {ExceptionText.Summary(ex)}", LogLevel.Warning);
            }

            void Report(string tag, object? drv, bool connected)
            {
                string kind = drv?.GetType().Name ?? "None";
                bool isVirtual = kind.StartsWith("Virtual") || kind == "None";
                string mode = isVirtual ? "가상(Virtual)" : "실장";
                LogLevel level = isVirtual ? LogLevel.Warning
                               : connected ? LogLevel.Success
                                           : LogLevel.Error;   // 실장인데 미연결 = SDK/HW 문제
                AddLog($"[{tag}] {kind} — {mode}, 연결={(connected ? "OK" : "실패/미연결")}", level);
            }

            Report("IO",     m.IO,     m.IO?.IsConnected     ?? false);
            Report("MOTION", m.Motion, m.Motion?.IsConnected ?? false);
            Report("VISION", m.Vision, m.Vision?.IsConnected ?? false);

            // 카메라가 여러 대면 위 한 줄로는 부족하다 — CompositeVisionDriver 의 연결=OK 는
            // '한 대라도 붙었다'는 뜻이라, 한쪽만 실패해도 전체가 정상으로 읽힌다.
            // 어느 카메라가 빠졌는지 여기서 이름으로 남긴다.
            var cams = m.Vision?.GetAllStatus();
            if (cams != null && cams.Count > 1)
                foreach (var c in cams)
                    AddLog($"[VISION] {c.CameraId}({c.Name}) — 연결={(c.IsConnected ? "OK" : "실패/미연결")}",
                           c.IsConnected ? LogLevel.Info : LogLevel.Warning);
        }

        private void StartTimers()
        {
            // ★우선순위를 Render 에서 Input 으로 낮춘다.
            //
            //   이 Tick 은 6축을 돌며 하드웨어를 읽는다 — 축마다 네이티브 EtherCAT 호출 네 개라
            //   한 번에 24회다. Render 우선순위면 그 뭉치가 <b>프레임 합성과 같은 자리</b>에서
            //   처리돼, 100ms 마다(60fps 기준 여섯 프레임마다) 화면이 걸린다. 메인 화면
            //   애니메이션의 주기적인 끊김이 여기서도 왔다(2026-10-02).
            //
            //   Input 으로 내리면 프레임이 먼저 나가고 그 뒤에 읽는다. 100ms 표시 갱신이
            //   한 프레임 늦는 것은 눈에 띄지 않는다 — 시퀀스의 위치 판정은 이 캐시가 아니라
            //   IsDriverInPosition() 으로 드라이버를 직접 본다.
            _fastTimer = new DispatcherTimer(DispatcherPriority.Input);
            _fastTimer.Interval = TimeSpan.FromMilliseconds(100);
            _fastTimer.Tick += (s, e) =>
            {
                foreach (var axis in SharedAxisList)
                    axis.UpdateMotorStatus();
            };

            _slowTimer = new DispatcherTimer(DispatcherPriority.Background);
            _slowTimer.Interval = TimeSpan.FromMilliseconds(500);
            _slowTimer.Tick += (s, e) =>
            {
                OnPropertyChanged(nameof(SystemTime));
                Task.Run(() => UpdateIOStates());
                UpdateDriverConnections();
                Task.Run(() => UpdateHeadConnection());
            };

            _fastTimer.Start();
            _slowTimer.Start();
        }

        private void InitializeSharedAxes()
        {
            var motionDriver = _controller?.GetMachine()?.Motion;
            var configs = _controller?.GetMachine()?.Config?.MotionAxisList;

            if (motionDriver != null && configs != null)
            {
                foreach (var config in configs)
                    SharedAxisList.Add(new AxisViewModel(motionDriver, config, this));
            }
        }

        // 스핏은 화면이 아니라 SpitService 한 곳에서 일어난다(어느 화면에서 눌렀든 같은 헤드).
        // 그래서 로그도 거기서 내는데, <b>받는 쪽이 없어 전부 버려지고 있었다</b> — 토출을 해도
        // 로그가 한 줄도 안 남던 원인이다(2026-08-13). 정적 이벤트라 프로세스에 한 번만 잇는다.
        private static bool _spitLogHooked;

        private void SubscribeSpitLog()
        {
            if (_spitLogHooked) return;      // 창을 다시 열어도 두 번 잇지 않는다(로그 중복 방지)
            _spitLogHooked = true;

            SpitService.Log += msg =>
            {
                // 사유가 있는 실패는 경고로 올린다 — 정보로 묻히면 토출이 안 된 걸 놓친다.
                var level = msg.Contains("실패") || msg.Contains("무시된") ? LogLevel.Warning : LogLevel.Info;
                AddLog($"[HEAD] {msg}", level);
            };
        }

        public void AddLog(string message, LogLevel level = LogLevel.Info)
        {
            if (System.Windows.Application.Current?.Dispatcher is null) return;

            // UI 모델과 sink 양쪽이 동일한 시각을 사용하도록 한 번 캡처
            var time = DateTime.Now;

            System.Windows.Application.Current!.Dispatcher.Invoke(() =>
            {
                var log = new LogModel { Message = message, Level = level, Time = time };
                SystemLogs.Add(log);
                // 메인창 UI는 롤링 버퍼(최근 100개만) — 전체 히스토리는 LogWindow에서 DB 직접 조회
                if (SystemLogs.Count > 100) SystemLogs.RemoveAt(0);
                LastLogMessage = message;
            });

            // 두 sink 모두 적재 — txt 는 fail-safe 백업, DB 는 화면 필터/검색용
            // 운전 번호는 txt 쪽은 LoggerService 가, DB 쪽은 여기서 붙인다(화면에는 안 붙인다).
            LoggerService.WriteToFile(level.ToString(), message);
            SystemLogRepository.Write(time, level.ToString(), message + RunContext.Suffix);
        }

        /// <summary>
        /// 화면에는 띄우지 않고 파일·DB 에만 남긴다.
        ///
        /// <para>분석용으로만 필요한 줄이 있다 — 기동 때 설정 파일 스냅샷(수십 줄), 1분마다 쌓이는
        /// 압력 추이. 이걸 화면 로그에 흘리면 최근 100줄 창이 금세 밀려 운전자가 봐야 할 줄이 사라진다.</para>
        /// </summary>
        public void AddLogQuiet(string message, LogLevel level = LogLevel.Info)
        {
            LoggerService.WriteToFile(level.ToString(), message);
            SystemLogRepository.Write(DateTime.Now, level.ToString(), message + RunContext.Suffix);
        }

        private void InitializeIOList()
        {
            var machine = _controller?.GetMachine();
            if (machine?.IO == null) return;

            var allIOs = machine.IO.GetAllIOInfo();
            if (allIOs == null) return;

            foreach (var io in allIOs)
            {
                var vm = new IOViewModel
                {
                    Address = io.Address ?? "",
                    Index = io.Index ?? "",
                    Description = io.Description ?? "",
                    IoCategory = io.IoCategory ?? "",
                    ContactType = io.ContactType?.ToUpper() == "N.C" ? IOContactType.NC : IOContactType.NO
                };

                string category = vm.IoCategory.ToLower().Replace(" ", "");
                if (category.Contains("digital"))
                {
                    if (category.Contains("input"))
                        dgInputList.Add(vm);
                    else if (category.Contains("output"))
                    {
                        vm.ToggleCommand = new RelayCommand(_ => ExecuteForceOutput(vm));
                        dgOutputList.Add(vm);
                    }
                }
                else if (category.Contains("analog"))
                {
                    vm.Mode = IOMode.Analog;
                    if (vm.Address.StartsWith("X"))
                        agInputList.Add(vm);
                    else if (vm.Address.StartsWith("Y"))
                        agOutputList.Add(vm);
                }
            }
        }

        // 진단용: 직전 DI raw 비트(변화 시에만 로그). 0xFFFFFFFF = 첫 폴링에서 1회 강제 로그.
        // IO 엣지 로그는 첫 폴링(전 채널이 false→실제값으로 전이) 이후부터 기록한다.
        private bool _ioEdgeLogReady;

        // 드라이버 링크 상태 — 변화(끊김/복구) 시에만 로그. 간헐 장애는 이 기록이 없으면
        // 사후 분석이 불가능하다.
        private bool? _lastIoConnected;
        private bool? _lastMotionConnected;
        private bool? _lastVisionConnected;
        private bool? _lastDwcConnected;
        private bool? _lastGvcConnected;

        private void UpdateIOStates()
        {
            var ioDriver = _controller?.GetMachine()?.IO;
            if (ioDriver == null) return;

            void UpdateList(ObservableCollection<IOViewModel> list)
            {
                foreach (var vm in list.ToList())
                {
                    if (string.IsNullOrEmpty(vm.Index) || string.IsNullOrEmpty(vm.Address)) continue;

                    bool isAnalog = vm.IoCategory?.ToLower().Contains("analog") ?? false;
                    if (isAnalog)
                    {
                        vm.AnalogValue = vm.Address!.StartsWith("X")
                            ? ioDriver.GetAnalogInput(vm.Index!)
                            : ioDriver.GetAnalogOutput(vm.Index!);
                    }
                    else
                    {
                        bool isOutput = vm.Address!.StartsWith("Y");
                        bool prev = vm.HardwareSignal;
                        bool now  = isOutput ? ioDriver.GetOutput(vm.Index!)
                                             : ioDriver.GetInput(vm.Index!);
                        vm.HardwareSignal = now;

                        // 변화한 신호만 남긴다(폴링 전량 아님). 어떤 센서가 언제 바뀌었는지가
                        // 현장 분석의 출발점인데 지금까지는 이 기록이 아예 없었다.
                        if (prev != now && _ioEdgeLogReady)
                            AddLog($"[IO] {(isOutput ? "DO" : "DI")} {vm.Index} " +
                                   $"{(prev ? "ON" : "OFF")}→{(now ? "ON" : "OFF")}" +
                                   (string.IsNullOrEmpty(vm.Description) ? "" : $"  ({vm.Description})"),
                                   LogLevel.Info);
                    }
                }
            }

            UpdateList(dgInputList);
            UpdateList(dgOutputList);
            UpdateList(agInputList);
            UpdateList(agOutputList);

            // 첫 폴링은 "미초기화(false) → 실제값" 전이라 전 채널이 엣지로 잡힌다.
            // 기동 로그가 수백 줄로 오염되므로 1회차는 건너뛰고 그 다음부터 기록한다.
            _ioEdgeLogReady = true;
        }

        // 알람 발생 순간의 장비 상태 한 줄. AlarmViewModel 이 코드/이름만 남기므로
        // "그때 축이 어디였고 서보는 켜져 있었나"를 사후에 복원하려면 이게 필요하다.
        private string BuildAlarmSnapshot()
        {
            var machine = _controller?.GetMachine();
            var motion  = machine?.Motion;
            if (motion == null) return "모션 드라이버 없음";

            var all = motion.GetAllStatus();
            if (all == null || all.Count == 0) return "축 상태 없음";

            string axes = string.Join(" ", all.Select(s =>
                $"{s.AxisNo}={s.CurrentPos:F2}" + (s.IsMoving ? "(이동중)" : "") +
                (s.IsAlarm ? $"(ALM {s.AlarmCode})" : "")));

            int servoOn = all.Count(s => s.IsServoOn);
            string io = machine?.IO != null
                ? $", IO연결={machine.IO.IsConnected}"
                : "";

            return $"축 {axes}, 서보ON {servoOn}/{all.Count}{io}";
        }

        private void UpdateDriverConnections()
        {
            var machine = _controller?.GetMachine();
            if (machine == null) return;
            IOConnected     = machine.IO?.IsConnected     ?? false;
            MotionConnected = machine.Motion?.IsConnected ?? false;
            VisionConnected = machine.Vision?.IsConnected ?? false;

            UpdateCameraLinks(machine.Vision);
            // DMD 는 끊김/복구 로그를 따로 남기지 않는다 — [MENISCUS] 가 사유까지 붙여 이미 적는다.
            UpdateDmdLink();

            LogLinkChange("IO",     IOConnected,     ref _lastIoConnected);
            LogLinkChange("Motion", MotionConnected, ref _lastMotionConnected);
            LogLinkChange("Vision", VisionConnected, ref _lastVisionConnected);
            if (DwcPresent) LogLinkChange(DwcName, DwcConnected, ref _lastDwcConnected);
            if (GvcPresent) LogLinkChange(GvcName, GvcConnected, ref _lastGvcConnected);
        }

        /// <summary>
        /// 상태바의 카메라별 점을 갱신한다. VisionConfig 에 없는 카메라는 Present=false(회색)로 둔다 —
        /// "설정에 없음"과 "설정은 있는데 연결 실패"를 색으로 구분할 수 있어야 한다.
        /// </summary>
        private void UpdateCameraLinks(IVisionDriver? vision)
        {
            var list = vision?.GetAllStatus();
            if (list == null) { DwcPresent = GvcPresent = false; return; }

            CameraStatus? Find(string name) =>
                list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

            var dwc = Find(DwcName);
            DwcPresent   = dwc != null;
            DwcConnected = dwc?.IsConnected ?? false;

            var gvc = Find(GvcName);
            GvcPresent   = gvc != null;
            GvcConnected = gvc?.IsConnected ?? false;
        }

        // 드라이버 링크 끊김/복구를 변화 시점에만 기록. 첫 관측은 기준값만 잡고 로그하지 않는다
        // (기동 시 연결 로그는 [BOOT]/스플래시가 이미 남긴다).
        private void LogLinkChange(string name, bool connected, ref bool? last)
        {
            if (last == connected) return;
            bool first = last == null;
            last = connected;
            if (first) return;

            AddLog($"[LINK] {name} 드라이버 {(connected ? "복구 — 연결됨" : "끊김 — 연결 해제 감지")}",
                   connected ? LogLevel.Success : LogLevel.Error);
        }

        // 헤드(Meteor PCC) 연결 상태 폴링 — 백그라운드에서 attach·조회 후 UI 스레드로 반영.
        // 네이티브 DLL 미탑재/엔진 미실행/점유중이면 회색 + 사유 툴팁으로 조용히 표시(예외 없음).
        private bool _engineAutoStartTried;

        // ── PCC 미연결 안내 ────────────────────────────────────────────────
        //
        // 붙는 데 시간이 걸린다(엔진 기동 → PiOpenPrinter → 이더넷으로 PCC 부착). 그래서
        // 잠깐 안 붙은 것과 <b>영영 안 붙는 것</b>을 시간으로 가른다.
        private static readonly TimeSpan PccAlertAfter = TimeSpan.FromSeconds(30);

        private readonly DateTime _startedAt = DateTime.Now;
        private bool _pccAlertShown;
        private bool _pccEverConnected;

        // ★기준 시각은 <b>엔진이 뜬 때</b>다. 앱 시작 시각으로 재면, 엔진 자동 시작이 5초쯤
        //   걸리는 만큼 PCC 부착에 주어지는 시간이 그대로 깎인다(2026-09-09: 앱 기준 20초가
        //   엔진 기준으로는 19.6초였다). 엔진이 끝내 안 뜨면 앱 시작 시각으로 잰다.
        private DateTime? _engineUpAt;

        private DateTime PccClockFrom => _engineUpAt ?? _startedAt;

        private void UpdateHeadConnection()
        {
            if (_headMonitor == null) return;   // DriverMode.Head=None — 헤드 미탑재 장비
            var s = _headMonitor.Poll();

            // 엔진이 안 떠 있으면 앱이 스스로 한 번 띄운다.
            //
            // 모니터는 <b>이미 도는</b> 엔진에 붙기만 하고(PiOpenPrinter), 엔진을 띄우는 곳은
            // 스핏과 PCC-E 의 [엔진 시작] 뿐이었다. 그래서 앱을 켜고 바로 인쇄 데이터를 올리면
            // "엔진에 연결되지 않았습니다" 가 났다 — 사용자가 왜 다른 화면에 먼저 들러야 하는지
            // 알 길이 없다(실장 2026-09-08).
            //
            // 한 번만 시도한다. 실패가 진짜 원인(cfg 없음·점유)이면 500ms 마다 되풀이해 봐야
            // 로그만 더러워지고, 그때는 [엔진 시작] 이 사유를 보여 준다.
            if (!s.Reachable && !_engineAutoStartTried && _headMonitor is MeteorStatusMonitor)
            {
                _engineAutoStartTried = true;
                if (TryAutoStartEngine()) s = _headMonitor.Poll();   // 떴으면 이번 표시부터 반영
            }

            if (s.Connected) _pccEverConnected = true;

            // 엔진이 붙은 순간부터 PCC 부착 시계를 센다 — 그 전까지는 PCC 를 기다릴 단계가 아니다.
            if (s.Reachable) _engineUpAt ??= DateTime.Now;

            // 한 번도 못 붙은 채 시간이 지나면 딱 한 번 알린다. 붙었다가 끊긴 것은 다른 사건이라
            // 여기서 다루지 않는다(그건 상태 표시가 맡는다).
            if (!_pccAlertShown && !_pccEverConnected
                && _headMonitor is MeteorStatusMonitor
                && DateTime.Now - PccClockFrom > PccAlertAfter)
            {
                _pccAlertShown = true;
                WarnPccNotConnected(s);
            }

            System.Windows.Application.Current?.Dispatcher.Invoke(
                () => SetHeadConnection(s.Connected, s.Detail, s));
        }

        /// <summary>
        /// PCC 가 안 붙었을 때 한 번 알린다.
        ///
        /// <para><b>두 단계를 구분해서 말한다.</b> 엔진 프로세스에 못 붙은 것과, 엔진은 붙었는데
        /// PCC 하드웨어가 안 온 것은 원인이 전혀 다르다. 한 문장에 뭉쳐 놨더니 엔진이 안 떴는데
        /// DHCP 를 보러 간 적이 있다(실장 2026-09-02).</para>
        /// </summary>
        private void WarnPccNotConnected(MeteorHeadStatus s)
        {
            string title = "PCC 연결 안 됨";
            string body;

            if (!s.Reachable)
            {
                // 1단계 실패 — 엔진 프로세스. PCC·DHCP 는 아직 이야기할 단계가 아니다.
                body = "Meteor PrintEngine 에 연결하지 못했습니다.\n\n" +
                       $"사유: {s.Detail}\n\n" +
                       "· PCC-E 화면의 [엔진 시작] 으로 다시 시도할 수 있습니다.\n" +
                       "· 다른 앱(LabVIEW·Meteor 도구)이 떠 있으면 닫으세요 — 프린터는 한 프로세스만 씁니다.\n" +
                       "· cfg 경로는 AppConfig.json 의 MeteorConfigPath 가 정합니다.";
            }
            else
            {
                // 2단계 실패 — 엔진은 붙었고 PCC 하드웨어가 안 왔다. 여기서부터 DHCP 이야기다.
                //
                // ★PCC 가 <b>하나도 안 보이면</b>(PccsPresent 없음) 주소를 못 받은 것이다. PCC-E 는
                //   DHCP 로 주소를 받으므로, IP 가 '주소 없음' 이면 엔진 눈에 아예 나타나지 않는다.
                //
                //   원인은 <b>세 가지가 같은 증상</b>을 낸다 — 랜선/전원이 빠짐, DHCP 서버가 안 뜸,
                //   cfg 어댑터 이름이 실제 NIC 과 다름. 한때 여기서 DHCP 를 단정했는데 실제로는
                //   선이 빠져 있었다(실장 2026-09-09). 셋을 가르는 건 DHCP 서버의 Clients 탭이다 —
                //   PCC 가 목록에 뜨면 배선은 살아 있다는 뜻이라 남는 후보가 준다.
                bool nonePresent = s.PccsPresent.Length == 0 || s.PccsPresent.Contains("없");

                body = $"엔진에는 붙었지만 PCC 가 오지 않았습니다 ({s.PccsAttached}/{s.PccsRequired}).\n\n" +
                       $"프린터 상태: {s.PrinterState}\n\n" +
                       (nonePresent
                           ? "PCC 가 하나도 보이지 않습니다 — 주소를 못 받았습니다.\n\n" +
                             "· ★랜선과 PCC 전원부터 보세요 — 선이 빠져 있어도 주소를 못 받습니다(실장 2026-09-09).\n" +
                             "· ★DHCP 서버가 떠 있는지 보세요. 없으면 잠깐 띄워 IP 를 줍니다.\n" +
                             "   (상시 실행은 금물 — EtherCAT 홈복귀를 방해합니다. 주소를 받으면 끕니다)\n" +
                             "· cfg 의 [Ethernet] 어댑터 이름이 실제 NIC 이름과 같은지 보세요.\n\n" +
                             "셋 다 'IP 주소 없음' 이라는 같은 증상을 냅니다. 둘을 가르는 건\n" +
                             "DHCP 서버의 Clients 탭 — PCC 가 목록에 있으면 배선은 살아 있는 겁니다."
                           : "· PCC 전원과 이더넷 링크(PCC2-E 어댑터)를 확인하세요.\n" +
                             "· cfg 의 [Ethernet] 어댑터 이름이 실제 NIC 과 맞는지 보세요.");
            }

            AddLog($"[HEAD] {title} — " + (s.Reachable
                       ? $"PCC 미부착 {s.PccsAttached}/{s.PccsRequired}"
                       : s.Detail),
                   LogLevel.Warning);

            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                Dialogs.Show(body, title, System.Windows.MessageBoxButton.OK,
                             System.Windows.MessageBoxImage.Warning));
        }

        /// <summary>
        /// Meteor PrintEngine 을 자동으로 띄운다. 노즐을 쏘는 명령이 아니라
        /// 엔진 프로세스를 올리고 cfg 를 읽히는 것뿐이다.
        /// </summary>
        private bool TryAutoStartEngine()
        {
            try
            {
                // 활성 레시피가 cfg 를 지정했으면 그것을 쓴다 — 헤드는 레시피에 딸리고,
                // cfg 안의 HeadType·파형·bpp 는 헤드의 것이기 때문이다. 비었으면 AppConfig.
                string path = PathUtils.ResolveConfigPath(
                    IJPSystem.Platform.Infrastructure.Config.HeadSpec.ResolveMeteorConfig(
                        AppSettingsService.Current?.MeteorConfigPath),
                    IJPSystem.Platform.Common.Constants.AppConstants.MeteorConfigFile);

                if (!System.IO.File.Exists(path))
                {
                    AddLog($"[HEAD] 엔진 자동 시작 안 함 — cfg 가 없습니다: {path}", LogLevel.Warning);
                    return false;
                }

                var (ok, msg) = _headMonitor!.StartEngine(path);
                AddLog("[HEAD] 엔진 자동 시작 — " + msg, ok ? LogLevel.Success : LogLevel.Warning);
                return ok;
            }
            catch (Exception ex)
            {
                // 자동 시작 실패로 앱이 흔들려서는 안 된다 — [엔진 시작] 으로 수동 진행이 남아 있다.
                AddLog($"[HEAD] 엔진 자동 시작 실패({ex.GetType().Name}): {ex.Message}", LogLevel.Warning);
                return false;
            }
        }

        private void ExecuteForceOutput(IOViewModel vm)
        {
            if (string.IsNullOrEmpty(vm.Index)) return;

            bool nextState = !vm.HardwareSignal;
            string onOff = nextState ? T("Msg_ForceOutputOn") : T("Msg_ForceOutputOff");
            string desc  = vm.Description ?? string.Empty;
            if (Dialogs.Show(
                T("Msg_ForceOutputConfirm", desc, onOff),
                T("Msg_ForceOutputTitle"), MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                _controller.GetMachine().IO.SetOutput(vm.Index, nextState);
                AddLog(TLog("Log_ManualControl", desc, onOff), LogLevel.Warning);
            }
        }

        // 마지막으로 성공한 화면 전환의 메뉴/서브메뉴 — 차단 시 라디오 버튼 시각 상태 복원에 사용
        private string _confirmedMenu    = "MAIN";
        private string _confirmedSubMenu = "AUTO_PRINT";

        private void ExecuteMoveWindow(string? destination)
        {
            if (string.IsNullOrEmpty(destination)) return;
            string target = destination.ToUpper();

            // 0-A. AUTO PRINT 실제 실행 중 (일시정지/정지 상태는 허용) — 대시보드/LOG 만 허용
            bool autoPrintActive = _mainDashboardVM?.IsRunning == true
                                && _mainDashboardVM?.IsPaused != true;
            if (autoPrintActive &&
                target != "MAIN" && target != "AUTO_PRINT" && target != "LOG")
            {
                AddLog($"[NAV] AUTO PRINT 실행 중 — '{target}' 화면 전환 거부됨", LogLevel.Warning);
                SelectedMenu    = "MAIN";
                SelectedSubMenu = "AUTO_PRINT";
                CollapseAllSubMenus();
                Dialogs.Show(
                    "AUTO PRINT 실행 중에는 다른 화면으로 전환할 수 없습니다.\nPAUSE 또는 STOP 후 다시 시도하세요.",
                    "화면 전환 차단",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 0-B. 다른 시퀀스(SequenceVM / PnidVM Auto 시퀀스 등) 실제 실행 중 — LOG만 허용
            // 일시정지/정지 상태일 때는 IsSequenceRunning=false 로 갱신되어 차단 해제
            if (IsSequenceRunning && target != "LOG")
            {
                AddLog($"[NAV] 시퀀스 실행 중 — '{target}' 화면 전환 거부됨", LogLevel.Warning);
                // 사용자가 원래 있던 화면으로 라디오 버튼 시각 복원
                SelectedMenu    = _confirmedMenu;
                SelectedSubMenu = _confirmedSubMenu;
                Dialogs.Show(
                    "시퀀스 실행 중에는 다른 화면으로 전환할 수 없습니다.\n일시정지 또는 정지 후 다시 시도하세요.",
                    "화면 전환 차단",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 1. 권한 체크
            if ((target == "MAINTENANCE" || target == "RECIPE" || target == "MOTOR" ||
                 target == "IO" || target == "MOTOR_INFO") && !IsEngineerMode)
            {
                var loginWin = new LoginWindow { Owner = System.Windows.Application.Current.MainWindow };
                if (loginWin.ShowDialog() == true)
                {
                    CurrentUserRole = loginWin.ResultRole;
                    AddLog(TLog("Log_LoginRole", CurrentUserRole), LogLevel.Success);
                }
                else return;
            }

            // 2. 서브메뉴 아코디언 처리 + 화면 전환
            switch (target)
            {
                // ── MAIN ──────────────────────────────────────────────
                case "MAIN":
                case "AUTO_PRINT":
                    CollapseAllSubMenus();
                    SelectedMenu    = "MAIN";
                    SelectedSubMenu = "AUTO_PRINT";
                    CurrentView = _mainDashboardVM;
                    AddLog(TLog("Log_MoveAutoPrint"), LogLevel.Info);
                    break;

                case "INITIALIZE":
                    CollapseAllSubMenus();
                    SelectedMenu    = "MAIN";
                    SelectedSubMenu = "INITIALIZE";
                    CurrentView = new InitializeView { DataContext = new InitializeViewModel(this) };
                    AddLog(TLog("Log_MoveInitialize"), LogLevel.Info);
                    break;

                // ── PRINT ─────────────────────────────────────────────
                case "PRINT":
                    if (IsPrintSubMenuVisible)
                    {
                        IsPrintSubMenuVisible = false;
                    }
                    else
                    {
                        CollapseAllSubMenus();
                        IsPrintSubMenuVisible = true;
                        SelectedMenu    = "PRINT";
                        SelectedSubMenu = "PATTERN_PRINT";
                        _patternPrintVM ??= new PatternPrintViewModel(this);
                        CurrentView = _patternPrintVM;
                        AddLog(TLog("Log_Waveform"), LogLevel.Info);
                    }
                    break;

                case "WAVEFORM":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "WAVEFORM";
                    CurrentView = new WaveformViewModel(this);
                    AddLog(TLog("Log_Waveform"), LogLevel.Info);
                    break;

                // PCC-E(프린트 엔진) — 보기 전용. 매번 새로 만들어 파일을 다시 읽는다.
                case "PCCE":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "PCCE";
                    CurrentView = new PccEViewModel(this);
                    AddLog(TLog("Log_MovePccE"), LogLevel.Info);
                    break;

                case "PATTERN_PRINT":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "PATTERN_PRINT";
                    _patternPrintVM ??= new PatternPrintViewModel(this);
                    CurrentView = _patternPrintVM;
                    AddLog(TLog("Log_PatternPrint"), LogLevel.Info);
                    break;

                case "PRINT_DROP_WATCHER":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "PRINT_DROP_WATCHER";
                    CurrentView = new DropWatcherViewModel(this);
                    AddLog(TLog("Log_MoveDropWatcher"), LogLevel.Info);
                    break;

                case "PRINT_GLASS_VIEW":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "PRINT_GLASS_VIEW";
                    CurrentView = new GlassViewModel(this);
                    AddLog(TLog("Log_MoveGlassView"), LogLevel.Info);
                    break;

                case "PRINT_INITIALIZE":
                    IsPrintSubMenuVisible = true;
                    SelectedMenu    = "PRINT";
                    SelectedSubMenu = "PRINT_INITIALIZE";
                    CurrentView = new InitializeView { DataContext = new InitializeViewModel(this) };
                    AddLog(TLog("Log_MoveInitialize"), LogLevel.Info);
                    break;

                // 유지보수 메뉴 진입 시 첫 화면 = 모터 제어(축 제어).
                case "MAINTENANCE":
                    CollapseAllSubMenus();
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "MOTOR";
                    _motorControlVM ??= new MotorControlViewModel(this);
                    CurrentView = _motorControlVM;
                    AddLog(TLog("Log_MoveMotor"), LogLevel.Info);
                    break;

                case "IO":
                    CollapseAllSubMenus();
                    SelectedMenu = "MAINTENANCE";
                    SelectedSubMenu = "IO";
                    CurrentView = new IOMonitorView { DataContext = new IOMonitorViewModel(this) };
                    AddLog(TLog("Log_MoveIO"), LogLevel.Info);
                    break;

                // 유지보수 서브메뉴는 평면이다 — 누르면 바로 그 화면으로 간다.
                // "MOTOR" 버튼이 곧 축 제어 화면이라 SelectedSubMenu 도 MOTOR 로 둔다
                // (버튼 하이라이트가 CommandParameter 와 이 값을 비교한다).
                case "MOTOR":
                case "AXIS_CONTROL":       // 예전 이름 — 외부 호출 호환용
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "MOTOR";
                    _motorControlVM ??= new MotorControlViewModel(this);
                    CurrentView = _motorControlVM;
                    AddLog(TLog("Log_MoveAxisControl"), LogLevel.Info);
                    break;

                case "POSITION_TEACH":
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "POSITION_TEACH";
                    CurrentView = new MotorTeachingViewModel(this);
                    AddLog(TLog("Log_MovePositionTeach"), LogLevel.Info);
                    break;

                case "VISION":             // 예전 이름 — 비전 묶음의 첫 화면이었다
                case "GLASS_VIEW":
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "GLASS_VIEW";
                    CurrentView = new GlassViewModel(this);
                    AddLog(TLog("Log_MoveGlassView"), LogLevel.Info);
                    break;

                case "DROP_WATCHER":
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "DROP_WATCHER";
                    CurrentView = new DropWatcherViewModel(this);
                    AddLog(TLog("Log_MoveDropWatcher"), LogLevel.Info);
                    break;

                case "VISUAL_MONITOR":
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "VISUAL_MONITOR";
                    CurrentView = new VisualMonitorViewModel(this);
                    AddLog("[VISION] Visual Monitor 이동", LogLevel.Info);
                    break;

                case "PNID":
                    CollapseAllSubMenus();
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "PNID";
                    CurrentView = new PnidView { DataContext = new PnidViewModel(this) };
                    AddLog(TLog("Log_MovePNID"), LogLevel.Info);
                    break;

                case "SEQUENCE":
                    CollapseAllSubMenus();
                    SelectedMenu    = "MAINTENANCE";
                    SelectedSubMenu = "SEQUENCE";
                    CurrentView = new SequenceViewModel(this);
                    AddLog(TLog("Log_Sequence"), LogLevel.Info);
                    break;

                case "RECIPE":
                    CollapseAllSubMenus();
                    SelectedMenu    = "RECIPE";
                    // 레시피로 들어오면 [주요 정보]가 첫 화면이다 — 품종을 바꿀 때 실제로 보는
                    // 값(글라스·헤드·인쇄 조건)이 여기 있다. 모터 정보는 장비 설정에 가까워
                    // 매번 거쳐 갈 화면이 아니다.
                    SelectedSubMenu = "OTHER_INFO";
                    CurrentView = RecipeVM;
                    RecipeVM.CurrentDataType = RecipeDataType.Other;
                    AddLog(TLog("Log_MoveRecipe"), LogLevel.Info);
                    break;

                case "MOTOR_INFO":
                    SelectedMenu    = "RECIPE";
                    SelectedSubMenu = "MOTOR_INFO";
                    CurrentView = RecipeVM;
                    RecipeVM.CurrentDataType = RecipeDataType.Motor;
                    AddLog(TLog("Log_MoveMotorInfo"), LogLevel.Info);
                    break;

                case "TEACH_INFO":
                    SelectedMenu    = "RECIPE";
                    SelectedSubMenu = "TEACH_INFO";
                    CurrentView = RecipeVM;
                    RecipeVM.CurrentDataType = RecipeDataType.Teach;
                    AddLog(TLog("Log_MoveTeachPointInfo"), LogLevel.Info);
                    break;

                case "OTHER_INFO":
                    SelectedMenu = "RECIPE";
                    SelectedSubMenu = "OTHER_INFO";
                    CurrentView = RecipeVM;
                    RecipeVM.CurrentDataType = RecipeDataType.Other;
                    AddLog(TLog("Log_OtherInfo"), LogLevel.Info);
                    break;

                case "ALARM":
                    CollapseAllSubMenus();
                    SelectedMenu    = "ALARM";
                    SelectedSubMenu = "";
                    CurrentView = new AlarmHistoryView { DataContext = this };
                    AddLog(TLog("Log_MoveAlarm"), LogLevel.Info);
                    break;

                case "LOG":
                    if (ExecuteOpenLogWindow())
                        AddLog(TLog("Log_LogWindowOpened"), LogLevel.Info);
                    break;

                default:
                    CollapseAllSubMenus();
                    SelectedMenu = "MAIN"; 
                    CurrentView = _mainDashboardVM;
                    AddLog(TLog("Log_UnknownMenu", destination), LogLevel.Warning);
                    break;
            }

            // 차단되지 않고 정상 전환된 경우 — 마지막 화면 상태 갱신 (다음 차단 시 복원용)
            if (target != "LOG")
            {
                _confirmedMenu    = SelectedMenu;
                _confirmedSubMenu = SelectedSubMenu;
            }
        }

        /// <summary>
        /// 접히는 서브메뉴 그룹을 접습니다.
        /// 유지보수 메뉴는 2026-08-12 부터 평면이라 접을 것이 인쇄(PRINT) 하나뿐이다.
        /// </summary>
        private void CollapseAllSubMenus()
        {
            IsPrintSubMenuVisible = false;
        }

        private void ChangeUserRole(UserRole newRole)
        {
            CurrentUserRole = newRole;
            AddLog(TLog("Log_RoleChanged", newRole), LogLevel.Info);
        }

        private void OnClearLog()
        {
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                SystemLogs.Clear();
                AddLog(TLog("Log_LogCleared"), LogLevel.Info);
            });
        }

        // 종료 가능 조건 — Engineer/Admin 권한
        // 운전중에는 버튼을 활성 상태로 두고 클릭 시 MainWindow.Closing 에서 메세지로 차단
        // (왜 안 되는지 사용자가 알 수 있도록 비활성화 대신 메시지 안내 방식 채택)
        private bool CanExit() => IsEngineerMode;

        private void OnExit()
        {
            // 다이얼로그/정리는 MainWindow.Closing에서 일원화 처리
            System.Windows.Application.Current.MainWindow?.Close();
        }

        // MainWindow.Closing에서 호출 — 종료 직전 ViewModel 측 정리
        public void OnApplicationClosing()
        {
            AddLog(TLog("Log_ExitAttempt"), LogLevel.Fatal);

            // DispatcherTimer 정지 — Tick 핸들러가 VM 참조를 잡고 있어 미정지 시 GC 누수
            _fastTimer.Stop();
            _slowTimer.Stop();

            // Meteor 프린터 점유 해제(열려 있었다면 PiClosePrinter)
            _headMonitor?.Dispose();

            // 메니스커스 DMD 정지 — 랩뷰도 종료 때 "DMD Stop"(주소 0 = 0)을 보낸다
            _patternPrintVM?.ShutdownMeniscus();

            // 종료 전 램프 소등 (드라이버 정리는 App.OnExit에서 일괄 처리)
            _controller?.GetMachine()?.SetSystemStatus(MachineState.Idle);
        }

        private void OnAlarmViewModelPropertyChanged(object? sender,
            System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AlarmViewModel.HasActiveAlarm))
            {
                SyncSystemStatusWithAlarm();
                // 런 중 알람이 발생/해제되면 대시보드 시퀀스를 일시정지/재개
                _mainDashboardVM?.OnAlarmActiveChanged(_alarmVM.HasActiveAlarm);
                // 초기화 화면에서 알람이 발생하면 초기화 시퀀스를 중단(대기 후 자동 진행 방지)
                if (_alarmVM.HasActiveAlarm &&
                    CurrentView is InitializeView initView &&
                    initView.DataContext is InitializeViewModel initVm)
                    initVm.Abort();
            }
        }

        private void SyncSystemStatusWithAlarm()
        {
            this.HasActiveAlarm = _alarmVM.HasActiveAlarm;

            if (!this.HasActiveAlarm)
            {
                this.IsStandby = true;
                this.IsRunning = false;
                _controller.GetMachine().SetSystemStatus(MachineState.Standby); 
                AddLog(TLog("Log_AlarmCleared"), LogLevel.Info);
            }
            else
            {
                this.IsStandby = false;
                this.IsRunning = false;
                _controller.GetMachine().SetSystemStatus(MachineState.Alarm);   
            }
        }

        private void OnDashboardViewModelPropertyChanged(object? sender,
            System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainDashboardViewModel.IsRunning))
                SyncSystemStatusWithDashboard();
        }

        // 초기화(INITIALIZE)가 도는 중인가 — 대시보드 자동 인쇄 말고도 축이 스스로 움직이는 운전이다.
        private bool _isInitializing;

        /// <summary>
        /// 초기화 시작/끝을 알린다. 상태바·상단 경광등 그림이 실물 경광등과 같이 RUNNING(초록)이 된다.
        /// <para>예전에는 초기화가 실물 경광등만 초록으로 켜고 화면은 STANDBY(파랑) 그대로여서,
        /// 원점 복귀로 축이 움직이는 동안 화면이 "대기" 라고 말했다(2026-09-19).</para>
        /// </summary>
        public void SetInitializing(bool active)
        {
            _isInitializing = active;
            SyncSystemStatusWithDashboard();
        }

        private void SyncSystemStatusWithDashboard()
        {
            this.IsRunning = _mainDashboardVM.IsRunning || _isInitializing;

            if (this.IsRunning)
            {
                this.IsStandby = false;
                _controller.GetMachine().SetSystemStatus(MachineState.Running);  
            }
            else if (!HasActiveAlarm)
            {
                this.IsStandby = true;
                _controller.GetMachine().SetSystemStatus(MachineState.Standby);  
            }
        }

        /// <summary>초기화(INITIALIZE) 수행 시 호출 — 대시보드 오토런도 초기 상태로 리셋.</summary>
        public void ResetAutoRunForInitialize() => _mainDashboardVM?.ResetForInitialize();

        public PulseController GetController() => _controller;

        private void OnLogOut()
        {
            // Operator 상태이면 로그인 동작 — LoginWindow 띄워 권한 상승
            if (CurrentUserRole == UserRole.Operator)
            {
                var loginWin = new LoginWindow { Owner = System.Windows.Application.Current.MainWindow };
                if (loginWin.ShowDialog() == true)
                {
                    CurrentUserRole = loginWin.ResultRole;
                    AddLog(TLog("Log_LoginRole", CurrentUserRole), LogLevel.Success);
                }
                return;
            }

            // Engineer/Admin 상태이면 로그아웃 동작 — Operator 로 전환
            var result = Dialogs.Show(T("Msg_LogoutConfirm"), T("Msg_LogoutTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result == MessageBoxResult.Yes)
            {
                ChangeUserRole(UserRole.Operator);
                AddLog(TLog("Log_LogoutToOperator"), LogLevel.Info);
                SelectedMenu = "MAIN";
                ExecuteMoveWindow("MAIN");
            }
        }

        private void ExecuteToggleLanguage()
        {
            _langIndex = (_langIndex + 1) % _languages.Length;
            string next = _languages[_langIndex];

            var langFile = next switch
            {
                "KO" => "Common/Resources/Languages/ko-KR.xaml",
                "EN" => "Common/Resources/Languages/en-US.xaml",
                "JP" => "Common/Resources/Languages/ja-JP.xaml",
                _ => "Common/Resources/Languages/ko-KR.xaml"
            };

            var newDict = new ResourceDictionary
            {
                Source = new Uri(langFile, UriKind.Relative)
            };

            // ★사전을 <b>먼저</b> 갈아 끼우고 나서 CurrentLanguage 를 알린다.
            //
            //   순서가 반대면, 알림을 받아 다시 읽는 쪽(Loc.T 로 문자열을 만드는 속성들 —
            //   RecipeViewModel.SwathHint 등)이 <b>아직 안 바뀐 사전</b>을 읽는다. 그래서
            //   한국어를 골랐는데 직전 언어(일본어)가 그대로 남아 있었다(2026-10-19).
            //   XAML 의 DynamicResource 는 사전 교체 때 스스로 다시 풀려서 멀쩡했고,
            //   코드로 만든 줄만 한 걸음 뒤처져 섞여 보였다.
            var mergedDicts = System.Windows.Application.Current.Resources.MergedDictionaries;
            var existing = mergedDicts.FirstOrDefault(d =>
                d.Source?.OriginalString.Contains("Languages") == true);

            if (existing != null) mergedDicts.Remove(existing);
            mergedDicts.Add(newDict);

            CurrentLanguage = next;

            // Loc.T 로 문자열을 굳혀 둔 화면들(드랍와처·글라스뷰 등)에 "다시 풀어라" 를 알린다.
            // 이 줄이 없으면 그 화면들만 이전 언어로 남는다 — 사전은 바뀌었는데 속성이 안 바뀌어서.
            Common.Loc.RaiseLanguageChanged();

            // 언어 사전 교체 후 — Steps 의 Name (이미 번역된 캐시) 을 새 언어로 다시 풀어줘야 함.
            // 항상 살아있는 MainDashboardVM, 그리고 현재 CurrentView 에 있을 수 있는
            // SequenceViewModel / InitializeViewModel 도 함께 처리.
            _mainDashboardVM?.RefreshStepNames();

            if (CurrentView is SequenceViewModel seqVm)
            {
                seqVm.RefreshStepNames();
            }
            else if (CurrentView is InitializeView initView &&
                     initView.DataContext is InitializeViewModel initVm)
            {
                initVm.RefreshStepNames();
            }
        }

        private bool ExecuteOpenLogWindow()
        {
            // Engineer 이상 — 모든 진입 경로(메뉴/버튼)에서 차단.
            // 예전엔 Admin 전용이었으나 현장 엔지니어가 로그·리포트를 직접 봐야 해서 열었다(2026-09-14).
            // 로그 DB 를 통째로 지우는 [CLEAR ALL] 만은 Admin 에게 남긴다(LogViewModel.CanClearAll).
            if (!IsEngineerMode)
            {
                Dialogs.Show(
                    "로그 화면은 엔지니어(Engineer) 이상 권한으로만 접근할 수 있습니다.",
                    "권한 부족",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            LogVM.CanClearAll = CurrentUserRole == UserRole.Admin;

            try
            {
                // 단일 인스턴스 — 이미 떠 있으면 활성화만
                if (_logWindowView != null &&
                    System.Windows.Application.Current.Windows.Cast<Window>().Any(w => w == _logWindowView))
                {
                    LogVM.Refresh();
                    _logWindowView.Activate();
                    return true;
                }

                _logWindowView = new LogWindowView { DataContext = LogVM };

                // Owner — Application.Current.MainWindow 가 LoginWindow 일 수 있어 실제 MainWindow 검색
                var owner = System.Windows.Application.Current.Windows
                    .OfType<MainWindow>()
                    .FirstOrDefault(w => w.IsLoaded);
                if (owner != null)
                {
                    _logWindowView.Owner = owner;
                    _logWindowView.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    _logWindowView.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                _logWindowView.Closed += (_, __) => _logWindowView = null;

                LogVM.Refresh();   // 열 때마다 최신 데이터로 갱신
                _logWindowView.Show();
                return true;
            }
            catch (Exception ex)
            {
                Dialogs.Show($"로그 창을 여는 중 오류가 발생했습니다: {ex.Message}");
                return false;
            }
        }

        public void UpdateSystemStatus(bool isAlarmActive)
        {
            HasActiveAlarm = isAlarmActive;
        }
    }
}