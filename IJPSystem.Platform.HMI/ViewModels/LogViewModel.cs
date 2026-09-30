using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;
using IJPSystem.Platform.Infrastructure.Repositories;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace IJPSystem.Platform.HMI.ViewModels
{
    /// <summary>
    /// SystemLog DB(C:\Logs\SystemLog.db) 기반 로그 뷰어 VM.
    /// AlarmViewModel 과 동일한 필터/검색/Export 패턴을 따른다.
    /// </summary>
    public class LogViewModel : ViewModelBase
    {
        public ObservableCollection<SystemLogRepository.SystemLogEntry> Logs { get; } = new();

        public string[] LevelOptions { get; } =
            { "ALL", "Info", "Success", "Warning", "Error", "Fatal" };

        // ── 카테고리(Quick-Filter) 패턴 ─────────────────────────────────────
        // 모든 로그 메시지는 "[CAT] ..." 언어-중립 prefix 로 시작하며, 버튼은 그 prefix 를
        // 그대로 LIKE 매칭한다(다국어 영향 없음). 아래 목록은 실제 코드에서 쓰이는 prefix 전수:
        //   [AUTH] [NAV] [SEQ] [INITIALIZE] [PRINT] [RUN] [MOTION] [IO] [PNID] [VALVE] [PRESSURE]
        //   [MENISCUS] [VV] [VISION] [DW] [RECIPE] [WAVEFORM] [PATTERN] [ALARM]
        //   [BOOT] [CONFIG] [LOG] [LINK] [HEAD] [ComiEcat] [DASH]
        // 새 prefix 를 만들면 반드시 여기 어느 카테고리엔가 넣어야 한다. 안 그러면 ALL 에서만 보인다.
        private static readonly Dictionary<string, string[]> CategoryPatterns =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // 로그인/권한 + 화면 전환
            ["LOGIN_NAV"] = new[] { "[AUTH]", "[NAV]" },

            // 시퀀스 (AutoPrint / Initialize / 프린트 실행) + 운전 한 번의 시작·조건·결과([RUN])
            ["SEQ"]       = new[] { "[SEQ]", "[INITIALIZE]", "[PRINT]", "[RUN]" },

            // 모터 — 조그/티칭/포인트 이동/도달 오차
            ["MOTION"]    = new[] { "[MOTION]" },

            // 유체·IO 계통 — DI/DO, P&ID 밸브, 압력, 메니스커스/VV 패널
            ["IO"]        = new[] { "[IO]", "[PNID]", "[VALVE]", "[PRESSURE]", "[MENISCUS]", "[VV]" },

            // 비전 — 카메라 조작 + 드랍와처 측정
            ["VISION"]    = new[] { "[VISION]", "[DW]" },

            // 레시피/파형/패턴 — 인쇄 조건 변경 이력
            ["RECIPE"]    = new[] { "[RECIPE]", "[WAVEFORM]", "[PATTERN]" },

            // 알람 발생/해제
            ["ALARM"]     = new[] { "[ALARM]" },

            // 시스템 — 기동/설정/드라이버 링크/헤드/SDK/대시보드
            ["SYSTEM"]    = new[] { "[BOOT]", "[CONFIG]", "[LOG]", "[LINK]", "[HEAD]", "[ComiEcat]", "[DASH]" },

            // ERROR 카테고리는 Level 기반(Error + Fatal) — patterns 사용 안 함
            ["ERROR"]     = Array.Empty<string>(),
        };

        // 버튼 하이라이트는 XAML 에서 ActiveCategory 를 DataTrigger 로 직접 비교한다
        // (카테고리마다 IsCat* 속성을 두면 버튼을 추가할 때마다 속성+알림을 같이 늘려야 한다).
        private string _activeCategory = "ALL";
        public string ActiveCategory
        {
            get => _activeCategory;
            private set => SetProperty(ref _activeCategory, value);
        }

        private DateTime? _filterStartDate;
        public DateTime? FilterStartDate
        {
            get => _filterStartDate;
            set => SetProperty(ref _filterStartDate, value);
        }

        private DateTime? _filterEndDate;
        public DateTime? FilterEndDate
        {
            get => _filterEndDate;
            set => SetProperty(ref _filterEndDate, value);
        }

        private string _filterLevel = "ALL";
        public string FilterLevel
        {
            get => _filterLevel;
            set => SetProperty(ref _filterLevel, value);
        }

        private string _filterKeyword = string.Empty;
        public string FilterKeyword
        {
            get => _filterKeyword;
            set => SetProperty(ref _filterKeyword, value);
        }

        public int RecordCount => Logs.Count;

        public ICommand RefreshCommand     { get; }
        public ICommand SearchCommand      { get; }
        public ICommand ResetFilterCommand { get; }
        public ICommand ExportCsvCommand   { get; }
        public ICommand ClearAllCommand    { get; }
        public ICommand SetCategoryCommand { get; }
        public ICommand CompressLogsCommand { get; }

        /// <summary>[로그 압축]이 텍스트 로그를 며칠치 넣나. 오래된 것까지 넣으면 메일로 못 보낼 크기가 된다.</summary>
        private const int CompressRecentDays = 30;

        private bool _isCompressing;
        /// <summary>압축 중 — 버튼을 잠근다(두 번 누르면 같은 파일을 두 곳에서 쓴다).</summary>
        public bool IsCompressing
        {
            get => _isCompressing;
            private set
            {
                if (SetProperty(ref _isCompressing, value))
                    (CompressLogsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        // ── 로그 리포트 ──────────────────────────────────────────────────────
        public ICommand ReportTodayCommand { get; }
        public ICommand ReportWeekCommand  { get; }

        // ── 상세 로그 ─────────────────────────────────────────────────────────
        // 재현 안 되는 문제에 "이번엔 상세로 켜고 한 번 더 돌려 주세요" 가 되게 하는 스위치.
        // 시한부다 — 켜 둔 채 잊으면 하루 만에 총량 상한에 걸려 옛 로그가 먼저 지워진다.

        /// <summary>한 번 누르면 켜지는 시간. 두 시간이 지나면 스스로 꺼진다.</summary>
        private static readonly TimeSpan VerboseWindow = TimeSpan.FromMinutes(30);

        public ICommand ToggleVerboseCommand { get; }

        public bool IsVerbose => LoggerService.IsVerbose;

        /// <summary>버튼 글자 — 켜져 있으면 <b>언제 꺼지는지</b>까지 보인다.</summary>
        public string VerboseButtonText =>
            LoggerService.VerboseUntil is DateTime t ? $"상세 로그 ON ({t:HH:mm} 까지)" : "상세 로그";

        private void ToggleVerbose()
        {
            if (LoggerService.IsVerbose) LoggerService.DisableVerbose(SessionUser.Tag);
            else                         LoggerService.EnableVerbose(VerboseWindow, SessionUser.Tag);

            RefreshVerboseUi();
            Refresh();
        }

        // ★스스로 꺼지는 스위치라서 화면도 스스로 따라와야 한다.
        //   예전에는 누를 때만 갱신해, 시한이 지나도 버튼이 주황색 "ON (14:19 까지)" 로 남아 있었다.
        //   그 상태에서 끄려고 누르면 내부는 이미 OFF 라 <b>다시 켜진다</b> — 끄려다 켜는 셈이다.
        //   여기서 IsVerbose 를 읽는 것은 만료를 알아채는 역할도 한다(로그에 OFF 줄이 남는다).
        private readonly System.Windows.Threading.DispatcherTimer _verboseTick =
            new() { Interval = TimeSpan.FromSeconds(20) };

        private void RefreshVerboseUi()
        {
            OnPropertyChanged(nameof(IsVerbose));
            OnPropertyChanged(nameof(VerboseButtonText));
        }

        /// <summary>리포트가 읽을 로그 총량 상한. x86 이라 로그를 문자열로 올리면 크기의 두 배 넘게 먹는다.</summary>
        private const long ReportMaxBytes = 150L * 1024 * 1024;
        /// <summary>C:\Logs\Report 에 리포트를 며칠 남기나.</summary>
        private const int ReportKeepDays = 30;

        private bool _isReporting;
        /// <summary>리포트 만드는 중 — 두 버튼을 같이 잠근다.</summary>
        public bool IsReporting
        {
            get => _isReporting;
            private set
            {
                if (!SetProperty(ref _isReporting, value)) return;
                (ReportTodayCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (ReportWeekCommand  as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        /// <summary>운전 중인가 — MainViewModel 이 넣어 준다. 운전 중에는 리포트를 막는다.</summary>
        public Func<bool>? IsOperationRunning { get; set; }

        private bool _canClearAll;
        /// <summary>[CLEAR ALL] — 로그 DB 전체 삭제라 Admin 만. 로그 창 자체는 Engineer 도 연다.</summary>
        public bool CanClearAll
        {
            get => _canClearAll;
            set
            {
                if (SetProperty(ref _canClearAll, value))
                    (ClearAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        public LogViewModel()
        {
            RefreshCommand     = new RelayCommand(_ => Refresh());
            SearchCommand      = new RelayCommand(_ => Refresh());
            ResetFilterCommand = new RelayCommand(_ => ResetFilters());
            ExportCsvCommand   = new RelayCommand(_ => ExportCsv());
            ClearAllCommand    = new RelayCommand(_ => ClearAll(), _ => CanClearAll);
            CompressLogsCommand = new RelayCommand(async _ => await CompressLogsAsync(), _ => !IsCompressing);
            ReportTodayCommand = new RelayCommand(async _ => await MakeReportAsync(1), _ => !IsReporting);
            ReportWeekCommand  = new RelayCommand(async _ => await MakeReportAsync(7), _ => !IsReporting);
            ToggleVerboseCommand = new RelayCommand(_ => ToggleVerbose());
            SetCategoryCommand = new RelayCommand(p =>
            {
                ActiveCategory = (p as string) ?? "ALL";
                Refresh();
            });

            // 상세 로그가 시한이 지나 스스로 꺼진 것을 화면이 따라가게 한다. 이 VM 은 앱과 수명이
            // 같은 단일 인스턴스라(MainViewModel 의 LogVM) 멈출 자리를 따로 두지 않는다.
            _verboseTick.Tick += (_, __) => RefreshVerboseUi();
            _verboseTick.Start();
        }

        public void Refresh()
        {
            string?   lvl      = string.Equals(FilterLevel, "ALL", StringComparison.OrdinalIgnoreCase)
                                 ? null : FilterLevel;
            string[]? levels   = null;
            string[]? patterns = null;

            // FilterEndDate 는 날짜만 선택되므로 23:59:59 까지 포함시킴
            DateTime? toInclusive = FilterEndDate?.Date.AddDays(1).AddTicks(-1);

            // ERROR 카테고리는 Level 기반(Error + Fatal). 이 경우 LEVEL 콤보 필터는 무시.
            if (string.Equals(ActiveCategory, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                levels = new[] { "Error", "Fatal" };
                lvl = null;
            }
            else if (!string.Equals(ActiveCategory, "ALL", StringComparison.OrdinalIgnoreCase) &&
                     CategoryPatterns.TryGetValue(ActiveCategory, out var arr) &&
                     arr.Length > 0)
            {
                patterns = arr;
            }

            var rows = SystemLogRepository.Query(
                from:     FilterStartDate?.Date,
                to:       toInclusive,
                level:    lvl,
                levels:   levels,
                keyword:  FilterKeyword,
                patterns: patterns);

            Logs.Clear();
            foreach (var r in rows) Logs.Add(r);
            OnPropertyChanged(nameof(RecordCount));
        }

        private void ResetFilters()
        {
            FilterStartDate = null;
            FilterEndDate   = null;
            FilterLevel     = "ALL";
            FilterKeyword   = string.Empty;
            ActiveCategory  = "ALL";
            Refresh();
        }

        private void ExportCsv()
        {
            if (Logs.Count == 0)
            {
                Dialogs.Show("내보낼 로그가 없습니다.", "Export",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                if (!Directory.Exists(AppConstants.LogFolder))
                    Directory.CreateDirectory(AppConstants.LogFolder);

                string fileName = $"SystemLog_{DateTime.Now.ToFileStamp()}.csv";
                string path     = Path.Combine(AppConstants.LogFolder, fileName);

                var sb = new StringBuilder();
                sb.AppendLine("Time,Level,Message");
                foreach (var l in Logs)
                {
                    string msg = (l.Message ?? "").Replace("\"", "\"\"");
                    sb.AppendLine($"{l.Time:yyyy-MM-dd HH:mm:ss.fff},{l.Level},\"{msg}\"");
                }
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);

                Dialogs.Show($"내보냈습니다:\n{path}", "Export",
                                MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Dialogs.Show($"내보내기 실패:\n{ex.Message}", "Export",
                                MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 원격 분석용 묶음을 zip 으로 만든다(<see cref="Services.LogPackage"/>).
        /// 수십 MB 를 읽고 압축하므로 백그라운드에서 돌린다 — 화면이 멈추면 운전 중 조작을 막는다.
        /// </summary>
        private async System.Threading.Tasks.Task CompressLogsAsync()
        {
            string machine = IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current?.MachineNo?.Trim() ?? "";
            string name = $"IJPSystem_{(machine.Length > 0 ? machine + "_" : "")}로그_{DateTime.Now:yyyyMMdd_HHmm}.zip";

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title            = "로그 압축 — 저장할 위치",
                Filter           = "ZIP (*.zip)|*.zip",
                FileName         = name,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            };
            if (dlg.ShowDialog() != true) return;

            IsCompressing = true;
            try
            {
                string path = dlg.FileName;
                var result = await System.Threading.Tasks.Task.Run(
                    () => Services.LogPackage.Create(path, CompressRecentDays));

                LoggerService.WriteToFile("INFO",
                    $"[LOG] 로그 압축{SessionUser.Tag} — {path} · {result.Files}개 · 원본 {result.Bytes / 1024.0 / 1024:F1}MB" +
                    (result.Skipped.Count > 0 ? $" · 빠진 파일 {result.Skipped.Count}개" : ""));

                long zipBytes = new FileInfo(path).Length;
                string skippedNote = result.Skipped.Count == 0 ? ""
                    : $"\n\n빠진 파일 {result.Skipped.Count}개 — 압축 안의 info.txt 끝에 이유가 적혀 있습니다.";
                Dialogs.Show(
                    $"로그를 압축했습니다.\n\n{path}\n\n파일 {result.Files}개 · {zipBytes / 1024.0 / 1024:F1}MB" +
                    $"\n(텍스트 로그는 최근 {CompressRecentDays}일, 비전 이미지는 넣지 않았습니다){skippedNote}",
                    "로그 압축", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoggerService.WriteException("[LOG] 로그 압축 실패", ex);
                Dialogs.Show($"로그 압축에 실패했습니다.\n\n{ExceptionText.Summary(ex)}", "로그 압축",
                             MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsCompressing = false;
            }
        }

        /// <summary>
        /// C:\Logs 의 최근 <paramref name="days"/>일 로그로 HTML 리포트를 만들어 브라우저로 연다
        /// (<see cref="LogReportBuilder"/> — 개발 PC 의 Tools/LogReport 와 같은 코드).
        ///
        /// <para>차트는 HMI 가 아니라 브라우저가 그린다. 제어 PC 는 Skia 글꼴 경로가 깨져 있고
        /// x86 주소공간도 빠듯해서다. 읽기·분석은 백그라운드, 운전 중에는 막는다.</para>
        /// </summary>
        private async System.Threading.Tasks.Task MakeReportAsync(int days)
        {
            if (IsOperationRunning?.Invoke() == true)
            {
                Dialogs.Show("운전 중에는 리포트를 만들 수 없습니다.\n운전이 끝난 뒤 다시 눌러 주세요.",
                             "로그 리포트", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsReporting = true;
            try
            {
                var cfg = IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current;
                string machineNo = cfg?.MachineNo?.Trim() ?? "";
                var opt = new LogReportOptions
                {
                    Days         = days,
                    MaxBytes     = ReportMaxBytes,
                    MachineLabel = $"{cfg?.MachineType} {(machineNo.Length > 0 ? machineNo + "호기" : "")}".Trim(),
                    AlarmHistoryDb = PathUtils.GetConfigPath(AppConstants.AlarmHistoryDb),   // 알람 통계는 최근 30일
                };
                string dir = Path.Combine(AppConstants.LogFolder, "Report");

                var result = await System.Threading.Tasks.Task.Run(() =>
                {
                    var sources = LogReportBuilder.Collect(new[] { AppConstants.LogFolder }, opt);
                    if (sources.Count == 0) return null;
                    LogReportBuilder.PurgeOld(dir, ReportKeepDays);
                    return LogReportBuilder.Generate(sources, Path.Combine(dir, LogReportBuilder.DefaultFileName(sources)), opt);
                });

                if (result == null)
                {
                    Dialogs.Show($"{AppConstants.LogFolder} 에 읽을 로그(yyyy-MM-dd.txt)가 없습니다.",
                                 "로그 리포트", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                LoggerService.WriteToFile("INFO",
                    $"[LOG] 로그 리포트{SessionUser.Tag} — {result.OutputPath} · 로그 {result.FileCount}개 · {result.LineCount:N0}줄");

                // explorer 를 거쳐 연다 — 앱이 관리자 권한이라 브라우저를 직접 띄우면 관리자 브라우저가 된다.
                System.Diagnostics.Process.Start("explorer.exe", $"\"{result.OutputPath}\"");
            }
            catch (Exception ex)
            {
                LoggerService.WriteException("[LOG] 로그 리포트 실패", ex);
                Dialogs.Show($"로그 리포트를 만들지 못했습니다.\n\n{ExceptionText.Summary(ex)}", "로그 리포트",
                             MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsReporting = false;
            }
        }

        private void ClearAll()
        {
            var result = Dialogs.Show(
                "DB 의 모든 시스템 로그를 삭제합니다.\n계속하시겠습니까?\n\n(.txt 일별 파일은 삭제되지 않습니다)",
                "Clear System Log",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) return;

            SystemLogRepository.DeleteAll();
            Refresh();
        }
    }
}
