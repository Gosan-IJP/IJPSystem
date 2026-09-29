using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Domain.Models.Motion;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.HMI;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.HMI.Views;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Repositories;
using static IJPSystem.Platform.HMI.Common.Loc;
using MachineKeys = IJPSystem.Platform.Infrastructure.Config.MachineSettingsStore.Keys;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace IJPSystem.Platform.HMI.ViewModels
{
    
    public enum RecipeDataType
    {
        Motor, Teach, Other
    }

    public class RecipeViewModel : ViewModelBase, Application.Motion.IActiveRecipeSource
    {
        /// <summary>레시피 DB 의 유일한 출입구 — 티칭·글라스·비교 화면도 이것을 같이 쓴다.</summary>
        public RecipeRepository Repository { get; }
        private readonly Action<string, LogLevel> _addLogAction;
        private readonly Action<string>? _raiseAlarm;
        private bool _isLoading = false;

        
        private ObservableCollection<TeachingPoint> _teachingPoints = new();
        public ObservableCollection<TeachingPoint> TeachingPoints
        {
            get => _teachingPoints;
            private set => SetProperty(ref _teachingPoints, value);
        }

        private string _activeRecipeName = string.Empty;
        public string ActiveRecipeName
        {
            get => _activeRecipeName;
            set
            {
                if (SetProperty(ref _activeRecipeName, value))
                    RaiseDeleteCanExecute();
            }
        }

        // ── 적용된 레시피 snapshot ──
        // APPLY 시점에 DB → 메모리로 복사. 시퀀스는 이 snapshot만 참조하므로
        // 편집 중인 레시피(저장만 된 것)는 시퀀스에 영향 주지 않음.
        // 1) 포인트: PointName → (AxisName → PosValue) (IsUsed=1 만)
        // 2) 모션 프로파일: AxisNo → MotionDetailConfig (Move/Jog/Printing 속도·가감속)
        private readonly Dictionary<string, Dictionary<string, double>> _activePointsSnapshot
            = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MotionDetailConfig> _activeMotionConfigSnapshot
            = new(StringComparer.OrdinalIgnoreCase);

        // 활성(APPLY된) 레시피의 프린팅수(Swath)/헤드길이 — 오토프린트 시퀀스 생성에 사용
        // ActiveSwath 는 하단 네비게이터 표시에 바인딩되므로 값 변경 시 알림(반응형).
        private int _activeSwath = 1;
        public int ActiveSwath { get => _activeSwath; private set => SetProperty(ref _activeSwath, value); }
        /// <summary>
        /// 활성 레시피의 스와스 간격[mm] = 노즐 피치 × 열당 노즐 수 × 칩 수.
        ///
        /// <para><b>Recipes.HeadLength 가 아니다</b>(2026-09-03 사용자 결정). 건너뛰는 거리는
        /// 노즐이 실제로 덮은 폭이어야 하는데, [헤드 길이]는 사양서 치수라 헤드를 바꾸면
        /// 둘이 어긋난다. 화면의 [총 노즐 수] 옆에 같은 값이 떠 있다 — 두 곳이 같은 식을 쓴다.</para>
        /// </summary>
        public double ActiveSwathPitchMm { get; private set; } = 0;

        // 활성 레시피의 프린팅 방향(0=단방향, 1=양방향). 하단 상태바 표기 + 오토프린트 시퀀스 생성에 사용.
        private int _activePrintDirection = 1;   // 기본 양방향(현행 동작)
        public int ActivePrintDirection { get => _activePrintDirection; private set => SetProperty(ref _activePrintDirection, value); }
        // 표기용 — 하단 상태바 바인딩(언어전환 시 갱신되도록 CurrentLanguage 변경도 알림).
        public string ActivePrintDirectionText =>
            Common.Loc.T(_activePrintDirection == 1 ? "Opt_Bidirectional" : "Opt_Unidirectional");

        // 활성 레시피의 자동 정렬 사용 여부(0=사용, 1=미사용). 상태바 표기 + 인쇄 시퀀스 생성에 사용.
        //
        // 편집 중인 값(AutoAlignIndex)이 아니라 <b>APPLY 된 값</b>을 쓴다 — 인쇄가 도는 기준은
        // 화면에서 만지고 있는 레시피가 아니라 장비에 적용된 레시피다.
        private int _activeAutoAlign;            // 기본 0(사용) — 컬럼이 없던 레시피의 현행 동작
        public int ActiveAutoAlign
        {
            get => _activeAutoAlign;
            private set
            {
                if (SetProperty(ref _activeAutoAlign, value))
                {
                    OnPropertyChanged(nameof(ActiveAutoAlignEnabled));
                    OnPropertyChanged(nameof(ActiveAutoAlignText));
                }
            }
        }

        /// <summary>적용된 레시피가 자동 정렬을 쓰는가. 인쇄 시퀀스가 이 값을 본다.</summary>
        public bool ActiveAutoAlignEnabled => _activeAutoAlign == 0;

        /// <summary>상태바 표기 — 언어 전환에도 따라간다.</summary>
        public string ActiveAutoAlignText => Common.Loc.T(_activeAutoAlign == 0 ? "Opt_Used" : "Opt_NotUsed");

        // 활성 레시피의 운전 모드(0=Dry Run, 1=Print Run). 인쇄 시퀀스 생성이 이 값을 본다.
        // AutoAlign 과 같은 이유로 편집값이 아니라 APPLY 된 값을 쓴다.
        private int _activeRunMode;              // 기본 0(Dry Run) — 컬럼이 없던 레시피의 현행 동작
        public int ActiveRunMode
        {
            get => _activeRunMode;
            private set
            {
                if (SetProperty(ref _activeRunMode, value))
                {
                    OnPropertyChanged(nameof(ActiveIsPrintRun));
                    OnPropertyChanged(nameof(ActiveIsDryRun));
                    OnPropertyChanged(nameof(ActiveRunModeText));
                }
            }
        }

        /// <summary>적용된 레시피가 실제로 인쇄하는가. <b>인쇄 명령을 낼지 말지를 이 값이 정한다.</b></summary>
        public bool ActiveIsPrintRun => _activeRunMode == 1;

        /// <summary>
        /// 드라이런인가 — 메인화면 상시 배너 조건.
        ///
        /// <para>꺼져 있는 상태가 눈에 안 보이면 그게 사고다. "인쇄를 눌렀는데 안 찍힌다" 를
        /// 장비 고장으로 의심하기 전에 화면이 먼저 말해야 한다.</para>
        /// </summary>
        public bool ActiveIsDryRun => _activeRunMode == 0;

        /// <summary>상태바 표기 — 언어 전환에도 따라간다.</summary>
        public string ActiveRunModeText => Common.Loc.T(_activeRunMode == 1 ? "Opt_PrintRun" : "Opt_DryRun");

        public IReadOnlyDictionary<string, double>? GetActivePoint(string pointName) =>
            _activePointsSnapshot.TryGetValue(pointName, out var dict) ? dict : null;

        public MotionDetailConfig? GetActiveMotionConfig(string axisNo) =>
            _activeMotionConfigSnapshot.TryGetValue(axisNo, out var cfg) ? cfg : null;

        // 활성 레시피의 모든 사용 포인트(IsUsed=1) + 모션 프로파일을 DB에서 한 번에 읽어 snapshot 갱신
        public void RefreshActivePointsSnapshot()
        {
            _activePointsSnapshot.Clear();
            _activeMotionConfigSnapshot.Clear();
            ActiveSwath = 1;
            ActiveSwathPitchMm = 0;
            ActivePrintDirection = 1;
            ActiveAutoAlign = 0;
            ActiveRunMode = 0;   // 적용된 레시피가 없으면 잉크를 내지 않는 쪽이 안전하다
            OnPropertyChanged(nameof(ActivePrintDirectionText));
            OnPropertyChanged(nameof(ActiveAutoAlignText));
            if (string.IsNullOrEmpty(_activeRecipeName)) return;

            try
            {
                // 프린팅수(Swath) / 스와스 간격 — 활성 레시피 기준.
                // 간격은 저장된 HeadLength 가 아니라 노즐 피치 × 총 노즐 수로 계산한다
                // (SwathPitchMm 과 같은 식 — 화면과 시퀀스가 갈리면 안 된다).
                var head = Repository.GetHeader(_activeRecipeName);
                ActiveSwath = head?.Swath ?? 1;

                double pitchUm = head?.NozzlePitchUm     ?? 0;
                int    perRow  = head?.HeadNozzlesPerRow ?? 0;
                int    chips   = head?.HeadChipCount     ?? 1;
                ActiveSwathPitchMm = pitchUm > 0 && perRow > 0
                    ? pitchUm * perRow * Math.Max(1, chips) / 1000.0
                    : 0;
                ActivePrintDirection = head?.PrintDirection ?? 1;
                ActiveAutoAlign      = head?.AutoAlign ?? 0;
                ActiveRunMode        = head?.RunMode ?? 0;
                OnPropertyChanged(nameof(ActivePrintDirectionText));
                OnPropertyChanged(nameof(ActiveAutoAlignText));
                OnPropertyChanged(nameof(ActiveRunModeText));

                // 1) 포인트 (사용 축만)
                foreach (var p in Repository.GetPoints(_activeRecipeName, usedOnly: true))
                {
                    if (!_activePointsSnapshot.TryGetValue(p.PointName, out var dict))
                    {
                        dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        _activePointsSnapshot[p.PointName] = dict;
                    }
                    dict[p.AxisName] = p.PosValue;
                }

                // 2) 모션 프로파일 (AxisNo 기준)
                foreach (var m in Repository.GetMotors(_activeRecipeName))
                    _activeMotionConfigSnapshot[m.AxisNo] = m.Config;

                _addLogAction?.Invoke(
                    $"[RECIPE] '{_activeRecipeName}' snapshot 갱신 — {_activePointsSnapshot.Count} points / {_activeMotionConfigSnapshot.Count} motors",
                    LogLevel.Info);
            }
            catch (Exception ex)
            {
                _addLogAction?.Invoke($"[RECIPE] snapshot 로드 실패: {ex.Message}", LogLevel.Error);
            }
        }
        private string _currentLanguage = "KO";

        /// <summary>
        /// 화면 언어(KO/EN/JP). 상단 [언어] 버튼이 사전을 갈아 끼운 뒤 여기에도 넣어 준다.
        ///
        /// <para><b>여기서 다시 알려 줘야 하는 것</b>: XAML 의 <c>DynamicResource</c> 는 사전이
        /// 바뀌면 스스로 다시 읽지만, <b>ViewModel 이 문자열을 만들어 주는 칸</b>은 알림이 없으면
        /// 옛 언어 그대로 남는다. 그러면 한 화면에 두 언어가 섞여 번역이 빠진 것처럼 보인다.</para>
        /// </summary>
        public string CurrentLanguage
        {
            get => _currentLanguage;
            set
            {
                if (!SetProperty(ref _currentLanguage, value)) return;

                OnPropertyChanged(nameof(SwathHint));
                OnPropertyChanged(nameof(ActivePrintDirectionText));
                RefreshHeadCfgWarning();   // 경고문도 선택 언어를 따라가야 한다
            }
        }
        #region Properties
        private ObservableCollection<string> _recipeNames = new();
        public ObservableCollection<string> RecipeNames
        {
            get => _recipeNames;
            set => SetProperty(ref _recipeNames, value);
        }

        private string _selectedRecipeName = string.Empty;
        public string SelectedRecipeName
        {
            get => _selectedRecipeName;
            set
            {
                // 1. 같은 이름을 클릭했으면 무시
                if (_selectedRecipeName == value) return;

                // 2. 수정 중(IsDirty)이라면 사용자에게 물어보기
                if (IsDirty)
                {
                    var result = Dialogs.Show(
                        T("Msg_RecipeDirtyConfirm", _selectedRecipeName),
                        T("Msg_RecipeDirtyTitle"),
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.Yes)
                    {
                        // 사용자가 '예'를 누르면 현재 데이터를 저장함
                        ExecuteSaveRecipe();
                    }
                    else if (result == MessageBoxResult.Cancel)
                    {
                        // '취소'를 누르면 리스트 선택이 바뀌지 않도록 UI에 알림 (이전 값 유지)
                        OnPropertyChanged(nameof(SelectedRecipeName));
                        return;
                    }
                    // '아니오'를 누르면 저장하지 않고 그냥 다음 레시피로 넘어감
                }

                // 3. 실제 값 변경 및 데이터 로드
                _selectedRecipeName = value;
                OnPropertyChanged(nameof(SelectedRecipeName));
                RaiseDeleteCanExecute();

                if (!string.IsNullOrEmpty(value))
                {
                    LoadAllRecipeData(value); // 기존 데이터 로드 메서드 호출
                    IsDirty = false;          // 새로운 레시피를 불러왔으므로 초기화
                }
            }
        }
        private bool _isDirty;
        public bool IsDirty
        {
            get => _isDirty;
            set
            {
                if (_isLoading && value == true) return;
                if (_isDirty != value)
                {
                    _isDirty = value;
                    OnPropertyChanged(nameof(IsDirty)); // UI 갱신 신호
                }
            }
        }

        private RecipeDataType _currentDataType = RecipeDataType.Motor;
        public RecipeDataType CurrentDataType
        {
            get => _currentDataType;
            set => SetProperty(ref _currentDataType, value);
        }

        private int _purgeTime;
        public int PurgeTime
        {
            get => _purgeTime;
            set
            {
                int clamped = Math.Max(0, Math.Min(60, value));
                if (SetProperty(ref _purgeTime, clamped) && !_isLoading)
                    IsDirty = true;
            }
        }

        /// <summary>
        /// 운전 모드 — 기본 설정 콤보박스(0=Dry Run, 1=Print Run)에 SelectedIndex 로 바인딩.
        ///
        /// <para><b>Dry Run</b> 은 모션·진공·정렬만 돌리고 <b>잉크를 내지 않는다</b>. 커미셔닝에서
        /// 사이클을 통째로 확인할 때 쓴다. <b>Print Run</b> 이라야 인쇄 명령이 나간다.</para>
        ///
        /// <para><b>기본은 Dry Run</b> — 지금까지 오토런에 인쇄 동작이 아예 없었으므로 그것이 현행
        /// 동작이다. 기본을 Print Run 으로 두면 업데이트만 했을 뿐인데 다음 운전에서 잉크가 나간다.</para>
        ///
        /// <para>★레시피에 저장되는 값이라 <b>꺼 둔 채 저장하면 조용히 안 찍힌다</b>. 그래서 활성
        /// 레시피가 Dry Run 이면 메인화면에 상시 표시해야 한다(<see cref="ActiveRunModeText"/>).</para>
        /// </summary>
        private int _runModeIndex;              // 0=Dry Run, 1=Print Run
        public int RunModeIndex
        {
            get => _runModeIndex;
            set
            {
                int clamped = Math.Max(0, Math.Min(1, value));
                if (SetProperty(ref _runModeIndex, clamped) && !_isLoading)
                    IsDirty = true;
                OnPropertyChanged(nameof(IsDryRun));
                OnPropertyChanged(nameof(IsPrintRun));
            }
        }

        /// <summary>
        /// 편집 중인 값이 Dry Run 인가 — <b>프린팅수 입력 활성 조건</b>.
        ///
        /// <para>Print Run 에서는 스와스 수를 사람이 정하지 않는다. 인쇄 데이터의 폭이 몇 번
        /// 나눠 찍어야 하는지를 이미 정하고 있어서, 그와 다른 수를 손으로 넣으면 그림이
        /// 잘리거나 겹친다. 드라이런은 데이터가 없으니 몇 번 왕복할지 사람이 정한다.</para>
        /// </summary>
        public bool IsDryRun => _runModeIndex == 0;

        /// <summary>Print Run 인가 — 프린팅수를 왜 못 만지는지 알리는 안내문의 표시 조건.</summary>
        public bool IsPrintRun => _runModeIndex == 1;

        // 프린팅수(Swath) — 기타정보 화면 콤보박스(1~5)에 바인딩
        public int[] SwathOptions { get; } = { 1, 2, 3, 4, 5 };

        private int _swathCount = 1;
        public int SwathCount
        {
            get => _swathCount;
            set
            {
                int clamped = Math.Max(1, Math.Min(5, value));
                if (SetProperty(ref _swathCount, clamped) && !_isLoading)
                    IsDirty = true;
            }
        }

        /// <summary>
        /// Head 길이[mm] — 사양서 치수. <b>화면에서는 뺐다(2026-09-20).</b>
        ///
        /// <para>어디에서도 읽지 않는데 입력칸으로 있으면 인쇄에 쓰이는 값으로 읽힌다. 스와스 간격은
        /// 이 값이 아니라 노즐 피치 × 열당 노즐 수 × 칩 수로 낸다 — <see cref="ActiveSwathPitchMm"/>.</para>
        ///
        /// <para>속성과 DB 컬럼은 남겨 둔다. 지우면 기존 레시피에 적혀 있던 값이 다음 저장에서
        /// 함께 사라진다. 지금은 읽고 그대로 다시 쓰기만 한다.</para>
        /// </summary>
        private double _headLength;
        public double HeadLength
        {
            get => _headLength;
            set
            {
                double clamped = Math.Max(0, value);
                if (SetProperty(ref _headLength, clamped) && !_isLoading)
                    IsDirty = true;
            }
        }

        // 프린팅 방향 — 기타정보 화면 콤보박스(0=단방향, 1=양방향)에 SelectedIndex 로 바인딩
        private int _printDirectionIndex = 1;   // 0=단방향(Unidirectional), 1=양방향(Bidirectional) — 기본 양방향
        public int PrintDirectionIndex
        {
            get => _printDirectionIndex;
            set
            {
                int clamped = Math.Max(0, Math.Min(1, value));
                if (SetProperty(ref _printDirectionIndex, clamped) && !_isLoading)
                    IsDirty = true;
            }
        }

        /// <summary>
        /// 자동 정렬을 쓸지 — 기본 설정 콤보박스(0=사용, 1=미사용)에 SelectedIndex 로 바인딩.
        ///
        /// <para><b>레시피에 딸리는 이유</b>: 피듀셜 마크가 없는 글라스도 있다. 장비 설정으로
        /// 두면 그런 품종을 걸 때마다 사람이 껐다 켜야 하고, 켜 놓은 채 걸면 마크를 못 찾아
        /// 인쇄가 멈춘다. 품종이 정하는 값이니 품종과 함께 저장한다.</para>
        ///
        /// <para>기본은 <b>사용</b> — 이 컬럼이 없던 기존 레시피의 현행 동작을 그대로 둔다.</para>
        /// </summary>
        private int _autoAlignIndex;            // 0=사용(Used), 1=미사용(Not used)
        public int AutoAlignIndex
        {
            get => _autoAlignIndex;
            set
            {
                int clamped = Math.Max(0, Math.Min(1, value));
                if (SetProperty(ref _autoAlignIndex, clamped) && !_isLoading)
                {
                    IsDirty = true;
                    OnPropertyChanged(nameof(AutoAlignEnabled));
                }
            }
        }

        /// <summary>자동 정렬을 쓰는가. 이 뜻을 콤보박스 인덱스로 읽는 곳이 없게 한 자리에 둔다.</summary>
        public bool AutoAlignEnabled => AutoAlignIndex == 0;

        // ── 노즐 정보 (헤드 사양) ─────────────────────────────────────────────
        // <b>레시피에 딸린다</b>(2026-08-13 변경). 장비 하나로 여러 헤드를 갈아 쓰므로,
        // 헤드는 장비가 아니라 "이 제품을 이 헤드로 찍는다" 는 선택이다.
        //
        // 예전에는 장비 설정(MachineSettings)에만 뒀다. 그러면 헤드를 바꿀 때마다 손으로 고쳐야
        // 했고, 지난 레시피가 어떤 헤드로 찍힌 것인지 기록이 남지 않았다.
        //
        // 다만 읽는 쪽 중 SpitService 는 Infrastructure 계층이라 레시피 DB 를 못 본다. 그래서
        // 활성 레시피의 헤드를 MachineSettings 로 비춰 준다(ApplyHeadSpecToMachine) —
        // 즉 MachineSettings 는 이제 "장비 고정값" 이 아니라 <b>지금 물린 헤드</b>를 뜻한다.

        private static MachineSettingsStore Machine =>
            IJPSystem.Platform.Infrastructure.Config.MachineSettings.Current;

        private string _headName = "";
        /// <summary>
        /// 헤드 이름(예: <c>EPSON-S3200</c>). 표시·기록용 — 계산에는 쓰지 않는다.
        ///
        /// <para>영문 대문자로 정규화한다. 화면 입력은 <c>CharacterCasing</c> 이 이미 대문자로
        /// 바꾸지만, <b>붙여넣기와 옛 레시피 값</b>은 그 길로 오지 않는다 — 여기서 한 번 더 맞춰야
        /// 같은 헤드가 대소문자만 다른 두 이름으로 갈리지 않는다.</para>
        /// </summary>
        public string HeadName
        {
            get => _headName;
            set
            {
                string v = (value ?? "").Trim().ToUpperInvariant();
                if (SetProperty(ref _headName, v) && !_isLoading) IsDirty = true;
            }
        }

        // ── 헤드 종류 ─────────────────────────────────────────────────────────
        // 장비 하나로 헤드를 갈아 쓰므로 종류도 레시피의 것이다. [적용] 을 누르는 순간이 곧 교체다.

        private string _headType = "";

        /// <summary>
        /// 헤드 종류(<c>EPSON_S800</c> / <c>EPSON_S3200</c> …). <b>배치를 고르는 기준</b>이다.
        ///
        /// <para>고르면 그 헤드의 <b>도면값이 아래 칸에 채워진다</b> — 칩 수·열 수·열당 노즐 수·
        /// 피치·총 노즐 수·폭. 여섯 칸을 손으로 맞추다 하나만 틀리면 화면과 인쇄가 갈리는데,
        /// 화면에는 아무 표시가 없다. 채워진 뒤 고쳐도 된다(특수 구성).</para>
        ///
        /// <para>비워 두면 종전대로 <b>칩 수로</b> 배치를 판단한다 — 이 칸이 없던 옛 레시피가
        /// 그대로 돌아야 한다.</para>
        /// </summary>
        public string HeadType
        {
            get => _headType;
            set
            {
                string v = (value ?? "").Trim();
                if (!SetProperty(ref _headType, v)) return;

                if (!_isLoading)
                {
                    IsDirty = true;
                    ApplyHeadDefaults(v);

                    // [헤드명] 칸은 화면에서 뺐다(2026-09-29) — 헤드 종류를 고르는데 이름을 또
                    // 적게 하면 둘이 어긋날 수 있고, 어긋나면 로그·레시피 기록이 서로 다른
                    // 헤드를 가리킨다. 이제 종류가 이름을 정한다(DB 컬럼은 그대로 남는다).
                    if (v.Length > 0)
                        HeadName = IJPSystem.Platform.Infrastructure.Config.HeadCatalog.Find(v)?.Name ?? v;
                }
                OnPropertyChanged(nameof(UsesChips));
                RefreshHeadCfgWarning();
            }
        }

        /// <summary>고를 수 있는 헤드 목록. 목록에 없는 이름도 손으로 넣을 수 있다.</summary>
        public IReadOnlyList<string> HeadTypeOptions =>
            IJPSystem.Platform.Infrastructure.Config.HeadCatalog.Names;

        /// <summary>
        /// 칩 관련 칸이 이 헤드에 뜻이 있는가 — 칩 없는 헤드에서 [칩 겹침] 을 물으면
        /// 무엇을 고르든 아무 일도 일어나지 않는데 화면은 고르라고 한다.
        /// </summary>
        public bool UsesChips =>
            IJPSystem.Platform.Infrastructure.Config.HeadCatalog.Find(_headType)?.UsesChips
            ?? ChipCount > 1;

        /// <summary>
        /// 고른 헤드의 도면값을 칸에 채운다. 모르는 이름이면 <b>아무것도 건드리지 않는다</b> —
        /// 목록에 없는 헤드를 손으로 적어 넣는 길을 막지 않기 위해서다.
        /// </summary>
        private void ApplyHeadDefaults(string name)
        {
            var e = IJPSystem.Platform.Infrastructure.Config.HeadCatalog.Find(name);
            if (e == null) return;

            NozzleCount   = e.NozzleCount;
            NozzleRows    = e.Rows;
            NozzlesPerRow = e.NozzlesPerRow;
            NozzlePitchUm = e.InRowPitchUm;
            ChipCount     = e.ChipCount;
            HeadWidthMm   = e.HeadWidthMm;

            _addLogAction?.Invoke(
                $"[RECIPE] 헤드 {e.Name} 기본값을 채웠습니다 — 노즐 {e.NozzleCount} · 칩 {e.ChipCount} · " +
                $"열 {e.Rows} × {e.NozzlesPerRow} · 피치 {e.InRowPitchUm:F3}µm · 폭 {e.HeadWidthMm:F3}mm. " +
                "[저장] 해야 남습니다.", LogLevel.Info);
        }

        private string _meteorConfigPath = "";

        /// <summary>
        /// 이 헤드가 쓸 PCC 엔진 설정(.cfg). 비우면 <c>AppConfig.json</c> 의 값을 쓴다.
        ///
        /// <para>★엔진은 cfg 를 <b>뜰 때 한 번</b> 읽는다 — 바꾸고 [적용] 해도 <b>앱을 다시 띄워야</b>
        /// 실제 헤드가 바뀐다. 운전 중 교체는 아직 없다.</para>
        /// </summary>
        public string MeteorConfigPath
        {
            get => _meteorConfigPath;
            set
            {
                string v = (value ?? "").Trim();
                if (!SetProperty(ref _meteorConfigPath, v)) return;
                if (!_isLoading) IsDirty = true;
                RefreshHeadCfgWarning();
            }
        }

        private static IReadOnlyList<string>? _meteorConfigOptions;

        /// <summary>
        /// 고를 수 있는 .cfg 목록 — <c>Config</c> 폴더 아래에 실제로 있는 파일만 담는다.
        ///
        /// <para>경로를 손으로 적게 두면 오타가 조용히 넘어간다: 파일이 없으면 헤드가 말없이
        /// 가상으로 떨어져, 인쇄가 도는 것처럼 보이는데 잉크만 안 나온다. 목록에서 고르게 하면
        /// 그 길이 대부분 막힌다.</para>
        ///
        /// <para>첫 항목은 빈 칸이다 — "AppConfig.json 값을 쓴다" 는 뜻이며, 지금까지의 동작이다.</para>
        /// </summary>
        public IReadOnlyList<string> MeteorConfigOptions => _meteorConfigOptions ??= FindCfgFiles();

        private static IReadOnlyList<string> FindCfgFiles()
        {
            var list = new List<string> { "" };
            try
            {
                // Config 폴더의 위치는 DEBUG/RELEASE 가 다르다. 실제로 있는 파일로 물어봐야
                // 두 경우 모두 맞는 폴더가 나온다.
                string root = Path.GetDirectoryName(
                    PathUtils.GetConfigPath(
                        IJPSystem.Platform.Common.Constants.AppConstants.MotorConfigFile))!;

                list.AddRange(Directory.EnumerateFiles(root, "*.cfg", SearchOption.AllDirectories)
                                       .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                                       .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            }
            catch { /* 목록을 못 만들어도 직접 입력으로 쓸 수 있어야 한다 */ }
            return list;
        }

        // ── 헤드 종류 ↔ cfg 맞춰 보기 ─────────────────────────────────────────
        // 이 둘이 어긋나면 <b>어느 쪽도 오류를 내지 않는다</b> — 엔진은 자기 cfg 대로 찍고
        // 화면은 자기 배치대로 그린다. 그림만 엉뚱하게 나온다. 그래서 화면이 말해 줘야 한다.

        private string _cfgProbedPath = "\0";   // 아직 한 번도 안 읽었다는 표시
        private bool   _cfgProbedExists;
        private string _cfgProbedHeadType = "";

        /// <summary>
        /// 지금 편집 중인 cfg 를 읽어 <c>HeadType</c> 을 꺼낸다. 같은 경로면 다시 읽지 않는다 —
        /// 경로 칸은 글자마다 갱신되므로, 캐시가 없으면 타이핑 한 번에 파일을 한 번씩 연다.
        /// </summary>
        private (bool Exists, string HeadType) ProbeCfg()
        {
            // ★ HeadSpec 을 쓰면 안 된다 — 그쪽은 <b>활성</b> 레시피의 값이다.
            //   여기서 봐야 하는 것은 지금 화면에서 고치고 있는 값이다.
            string? configured = string.IsNullOrWhiteSpace(MeteorConfigPath)
                ? AppSettingsService.Current?.MeteorConfigPath
                : MeteorConfigPath;

            string path;
            try { path = PathUtils.ResolveConfigPath(configured, IJPSystem.Platform.Common.Constants.AppConstants.MeteorConfigFile); }
            catch { return (false, ""); }

            if (path != _cfgProbedPath)
            {
                _cfgProbedPath = path;
                try
                {
                    var c = Infrastructure.Print.Meteor.MeteorConfigFile.Load(path);
                    _cfgProbedExists   = c.Exists;
                    _cfgProbedHeadType = c.HeadType ?? "";
                }
                catch { _cfgProbedExists = false; _cfgProbedHeadType = ""; }
            }
            return (_cfgProbedExists, _cfgProbedHeadType);
        }

        /// <summary>
        /// [헤드 종류] 와 cfg 가 어긋났을 때 보여 줄 말. 맞으면 빈 문자열.
        /// <b>막지는 않는다</b> — 목록에 없는 헤드를 손으로 적는 길이 열려 있어야 한다.
        /// </summary>
        public string HeadCfgWarning => HeadCfgWarningText(forLog: false);

        /// <summary>
        /// 같은 경고를 화면용(선택 언어)과 로그용(항상 한국어)으로 만든다 — 로그가 일본어로
        /// 남으면 나중에 그 파일을 읽을 사람이 못 읽는다.
        /// </summary>
        private string HeadCfgWarningText(bool forLog)
        {
            var (exists, cfgHead) = ProbeCfg();
            string K(string key, params object[] a)
                => forLog ? Common.Loc.TLog(key, a) : Common.Loc.T(key, a);

            return HeadConfigCheck.Compare(HeadType, cfgHead, exists) switch
            {
                HeadConfigCheck.Verdict.Mismatch   => K("Warn_HeadCfgMismatch", HeadType, cfgHead),
                HeadConfigCheck.Verdict.CfgMissing => K("Warn_HeadCfgMissing", _cfgProbedPath),
                HeadConfigCheck.Verdict.CfgSilent  => K("Warn_HeadCfgSilent", Path.GetFileName(_cfgProbedPath)),
                _ => "",
            };
        }

        public bool HasHeadCfgWarning => HeadCfgWarning.Length > 0;

        private void RefreshHeadCfgWarning()
        {
            OnPropertyChanged(nameof(HeadCfgWarning));
            OnPropertyChanged(nameof(HasHeadCfgWarning));
        }

        private string _chipSeam = "";

        /// <summary>칩 겹침 처리(<c>DropLater</c>/<c>Blend</c>/<c>Both</c>). 비우면 DropLater.</summary>
        public string ChipSeam
        {
            get => _chipSeam;
            set { if (SetProperty(ref _chipSeam, (value ?? "").Trim()) && !_isLoading) IsDirty = true; }
        }

        public IReadOnlyList<string> ChipSeamOptions { get; } =
            Enum.GetNames(typeof(Infrastructure.Print.ChipSeamMode));

        private string _scanStaggerBy = "";

        /// <summary>칩 스태거 보상 주체(<c>EngineCompensates</c>/<c>Software</c>). 비우면 엔진.</summary>
        public string ScanStaggerBy
        {
            get => _scanStaggerBy;
            set { if (SetProperty(ref _scanStaggerBy, (value ?? "").Trim()) && !_isLoading) IsDirty = true; }
        }

        public IReadOnlyList<string> ScanStaggerOptions { get; } =
            Enum.GetNames(typeof(Infrastructure.Print.ScanStaggerMode));

        private double _headWidthMm;
        /// <summary>
        /// 헤드 폭[mm] — 스캔 방향 치수. <b>화면에서는 뺐다(2026-09-20)</b> — <see cref="HeadLength"/> 와 같은 이유.
        /// <para>칩이 엇갈린 헤드(S3200)의 스캔 방향 어긋남은 이 값이 아니라 장비 설정의
        /// <c>Head.ChipGapUm</c> / <c>Head.RowGapUm</c> 이 정한다.</para>
        /// </summary>
        public double HeadWidthMm
        {
            get => _headWidthMm;
            set { if (SetProperty(ref _headWidthMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _nozzlePitchUm;
        /// <summary>같은 열 안에서 인접 노즐 간 거리[µm]. 0=미입력.</summary>
        public double NozzlePitchUm
        {
            get => _nozzlePitchUm;
            set
            {
                if (SetProperty(ref _nozzlePitchUm, Math.Max(0, value)) && !_isLoading) IsDirty = true;
                RaiseSwathChanged();
            }
        }

        /// <summary>스와스 간격을 이루는 값(피치·열당 노즐 수·칩 수) 중 하나가 바뀌면 부른다.</summary>
        private void RaiseSwathChanged()
        {
            OnPropertyChanged(nameof(SwathPitchMm));
            OnPropertyChanged(nameof(SwathHint));
        }

        public int[] NozzleRowOptions { get; } = { 1, 2, 3, 4 };

        private int _nozzleRows;
        /// <summary>노즐 열 수(1~4). 0=미입력.</summary>
        public int NozzleRows
        {
            get => _nozzleRows;
            set
            {
                if (SetProperty(ref _nozzleRows, Math.Clamp(value, 0, 4)) && !_isLoading) IsDirty = true;
                OnPropertyChanged(nameof(NozzleCountHint));
            }
        }

        private double _nozzleRowPitchUm;
        /// <summary>열과 열 사이 거리[µm]. 1열 헤드면 의미 없다.</summary>
        public double NozzleRowPitchUm
        {
            get => _nozzleRowPitchUm;
            set { if (SetProperty(ref _nozzleRowPitchUm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        // 노즐 구경은 화면에서 뺐다(2026-08-13) — 입력만 받고 어디에서도 쓰지 않았고,
        // 액적 크기는 드랍와처가 실제로 재는 값이라 여기 적힌 숫자가 근거가 되지 못했다.

        private int _nozzlesPerRow;
        /// <summary>
        /// <b>칩 하나의 한 열</b> 노즐 수. S3200 = 400. 0=미입력.
        /// <para>칩 수 × 열 수 × 이 값 = 총 노즐 수여야 한다 — 어긋나면 화면에 계산값을 같이 보여
        /// 준다(<see cref="NozzleCountHint"/>). 조용히 두면 패턴이 헤드보다 좁거나 넓게 만들어진다.</para>
        /// </summary>
        public int NozzlesPerRow
        {
            get => _nozzlesPerRow;
            set
            {
                if (SetProperty(ref _nozzlesPerRow, Math.Max(0, value)) && !_isLoading) IsDirty = true;
                OnPropertyChanged(nameof(NozzleCountHint));
                RaiseSwathChanged();
            }
        }

        public int[] ChipCountOptions { get; } = { 1, 2, 3, 4 };

        private int _chipCount = 1;
        /// <summary>
        /// 헤드 안의 칩 수(1~4). S3200 = 4, S800 = 1.
        /// <para>1 이면 칩 없는 헤드로 다뤄져 지금까지와 똑같이 동작한다.
        /// 2 이상이면 칩이 겹쳐 붙은 배치(<c>ChipHeadLayout</c>)가 쓰인다.</para>
        /// </summary>
        public int ChipCount
        {
            get => _chipCount;
            set
            {
                if (SetProperty(ref _chipCount, Math.Clamp(value, 1, 4)) && !_isLoading) IsDirty = true;
                OnPropertyChanged(nameof(NozzleCountHint));
                RaiseSwathChanged();
            }
        }

        /// <summary>
        /// 칩 수 · 열 수 · 열당 노즐 수로 계산한 총 노즐 수. 입력한 총 노즐 수와 다르면 그 사실을 말한다.
        ///
        /// <para>세 값을 각각 받으면 서로 안 맞아도 화면은 아무 말이 없다 — S3200 은
        /// 4칩 × 2열 × 400 = 3,200 인데, 열 수에 칩 수를 적어 넣기 쉽다(4열로 두면 6,400 이 된다).
        /// 계산값을 옆에 띄워 두면 그 자리에서 드러난다.</para>
        /// </summary>
        public string NozzleCountHint
        {
            get
            {
                int computed = ChipCount * NozzleRows * NozzlesPerRow;
                if (computed <= 0) return "";
                return computed == NozzleCount
                    ? $"= {ChipCount} × {NozzleRows} × {NozzlesPerRow}"
                    : $"⚠ {ChipCount} × {NozzleRows} × {NozzlesPerRow} = {computed}";
            }
        }

        /// <summary>
        /// 웨이브폼(액적 크기) 목록. 엡손 계열 헤드의 계조 단계 이름 그대로다.
        /// S3200 사양의 "Grey scale: Up to 4" 가 이 넷을 말한다.
        ///
        /// <para>액적 부피: <c>Vibration</c> = 토출 안 함(메니스커스만 흔들어 노즐 마름 방지) /
        /// <c>Small</c> = 3.2pL / <c>Middle</c> = 5.1pL / <c>Large</c> = 10.1pL.
        /// 화면 설명글이 이 순서를 그대로 따르므로, 목록 순서를 바꾸면 설명도 같이 고칠 것.</para>
        /// </summary>
        public string[] WaveformOptions { get; } = { "Vibration", "Small", "Middle", "Large" };

        private string _waveform = "Middle";
        /// <summary>선택된 웨이브폼 단계. 헤드에 실린 웨이브폼의 어느 계조로 쏠지.</summary>
        public string Waveform
        {
            get => _waveform;
            set
            {
                // 빈 값이 들어오면 콤보가 선택 없음으로 보인다 — 목록에 있는 값만 받는다.
                string v = string.IsNullOrWhiteSpace(value) ? _waveform : value.Trim();
                if (Array.IndexOf(WaveformOptions, v) < 0) return;
                if (SetProperty(ref _waveform, v) && !_isLoading) IsDirty = true;
            }
        }

        // 웨이브폼 요약(표시 전용)은 뺐다(2026-09-03 사용자 결정). 헤드는 레시피가 아니라
        // Meteor cfg 의 WaveformFileIdx 로 파형을 고르므로, 이 카드는 헤드가 실제로 쓰는 값이
        // 아니면서 권위 있어 보였다. 파형 편집·적용은 [웨이브폼] 화면이 맡는다 —
        // GetWaveformPath / SetWaveformPath 는 그 화면이 쓰므로 남겨 둔다.

        private int _nozzleCount;
        /// <summary>헤드 전체 노즐 수.</summary>
        public int NozzleCount
        {
            get => _nozzleCount;
            set
            {
                if (SetProperty(ref _nozzleCount, Math.Max(0, value)) && !_isLoading) IsDirty = true;
                OnPropertyChanged(nameof(NozzleCountHint));
            }
        }

        /// <summary>
        /// 스와스 간격[mm] = 노즐 피치 × <b>열당</b> 노즐 수 × 칩 수.
        ///
        /// <para><b>왜 헤드 길이가 아닌가</b>(2026-09-03 사용자 결정): 인쇄 한 판을 끝내고 X 로
        /// 건너뛰는 거리는 <b>노즐이 실제로 덮은 폭</b>이어야 한다. [헤드 길이]는 그 폭이 아니라
        /// 헤드 사양서의 치수라, 헤드를 바꾸면 둘이 어긋나고 이음매가 벌어지거나 겹친다.</para>
        ///
        /// <para><b>왜 총 노즐 수가 아니라 열당인가</b>: 열이 둘이면 두 열은 <b>같은 구간</b>을
        /// 반 피치씩 엇갈려 덮는다 — 해상도가 두 배가 될 뿐 폭은 그대로다. 총 노즐 수를 곱하면
        /// 실제 폭의 두 배가 나오고, 스와스마다 절반씩 빈 줄이 생긴다(S800 = 67.76 vs 33.88mm).</para>
        ///
        /// <para>칩 수는 곱한다 — 칩은 열과 달리 <b>옆으로 이어 붙어</b> 폭을 늘린다. 다만 칩
        /// 경계의 겹침 노즐은 빼지 않으므로, 칩 헤드(S3200)에서는 이 값이 실제보다 조금 크다
        /// (4칩 기준 약 15mm). 칩 헤드를 실제로 쓰게 되면 <c>ChipHeadLayout.PrintWidthUm</c> 로
        /// 갈아탈 것 — 그쪽은 겹침까지 계산한다.</para>
        /// </summary>
        public double SwathPitchMm =>
            NozzlePitchUm * NozzlesPerRow * Math.Max(1, ChipCount) / 1000.0;

        /// <summary>
        /// [열당 노즐 수] 옆에 붙는 안내 — 이 값이 정하는 스와스 간격.
        ///
        /// <para>문자열은 리소스에서 가져온다 — 화면의 다른 글자가 영어로 바뀌었는데 이 줄만
        /// 한글로 남으면 번역이 빠진 것처럼 보인다. 언어를 바꾸면 <see cref="CurrentLanguage"/>
        /// 가 이 속성의 갱신을 알린다.</para>
        /// </summary>
        public string SwathHint => SwathPitchMm > 0
            ? Common.Loc.T("Hint_SwathPitch", SwathPitchMm.ToString("F3"))
            : Common.Loc.T("Hint_NozzlesPerRow");

        /// <summary>
        /// 레시피에서 읽은 헤드 사양을 화면에 채운다. 레시피에 값이 없으면(옛 레시피)
        /// <b>장비 설정에 남아 있던 값</b>으로 채운다 — 예전 방식으로 저장된 헤드가 그것이라,
        /// 빈 화면을 보여 주고 다시 입력하게 하는 것보다 낫다.
        /// </summary>
        private void LoadNozzleSpec(RecipeHeader? row)
        {
            bool prev = _isLoading;
            _isLoading = true;      // 읽기만으로 IsDirty 가 켜지면 안 된다
            try
            {
                bool machine = IJPSystem.Platform.Infrastructure.Config.MachineSettings.IsReady;

                double D(double? v, string key) =>
                    v is > 0 ? v.Value
                    : machine ? Machine.GetDouble(key) : 0;

                int I(int? v, string key, int fallback = 0) =>
                    v is > 0 ? v.Value
                    : machine ? Machine.GetInt(key, fallback) : fallback;

                string S(string? v, string key, string fallback) =>
                    !string.IsNullOrEmpty(v) ? v
                    : machine ? Machine.GetString(key, fallback) : fallback;

                HeadName    = row?.HeadName ?? "";
                HeadWidthMm = row?.HeadWidthMm ?? 0;

                // 헤드 종류와 그에 딸린 것. 레시피에 없으면 장비 설정에 남아 있던 값 —
                // 옛 레시피(칸이 없던 것)를 열어도 지금 물린 헤드를 잃지 않는다.
                HeadType         = S(row?.HeadType,          MachineKeys.HeadType, "");
                MeteorConfigPath = S(row?.MeteorConfigPath,  MachineKeys.HeadMeteorConfigPath, "");
                ChipSeam         = S(row?.HeadChipSeam,      MachineKeys.HeadChipSeam, "");
                ScanStaggerBy    = S(row?.HeadScanStaggerBy, MachineKeys.HeadScanStagger, "");

                NozzlePitchUm    = D(row?.NozzlePitchUm,     MachineKeys.NozzlePitchUm);
                NozzleRows       = I(row?.NozzleRows,        MachineKeys.NozzleRows);
                NozzleRowPitchUm = D(row?.NozzleRowPitchUm,  MachineKeys.NozzleRowPitchUm);
                NozzleCount      = I(row?.NozzleCount,       MachineKeys.NozzleCount);
                ChipCount        = I(row?.HeadChipCount,     MachineKeys.HeadChipCount, 1);
                NozzlesPerRow    = I(row?.HeadNozzlesPerRow, MachineKeys.HeadNozzlesPerRow);
                Waveform         = S(row?.HeadWaveform,      MachineKeys.HeadWaveform, "Middle");
            }
            finally { _isLoading = prev; }

            RefreshHeadCfgWarning();   // 레시피를 열자마자 어긋난 것이 보여야 한다
        }

        /// <summary>
        /// 화면의 헤드 사양을 <b>장비 설정에 비춘다</b> — 레시피 DB 를 못 보는 쪽(SpitService 등)을
        /// 위한 것이다. 여기서 MachineSettings 는 "장비 고정값"이 아니라 <b>지금 물린 헤드</b>다.
        ///
        /// <para>비추고 나면 캐시를 반드시 버려야 한다. <see cref="HeadSpec"/> 은 값을 들고 있고
        /// <c>SpitService</c> 는 노즐 수로 만든 어댑터를 들고 있어서, 버리지 않으면 헤드를 바꿔도
        /// 노즐 선택은 새 헤드로 보이는데 <b>토출은 옛 헤드로 나간다</b>.</para>
        /// </summary>
        private void ApplyHeadSpecToMachine()
        {
            if (!IJPSystem.Platform.Infrastructure.Config.MachineSettings.IsReady) return;

            Machine.Set(MachineKeys.NozzlePitchUm,     NozzlePitchUm);
            Machine.Set(MachineKeys.NozzleRows,        NozzleRows);
            Machine.Set(MachineKeys.NozzleRowPitchUm,  NozzleRowPitchUm);
            Machine.Set(MachineKeys.NozzleCount,       NozzleCount);
            Machine.Set(MachineKeys.HeadChipCount,     ChipCount);
            Machine.Set(MachineKeys.HeadNozzlesPerRow, NozzlesPerRow);
            Machine.Set(MachineKeys.HeadWaveform,      Waveform);

            // 헤드 종류·cfg·칩 정책도 함께 비춘다. 이것이 빠지면 노즐 수만 새 헤드가 되고
            // 배치·cfg·겹침 처리는 옛 헤드로 남는다 — 가장 찾기 어려운 조합이다.
            Machine.Set(MachineKeys.HeadType,             HeadType);
            Machine.Set(MachineKeys.HeadMeteorConfigPath, MeteorConfigPath);
            Machine.Set(MachineKeys.HeadChipSeam,         ChipSeam);
            Machine.Set(MachineKeys.HeadScanStagger,      ScanStaggerBy);

            IJPSystem.Platform.Infrastructure.Config.HeadSpec.Reload();

            // 어긋난 채로 적용하는 것을 막지는 않는다 — 특수 구성이 있을 수 있다. 다만
            // <b>로그에는 반드시 남긴다</b>. 이 조합은 오류를 내지 않고 그림만 틀리게 나와서,
            // 출하 뒤 로그만 보고 찾으려면 적용한 그 순간에 한 줄이 있어야 한다.
            string warn = HeadCfgWarningText(forLog: true);
            if (warn.Length > 0)
                _addLogAction?.Invoke($"[RECIPE] {warn}", LogLevel.Warning);

            // 토출 중에 어댑터를 갈면 헤드가 도는 채로 참조가 끊긴다 — 멈춘 뒤에만 바꾼다.
            // (돌고 있으면 지금 헤드 그대로 쓰는 게 맞다. 다음 기동에서 새 사양이 잡힌다)
            if (!Infrastructure.Devices.DropWatcher.SpitService.IsSpitting)
                Infrastructure.Devices.DropWatcher.SpitService.Reset();
            else _addLogAction?.Invoke(
                "[RECIPE] 토출 중이라 헤드 사양 반영을 미룹니다 — 토출을 멈춘 뒤 다시 적용하세요.",
                LogLevel.Warning);
        }

        // ── 글라스 정보 ───────────────────────────────────────────────────────
        // 인쇄 영역·스캔 횟수 산출의 입력값. 원점 오프셋은 척 기준점과 글라스 좌상단의 차이다.

        private double _glassWidthMm;
        public double GlassWidthMm
        {
            get => _glassWidthMm;
            set { if (SetProperty(ref _glassWidthMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _glassHeightMm;
        public double GlassHeightMm
        {
            get => _glassHeightMm;
            set { if (SetProperty(ref _glassHeightMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _glassThicknessMm;
        public double GlassThicknessMm
        {
            get => _glassThicknessMm;
            set { if (SetProperty(ref _glassThicknessMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _glassOriginXMm;
        /// <summary>척 기준점 → 글라스 기준점 오프셋 X[mm]. 음수 허용(기준점보다 앞쪽).</summary>
        public double GlassOriginXMm
        {
            get => _glassOriginXMm;
            set { if (SetProperty(ref _glassOriginXMm, value) && !_isLoading) IsDirty = true; }
        }

        private double _glassOriginYMm;
        public double GlassOriginYMm
        {
            get => _glassOriginYMm;
            set { if (SetProperty(ref _glassOriginYMm, value) && !_isLoading) IsDirty = true; }
        }

        private double _fiducialPitchXMm;
        /// <summary>
        /// 피듀셜 마크 간격 X[mm] — 두 정렬 마크의 X 방향 중심 거리.
        ///
        /// <para>정렬 각도는 두 마크의 픽셀 좌표만으로도 나오지만, 그 각도가
        /// <b>실제 몇 µm 의 어긋남인지</b>는 마크 간격을 알아야 말할 수 있다.
        /// X·Y 를 따로 두는 이유는 마크가 대각으로 놓이기 때문이다 — 한 값으로는
        /// 어느 방향의 거리인지 알 수 없다.</para>
        ///
        /// <para>글라스 품종마다 다르므로 장비 설정이 아니라 레시피에 둔다. 0 = 미입력.</para>
        /// </summary>
        public double FiducialPitchXMm
        {
            get => _fiducialPitchXMm;
            set { if (SetProperty(ref _fiducialPitchXMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _fiducialPitchYMm;
        /// <summary>피듀셜 마크 간격 Y[mm]. <see cref="FiducialPitchXMm"/> 참고. 0 = 미입력.</summary>
        public double FiducialPitchYMm
        {
            get => _fiducialPitchYMm;
            set { if (SetProperty(ref _fiducialPitchYMm, Math.Max(0, value)) && !_isLoading) IsDirty = true; }
        }

        private double _patternMinScore = 0.70;
        /// <summary>
        /// 정렬 패턴 합격 점수(0.50~0.95). 이 아래면 못 찾은 것으로 본다.
        ///
        /// <para><b>레시피가 주인이다.</b> 글라스 품종·마크 인쇄 품질에 따라 달라지는 값이라
        /// 장비 설정이 아니고, 패턴 파일에 두면 패턴을 바꿀 때마다 기준이 같이 바뀐다.
        /// 글라스 화면은 이 값을 보여 주기만 한다.</para>
        ///
        /// <para>범위를 0.5 아래로 못 내리게 막은 이유: 낮추면 무엇이든 "찾았다"가 되고,
        /// 그 좌표가 그대로 스테이지 이동량이 된다.</para>
        /// </summary>
        public double PatternMinScore
        {
            get => _patternMinScore;
            set
            {
                if (SetProperty(ref _patternMinScore, Math.Clamp(value, 0.50, 0.95)) && !_isLoading)
                    IsDirty = true;
            }
        }

        private double _alignToleranceDeg = 0.010;
        /// <summary>
        /// 정렬 각도 허용 오차[°] (0.001~1.0). 이 안이면 T 를 돌리지 않는다.
        ///
        /// <para>측정 분해능이 바닥이다 — 1.125µm/px 카메라에 기선 160mm 면 0.0004° 다.
        /// 그보다 작게 잡으면 잡음을 쫓느라 보정이 끝나지 않는다.</para>
        /// </summary>
        public double AlignToleranceDeg
        {
            get => _alignToleranceDeg;
            set
            {
                if (SetProperty(ref _alignToleranceDeg, Math.Clamp(value, 0.001, 1.0)) && !_isLoading)
                    IsDirty = true;
            }
        }

        private double _alignToleranceXUm = 20.0;
        /// <summary>
        /// 정렬 X 허용 오차[µm] (1~1000). 이 안이면 X 를 움직이지 않는다.
        ///
        /// <para>X·Y 를 따로 두는 이유: 축마다 진직도와 분해능이 다르다. 한 값으로 묶으면
        /// 좋은 축이 나쁜 축에 끌려가거나 그 반대가 된다.</para>
        ///
        /// <para>스테이지가 못 내는 이동을 명령하지 않게 막는 값이기도 하다.</para>
        /// </summary>
        public double AlignToleranceXUm
        {
            get => _alignToleranceXUm;
            set
            {
                if (SetProperty(ref _alignToleranceXUm, Math.Clamp(value, 1.0, 1000.0)) && !_isLoading)
                    IsDirty = true;
            }
        }

        private double _alignToleranceYUm = 20.0;
        /// <summary>정렬 Y 허용 오차[µm] (1~1000). <see cref="AlignToleranceXUm"/> 참고.</summary>
        public double AlignToleranceYUm
        {
            get => _alignToleranceYUm;
            set
            {
                if (SetProperty(ref _alignToleranceYUm, Math.Clamp(value, 1.0, 1000.0)) && !_isLoading)
                    IsDirty = true;
            }
        }

        // 도어 사용 유무 — 기타정보 화면 콤보박스에 바인딩
        // Why: 현장 설치 환경에 따라 안전키 미연결 시 운전 시작 차단을 해제할 수 있어야 함
        public bool IsDoorCheckEnabled
        {
            get => IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current.IsDoorCheckEnabled;
            set
            {
                if (IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current.IsDoorCheckEnabled == value) return;
                IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current.IsDoorCheckEnabled = value;
                try
                {
                    IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Save();
                    _addLogAction?.Invoke(
                        value ? "[CONFIG] 도어 사용 ON" : "[CONFIG] 도어 사용 OFF (가동 전 도어 잠금 체크 우회)",
                        value ? LogLevel.Info : LogLevel.Warning);
                }
                catch (Exception ex)
                {
                    _addLogAction?.Invoke($"[CONFIG] 설정 저장 실패: {ex.Message}", LogLevel.Error);
                }
                OnPropertyChanged(nameof(IsDoorCheckEnabled));
            }
        }
        private ObservableCollection<AxisViewModel> _axisList = new ObservableCollection<AxisViewModel>();
        public ObservableCollection<AxisViewModel> AxisList
        {
            get => _axisList;
            set => SetProperty(ref _axisList, value);
        }
        
        #endregion

        #region Commands
        public ICommand CreateRecipeCommand   { get; }
        public ICommand DeleteRecipeCommand   { get; }
        public ICommand SaveRecipeCommand     { get; }
        public ICommand ApplyRecipeCommand    { get; }
        public ICommand RenameRecipeCommand   { get; }
        public ICommand CopyRecipeCommand     { get; }
        public ICommand CancelEditCommand     { get; }
        public ICommand MoveRecipeUpCommand   { get; }
        public ICommand MoveRecipeDownCommand { get; }
        public ICommand OpenDiffCommand       { get; }
        #endregion

        public RecipeViewModel(ObservableCollection<AxisViewModel> sharedAxes,
                               Action<string, LogLevel> addLogAction,
                               Action<string>? raiseAlarm = null)
        {
            Repository = RecipeRepository.CreateDefault();
            AxisList = sharedAxes;
            _addLogAction = addLogAction;
            _raiseAlarm = raiseAlarm;

            InitDatabase();
            // 헤드 사양은 레시피에 딸리므로 여기서 읽지 않는다 — 레시피를 불러올 때 같이 온다.
            // (레시피가 아직 없는 첫 실행에서는 화면이 비어 있고, 장비 설정에 남은 값으로 채워진다)

            CreateRecipeCommand   = new RelayCommand(_ => ExecuteCreateRecipe());
            DeleteRecipeCommand   = new RelayCommand(_ => ExecuteDeleteRecipe(), _ => !string.IsNullOrEmpty(SelectedRecipeName) && SelectedRecipeName != ActiveRecipeName);
            SaveRecipeCommand     = new RelayCommand(_ => ExecuteSaveRecipe());
            // 선택 모델이 이미 가동(활성) 모델이면 지정할 필요가 없으므로 비활성화.
            ApplyRecipeCommand    = new RelayCommand(_ => ExecuteApplyRecipe(),
                                        _ => !string.IsNullOrEmpty(SelectedRecipeName) && SelectedRecipeName != ActiveRecipeName);
            RenameRecipeCommand   = new RelayCommand(_ => ExecuteRenameRecipe());
            CopyRecipeCommand     = new RelayCommand(_ => ExecuteCopyRecipe());
            CancelEditCommand     = new RelayCommand(_ => ExecuteCancelEdit());
            MoveRecipeUpCommand   = new RelayCommand(_ => ExecuteMoveRecipe(-1), _ => CanMoveRecipe(-1));
            MoveRecipeDownCommand = new RelayCommand(_ => ExecuteMoveRecipe(+1), _ => CanMoveRecipe(+1));
            OpenDiffCommand       = new RelayCommand(_ => ExecuteOpenDiff());

            LoadActiveRecipeOnStartup();
            RefreshRecipeList(); 
            //RefreshChangeLogs();
        
                IsDirty = false;
        }

        /// <summary>
        /// 레시피 DB 표를 만들고 옛 DB 를 올린다(마이그레이션은 <see cref="RecipeRepository.EnsureSchema"/>).
        ///
        /// <para>※ 헤드 사양의 진실은 레시피다. 다만 레시피 DB 를 못 보는 쪽(SpitService 등)을 위해
        /// 활성 레시피의 헤드를 MachineSettings 로 비춰 준다(<see cref="ApplyHeadSpecToMachine"/>).</para>
        /// </summary>
        private void InitDatabase()
        {
            var missing = Repository.EnsureSchema();
            if (missing.Count > 0)
                _addLogAction?.Invoke(
                    $"[RECIPE] Recipes 테이블에 없는 복사 대상 열: {string.Join(", ", missing)} — " +
                    "마이그레이션 목록에 빠졌습니다. 레시피 복사가 실패합니다.",
                    LogLevel.Error);
        }

        // 레시피↔파형 링크(WaveformBasePath)는 걷어냈다(2026-09-04 사용자 결정).
        // 쓰는 곳도 읽는 곳도 [웨이브폼] 화면 하나뿐인 닫힌 고리였고, 헤드는 그 값이 아니라
        // Meteor cfg 의 WaveformFileIdx 로 파형을 고른다 — 링크가 있으면 이 레시피의 파형이
        // 사실인 것처럼 보인다. Recipes.WaveformBasePath 컬럼은 옛 레시피 호환으로 남겨 두되
        // 아무도 읽지 않는다.

        private void LoadActiveRecipeOnStartup()
        {
            try
            {
                var activeName = Repository.GetActiveName();

                if (!string.IsNullOrEmpty(activeName))
                {
                    ActiveRecipeName = activeName;
                    SelectedRecipeName = activeName;
                    // 시퀀스가 참조할 snapshot 즉시 캡처
                    RefreshActivePointsSnapshot();
                }
            }
            catch (Exception ex)
            {
                _addLogAction?.Invoke($"[RECIPE] 초기 로드 실패: {ex.Message}", LogLevel.Error);
            }
        }

        private void LoadAllRecipeData(string recipeName)
        {
            if (string.IsNullOrEmpty(recipeName)) return;

            try
            {
                _isLoading = true; // 🌟 1. 로딩 시작 (이제부터 발생하는 모든 변경 이벤트는 무시됨)

                LoadMotorData(recipeName);

                // 조건·글라스·노즐 정보 — 한 번의 조회로 가져온다.
                var spec = Repository.GetHeader(recipeName);
                PurgeTime           = spec?.PurgeTime ?? 0;
                SwathCount          = spec?.Swath ?? 1;
                HeadLength          = spec?.HeadLength ?? 0;
                PrintDirectionIndex = spec?.PrintDirection ?? 1;
                AutoAlignIndex      = spec?.AutoAlign ?? 0;
                RunModeIndex        = spec?.RunMode ?? 0;

                if (spec != null)
                {
                    GlassWidthMm      = spec.GlassWidthMm      ?? 0;
                    GlassHeightMm     = spec.GlassHeightMm     ?? 0;
                    GlassThicknessMm  = spec.GlassThicknessMm  ?? 0;
                    GlassOriginXMm    = spec.GlassOriginXMm    ?? 0;
                    GlassOriginYMm    = spec.GlassOriginYMm    ?? 0;
                    FiducialPitchXMm  = spec.FiducialPitchXMm  ?? 0;
                    FiducialPitchYMm  = spec.FiducialPitchYMm  ?? 0;
                    PatternMinScore   = spec.PatternMinScore   ?? 0.7;
                    AlignToleranceDeg = spec.AlignToleranceDeg ?? 0.01;
                    AlignToleranceXUm = spec.AlignToleranceXUm ?? 20;
                    AlignToleranceYUm = spec.AlignToleranceYUm ?? 20;
                }

                // 헤드 사양도 레시피에 딸린다 — 이 레시피가 어떤 헤드로 찍는지.
                LoadNozzleSpec(spec);

                // 활성 레시피를 불러왔을 때만 장비에 비춘다. 편집하려고 다른 레시피를 열어 본 것만으로
                // 토출·노즐 선택이 그 헤드로 바뀌면, 보기만 했는데 장비가 따라 움직이는 셈이 된다.
                if (recipeName == ActiveRecipeName) ApplyHeadSpecToMachine();

                LoadTeachingPoints(recipeName);

                foreach (var axis in AxisList)
                {
                    axis.PropertyChanged -= OnAxisParameterChanged;
                    axis.PropertyChanged += OnAxisParameterChanged;
                }
            }
            finally
            {
                // 🌟 2. 모든 데이터 로드 및 이벤트 등록이 끝난 후 플래그 해제
                // Dispatcher를 이용해 UI가 다 그려진 직후에 끄는 것이 가장 확실합니다.
                System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isLoading = false;
                    IsDirty = false;
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            }

            _addLogAction?.Invoke($"[RECIPE] {recipeName} — 데이터 로드 완료", LogLevel.Info);
        }

        // 별도의 메서드로 분리하면 관리가 더 쉽습니다.
        private void OnAxisParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // IsDirty 트리거에서 제외할 프로퍼티들
            // - 하드웨어 신호 (실시간 갱신)
            // - 시퀀스/모터제어 화면에서 변경되는 임시 상태값 (레시피 데이터 아님)
            string[] ignoredProperties = {
                    // 하드웨어 신호
                    "CurrentPos",      // UpdateMotorStatus에서 업데이트함
                    "IsServoOn",       // UpdateMotorStatus에서 업데이트함
                    "Status",          // OnPropertyChanged(nameof(Status)) 호출됨
                    "IsAlarm",
                    "IsMoving",
                    "IsInPosition",
                    "IsHomeDone",
                    "UpperLimit",
                    "LowerLimit",
                    "HomeSensor",

                    // 시퀀스/모터제어 임시값 (레시피와 무관)
                    "TargetPosition",      // 시퀀스 MoveToPointAsync에서 설정
                    "IsAbsMode",           // 시퀀스/MotorControl에서 설정
                    "IsIncMode",           // IsAbsMode 토글 시 함께 발동
                    "JogUnit",             // Jog 단위 (사용자 화면 조작)
                    "IsJogContinuity",
                    "IsUnitContinuity",
                    "IsUnit10um",
                    "IsUnit100um",

                    // 축제어 화면 파생 상태 (레시피 데이터 아님 — 버튼 활성/이동 진행률용)
                    "CanMove",
                    "CanJog",
                    "IsMoveActive",
                    "DistanceToGo",
                    "MoveProgress",
                };

            // 무시 대상이 아닐 때만 IsDirty를 true로 만듭니다.
            if (!ignoredProperties.Contains(e.PropertyName))
            {
                // 로딩 중이 아닐 때만 Dirty 플래그를 켬 (이전 가이드와 결합)
                if (!_isLoading)
                {
                    IsDirty = true;
                }
            }
        }

        /// <summary>위치 티칭 화면에서 포인트를 저장한 직후 호출 — 레시피 화면의 티칭 그리드를 DB 최신값으로 동기화</summary>
        public void ReloadTeachingPoints() => LoadTeachingPoints(SelectedRecipeName);

        /// <summary>
        /// 티칭 포인트 한 개의 <b>일부 축만</b> 고쳐 저장한다 — 인쇄 원점 설정처럼 화면 밖에서 부른다.
        ///
        /// <para>티칭 화면의 저장은 전체를 지우고 다시 쓴다(DELETE + INSERT). 그 경로를 여기서
        /// 쓰면 화면에 안 떠 있는 값까지 지금 메모리 값으로 덮어쓴다. 그래서 <b>준 축만</b>
        /// UPDATE 한다 — 나머지 축과 사용 여부는 손대지 않는다.</para>
        ///
        /// <para>저장 뒤 티칭 목록과 활성 스냅샷을 다시 읽는다. 안 그러면 화면과 시퀀스가
        /// 옛 값을 들고 있게 되고, 그 어긋남은 인쇄가 엉뚱한 자리에서 시작해야 드러난다.</para>
        /// </summary>
        /// <param name="pointName">티칭 포인트 이름(<c>PointNames</c> 상수).</param>
        /// <param name="axes">축 이름 → 값[mm]. 여기 없는 축은 그대로 둔다.</param>
        public bool SetPointAxes(string pointName, IReadOnlyDictionary<string, double> axes, out string message)
        {
            message = "";
            if (string.IsNullOrWhiteSpace(pointName) || axes == null || axes.Count == 0)
            {
                message = "저장할 값이 없습니다.";
                return false;
            }

            string recipe = SelectedRecipeName;
            if (string.IsNullOrEmpty(recipe))
            {
                message = "레시피가 선택되지 않았습니다.";
                return false;
            }

            try
            {
                // 행이 없을 수도 있다(축을 나중에 늘린 레시피) — 그러면 만들어 준다.
                if (Repository.UpdatePointAxes(recipe, pointName, axes, insertMissing: true) == null)
                {
                    message = $"레시피 [{recipe}] 를 찾을 수 없습니다.";
                    return false;
                }

                ReloadTeachingPoints();
                if (string.Equals(recipe, ActiveRecipeName, StringComparison.Ordinal))
                    RefreshActivePointsSnapshot();

                message = $"[{recipe}] {pointName} — " +
                          string.Join(", ", axes.Select(a => $"{a.Key} {a.Value:F3}"));
                return true;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        /// <summary>티칭 포인트 한 개의 축 값들(현재 선택된 레시피 기준). 없으면 null.</summary>
        public IReadOnlyDictionary<string, double>? GetPointAxes(string pointName)
        {
            var pt = TeachingPoints?.FirstOrDefault(
                p => string.Equals(p.PointName, pointName, StringComparison.OrdinalIgnoreCase));
            return pt?.Positions;
        }

        private void LoadTeachingPoints(string recipeName)
        {
            if (string.IsNullOrEmpty(recipeName))
            {
                TeachingPoints = new ObservableCollection<TeachingPoint>();
                return;
            }
            try
            {
                var grouped = TeachingPoint.FromRows(Repository.GetPoints(recipeName));

                // Pulse 제외 포인트(BLOTTING/NJI 등) — PointNames.All 에 없는 DB 잔존 행은 표시 제외
                grouped = grouped.Where(g => PointNames.All.Any(
                    n => string.Equals(n, g.PointName, StringComparison.OrdinalIgnoreCase))).ToList();

                // 기존 포인트 행에 누락된 축을 0/사용으로 보강
                foreach (var pt in grouped)
                    foreach (var axis in AxisList)
                    {
                        if (!pt.Positions.ContainsKey(axis.Info.Name))
                            pt.Positions[axis.Info.Name] = 0.0;
                        if (!pt.AxisUsed.ContainsKey(axis.Info.Name))
                            pt.AxisUsed[axis.Info.Name] = true;
                    }

                // PointNames.All 중 DB에 없는 포인트는 기본값 행으로 자동 추가
                // → 신규 레시피 / 레거시 레시피(GLASS ALIGN 등 누락) 가 화면에 빈칸 없이 표시됨
                foreach (var name in PointNames.All)
                {
                    if (grouped.Any(g => string.Equals(g.PointName, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var tp = new TeachingPoint { PointName = name };
                    foreach (var axis in AxisList)
                    {
                        tp.Positions[axis.Info.Name] = 0.0;
                        tp.AxisUsed[axis.Info.Name]  = true;
                    }
                    grouped.Add(tp);
                }

                TeachingPoints = new ObservableCollection<TeachingPoint>(grouped);
            }
            catch
            {
                TeachingPoints = new ObservableCollection<TeachingPoint>();
            }
        }

        private void LoadMotorData(string recipeName)
        {
            var details = Repository.GetMotors(recipeName);

            if (details.Count == 0) return;

            foreach (var axis in AxisList)
            {
                var data = details.FirstOrDefault(d => d.AxisNo == axis.Info.AxisNo);
                if (data != null)
                {
                    // 값만 옮긴다 — 축이 들고 있는 설정 객체는 화면 바인딩이 물고 있어 갈아 끼우면 안 된다.
                    var cfg = axis.Info.MotionConfig;
                    cfg.Move.Velocity         = data.Config.Move.Velocity;
                    cfg.Move.Acceleration     = data.Config.Move.Acceleration;
                    cfg.Move.Deceleration     = data.Config.Move.Deceleration;
                    cfg.Jog.Velocity          = data.Config.Jog.Velocity;
                    cfg.Jog.Acceleration      = data.Config.Jog.Acceleration;
                    cfg.Jog.Deceleration      = data.Config.Jog.Deceleration;
                    cfg.Printing.Velocity     = data.Config.Printing.Velocity;
                    cfg.Printing.Acceleration = data.Config.Printing.Acceleration;
                    cfg.Printing.Deceleration = data.Config.Printing.Deceleration;
                }
            }

            var temp = AxisList;
            // 강제 PropertyChanged 발생 — 일시적으로 null 후 복원 (UI 갱신용)
            AxisList = null!;
            AxisList = temp;
        }
        

        private void ExecuteCreateRecipe()
        {
            string newName = Microsoft.VisualBasic.Interaction.InputBox("새 레시피 이름을 입력하세요", "레시피 생성", "NewModel");
            if (string.IsNullOrWhiteSpace(newName) || RecipeNames.Contains(newName)) return;

            try
            {
                Repository.Create(newName, CurrentMotors());
                _addLogAction?.Invoke($"[RECIPE] {newName} — 생성 완료{SessionUser.Tag}", LogLevel.Success);
            }
            catch (Exception ex)
            {
                _addLogAction?.Invoke($"[RECIPE] {newName} — 생성 실패: {ExceptionText.Summary(ex)}", LogLevel.Error);
                _raiseAlarm?.Invoke("RCP-CREATE-FAIL");
            }
            RefreshRecipeList();
            SelectedRecipeName = newName;
        }

        private void ExecuteCancelEdit()
        {
            if (!IsDirty) return;

            var result = Dialogs.Show(
                T("Msg_RecipeCancelConfirm", SelectedRecipeName),
                T("Msg_RecipeCancelTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
                LoadAllRecipeData(SelectedRecipeName);
        }

        private void ExecuteSaveRecipe()
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return;

            // 1. 속도·가감속 범위 검사 — 이동/조그/인쇄 아홉 칸을 한 규칙으로 본다.
            //    예전에는 여기 숫자가 박혀 있었고(Move 2000 / Jog 5000 / 인쇄 5000·50000), Move 와 조그의
            //    가감속은 아예 빠져 있어 자리수를 하나 더 쳐도 그대로 저장됐다. 범위는 이제
            //    MotorConfig.json 의 축별 SpeedLimit 이 정한다(미설정 축은 같은 숫자를 기본값으로 쓴다).
            var overSpeed = SpeedLimitCheck.Find(AxisList.Select(a => a.Info));
            if (overSpeed.Count > 0)
            {
                Dialogs.Show(SpeedLimitCheck.Message(overSpeed, CurrentLanguage == "EN"),
                             "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 1-2. 티칭 좌표 범위 검사 (MotorConfig.json 의 축별 TeachLimit — 예: T축 0~30°).
            // 이동은 막지 않는다. 값이 공정 좌표로 굳어지는 이 지점에서만 막는다.
            var outOfRange = TeachLimitCheck.Find(
                TeachingPoints.Select(p => (p.PointName,
                                            (IReadOnlyDictionary<string, double>)p.Positions,
                                            (IReadOnlyDictionary<string, bool>?)p.AxisUsed)),
                AxisList.Select(a => a.Info));
            if (outOfRange.Count > 0)
            {
                Dialogs.Show(TeachLimitCheck.Message(outOfRange, CurrentLanguage == "EN"),
                             "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 2. 데이터베이스 저장 — 한 트랜잭션. 앞뒤를 견준 변경 목록이 이력(RecipeChangeLogs)에 남는다.
            // (예전에는 사용자 "Engineer", 내용 "Parameters Updated by User" 가 고정으로 박혀
            //  누가 무엇을 바꿨는지 알 수 없었다 — 실제 권한과 변경 목록 전체를 적는다)
            List<string> changes;
            try
            {
                changes = Repository.Save(
                    SelectedRecipeName,
                    CurrentHeader(),
                    CurrentMotors(),
                    TeachingPoints.Count > 0 ? TeachingPoints.SelectMany(p => p.ToRows()) : null,
                    SessionUser.Role);
            }
            catch (Exception ex)
            {
                // 예전에는 예외를 그대로 삼키고 알람만 띄웠다 — 왜 저장이 안 됐는지 어디에도 남지 않았다.
                _addLogAction?.Invoke(
                    $"[RECIPE] {SelectedRecipeName} — 저장 실패{SessionUser.Tag}: {ExceptionText.Summary(ex)}",
                    LogLevel.Error);
                LoggerService.WriteException($"[RECIPE] {SelectedRecipeName} 저장 실패", ex);
                _raiseAlarm?.Invoke("RCP-SAVE-FAIL");
                return;
            }

            IsDirty = false;

            // 저장 대상이 현재 활성 레시피라면 스냅샷도 즉시 갱신.
            // (편집 중인 *다른* 레시피 저장은 그대로 격리 — 활성 시퀀스 영향 없음)
            if (SelectedRecipeName == ActiveRecipeName)
            {
                RefreshActivePointsSnapshot();

                // 활성 레시피의 헤드를 고쳤으면 장비에도 비춘다 — 안 하면 화면은 새 헤드,
                // 토출은 옛 헤드가 된다(HeadSpec·SpitService 가 값을 캐시한다).
                ApplyHeadSpecToMachine();

                _addLogAction?.Invoke(
                    $"[RECIPE] {ActiveRecipeName} — 활성 레시피 저장, 스냅샷 갱신됨",
                    LogLevel.Info);
            }

            _addLogAction?.Invoke(
                $"[RECIPE] {SelectedRecipeName} — 파라미터 저장 완료{SessionUser.Tag} · " +
                RecipeChangeSet.Summarize(changes),
                LogLevel.Success);

            string successMsg = CurrentLanguage == "KO" ? "저장되었습니다." : "Saved successfully.";
            Dialogs.Show(successMsg);
        }

        /// <summary>화면의 축별 모션 프로파일.</summary>
        private List<RecipeMotor> CurrentMotors()
            => AxisList.Select(a => new RecipeMotor(a.Info.AxisNo, a.Info.MotionConfig)).ToList();

        /// <summary>화면의 인쇄 조건·글라스·헤드 사양 — 저장용.</summary>
        private RecipeHeader CurrentHeader() => new()
        {
            PurgeTime = PurgeTime, Swath = SwathCount, HeadLength = HeadLength,
            PrintDirection = PrintDirectionIndex, AutoAlign = AutoAlignIndex, RunMode = RunModeIndex,

            GlassWidthMm = GlassWidthMm, GlassHeightMm = GlassHeightMm, GlassThicknessMm = GlassThicknessMm,
            GlassOriginXMm = GlassOriginXMm, GlassOriginYMm = GlassOriginYMm,
            FiducialPitchXMm = FiducialPitchXMm, FiducialPitchYMm = FiducialPitchYMm,
            PatternMinScore = PatternMinScore, AlignToleranceDeg = AlignToleranceDeg,
            AlignToleranceXUm = AlignToleranceXUm, AlignToleranceYUm = AlignToleranceYUm,

            HeadName = HeadName, HeadWidthMm = HeadWidthMm, NozzlePitchUm = NozzlePitchUm, NozzleRows = NozzleRows,
            NozzleRowPitchUm = NozzleRowPitchUm, HeadChipCount = ChipCount,
            HeadNozzlesPerRow = NozzlesPerRow, HeadWaveform = Waveform, NozzleCount = NozzleCount,
            HeadType = HeadType, MeteorConfigPath = MeteorConfigPath,
            HeadChipSeam = ChipSeam, HeadScanStaggerBy = ScanStaggerBy,
        };

        private void ExecuteApplyRecipe()
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return;

            if (Dialogs.Show($"[{SelectedRecipeName}] 모델을 설비에 실제 적용하시겠습니까?\n(가동 중인 데이터가 변경됩니다)", "모델 적용", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                // 현재 활성화 모델명 업데이트
                Repository.SetActiveName(SelectedRecipeName);

                ActiveRecipeName = SelectedRecipeName;

                // 적용 순간의 포인트 데이터를 snapshot으로 고정 — 이후 편집/저장은 영향 X
                RefreshActivePointsSnapshot();

                // 이 레시피의 헤드를 장비에 물린다. 레시피마다 헤드가 다를 수 있으므로
                // 적용이 곧 헤드 교체다 — 노즐 선택·패턴 생성·토출이 모두 이 값을 따른다.
                ApplyHeadSpecToMachine();

                // 실제 모터 주입 로직은 여기서 호출 (이미 LoadAllRecipeData가 되어있으므로, 필요 시 PLC/Driver 전송 로직 추가)
                _addLogAction?.Invoke($"[RECIPE] {SelectedRecipeName} — 모델 적용 완료{SessionUser.Tag}", LogLevel.Success);
                Dialogs.Show("설비에 적용되었습니다.");
            }
        }
        private void ExecuteRenameRecipe()
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return;

            // 현재 활성 레시피인 경우 경고
            if (ActiveRecipeName == SelectedRecipeName)
            {
                var warn = Dialogs.Show(
                    T("Msg_RecipeRenameActiveWarn", SelectedRecipeName),
                    T("Msg_RecipeRenameActiveTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (warn != MessageBoxResult.Yes) return;
            }

            // 현재 이름을 기본값으로 입력창 띄우기
            string newName = Microsoft.VisualBasic.Interaction.InputBox(
                $"[{SelectedRecipeName}]의 새 이름을 입력하세요.", "레시피 이름 변경", SelectedRecipeName);

            // 유효성 검사 (빈 값 또는 동일한 이름 제외)
            if (string.IsNullOrWhiteSpace(newName) || newName == SelectedRecipeName) return;

            // 이름 중복 체크
            if (RecipeNames.Contains(newName))
            {
                Dialogs.Show("이미 존재하는 레시피 이름입니다.", "중복 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            try
            {
                // 활성 레시피 이름이면 저장소가 활성 설정도 같이 바꾼다
                Repository.Rename(SelectedRecipeName, newName);

                if (ActiveRecipeName == SelectedRecipeName)
                {
                    ActiveRecipeName = newName;
                    // 활성 레시피 이름이 변경되었으면 snapshot 키도 다시 캡처
                    RefreshActivePointsSnapshot();
                }

                _addLogAction?.Invoke($"[RECIPE] 이름 변경: {SelectedRecipeName} → {newName}{SessionUser.Tag}", LogLevel.Info);

                // 리스트 갱신 및 선택 유지
                RefreshRecipeList();
                SelectedRecipeName = newName;
            }
            catch (Exception)
            {
                _raiseAlarm?.Invoke("RCP-RENAME-FAIL");
            }
        }
        private void RefreshRecipeList()
        {
            RecipeNames = new ObservableCollection<string>(Repository.ListNames());
            RaiseDeleteCanExecute();
        }

        private bool CanMoveRecipe(int direction)
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return false;
            int idx = RecipeNames.IndexOf(SelectedRecipeName);
            if (idx < 0) return false;
            return direction < 0 ? idx > 0 : idx < RecipeNames.Count - 1;
        }

        private void ExecuteMoveRecipe(int direction)
        {
            if (!CanMoveRecipe(direction)) return;

            int idx    = RecipeNames.IndexOf(SelectedRecipeName);
            int swapIdx = idx + direction;

            string nameA = RecipeNames[idx];
            string nameB = RecipeNames[swapIdx];

            Repository.SwapOrder(nameA, nameB);

            RefreshRecipeList();

            // RefreshRecipeList가 컬렉션을 교체하면 ListBox 선택이 해제되므로
            // 내부 필드를 초기화하고 setter를 통해 정상 경로로 재선택
            _selectedRecipeName = string.Empty;
            SelectedRecipeName  = nameA;
        }

        private void ExecuteDeleteRecipe()
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return;

            if (SelectedRecipeName == ActiveRecipeName)
            {
                Dialogs.Show($"[{SelectedRecipeName}]은 현재 적용 중인 모델입니다.\n적용 중인 모델은 삭제할 수 없습니다.",
                    "삭제 불가", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (Dialogs.Show($"[{SelectedRecipeName}] 레시피를 삭제하시겠습니까?", "삭제", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                Repository.Delete(SelectedRecipeName);
                // 삭제는 되돌릴 수 없는데 예전에는 아무 기록도 남지 않았다 — 레시피가 사라졌다는
                // 신고가 오면 누가 언제 지웠는지부터 알아야 한다.
                _addLogAction?.Invoke($"[RECIPE] {SelectedRecipeName} — 삭제{SessionUser.Tag}", LogLevel.Warning);
                RefreshRecipeList();
                SelectedRecipeName = RecipeNames.FirstOrDefault() ?? string.Empty;
            }
        }

        private void RaiseDeleteCanExecute()
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                ((RelayCommand)DeleteRecipeCommand).RaiseCanExecuteChanged();
                ((RelayCommand)ApplyRecipeCommand).RaiseCanExecuteChanged();
                ((RelayCommand)MoveRecipeUpCommand).RaiseCanExecuteChanged();
                ((RelayCommand)MoveRecipeDownCommand).RaiseCanExecuteChanged();
            });
        }
        private void ExecuteOpenDiff()
        {
            // 기본 비교 — 좌측 ActiveRecipe (없으면 첫 번째), 우측 SelectedRecipe.
            // 사용자는 윈도우에서 자유롭게 변경 가능.
            string? left  = string.IsNullOrEmpty(ActiveRecipeName)
                            ? RecipeNames.FirstOrDefault() : ActiveRecipeName;
            string? right = string.IsNullOrEmpty(SelectedRecipeName) ||
                            SelectedRecipeName == left
                            ? RecipeNames.FirstOrDefault(n => n != left) : SelectedRecipeName;

            var vm  = new RecipeDiffViewModel(Repository, left, right);
            var win = new RecipeDiffWindow { DataContext = vm };

            // Owner 안전 탐색 — Application.Current.MainWindow 가 LoginWindow 일 수 있음
            var owner = System.Windows.Application.Current.Windows
                .OfType<MainWindow>()
                .FirstOrDefault(w => w.IsLoaded);
            if (owner != null) win.Owner = owner;
            else               win.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            win.Show();
        }

        private void ExecuteCopyRecipe()
        {
            if (string.IsNullOrEmpty(SelectedRecipeName)) return;

            string title, msg, errorDuplicate, errorFail, defaultSuffix;

            switch (CurrentLanguage) // 또는 현재 ViewModel의 Language 속성
            {
                case "EN":
                    title = "Copy Recipe";
                    msg = $"Copying [{SelectedRecipeName}] model.\nPlease enter a new name.";
                    errorDuplicate = "This name already exists.";
                    errorFail = "Copy failed: ";
                    defaultSuffix = "_Copy";
                    break;
                default: // KO
                    title = "레시피 복사";
                    msg = $"[{SelectedRecipeName}] 모델을 복사합니다.\n새 이름을 입력하세요.";
                    errorDuplicate = "이미 존재하는 이름입니다.";
                    errorFail = "복사 실패: ";
                    defaultSuffix = "_복사";
                    break;
            }

            // 2. 입력창 띄우기
            string newName = Microsoft.VisualBasic.Interaction.InputBox(msg, title, SelectedRecipeName + defaultSuffix);

            // 3. 유효성 검사
            if (string.IsNullOrWhiteSpace(newName) || RecipeNames.Contains(newName))
            {
                if (RecipeNames.Contains(newName))
                    Dialogs.Show(errorDuplicate, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                // 모션·조건·사양·티칭 전부. 새 열은 RecipeColumns 에 넣어야 따라온다.
                Repository.Copy(SelectedRecipeName, newName);

                _addLogAction?.Invoke($"[RECIPE] 복사: {SelectedRecipeName} → {newName}{SessionUser.Tag}", LogLevel.Success);

                RefreshRecipeList();
                SelectedRecipeName = newName;
            }
            catch (Exception ex)
            {
                Dialogs.Show(errorFail + ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
