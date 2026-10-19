using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Common.Enums;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.HMI.Services;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using IJPSystem.Platform.Infrastructure.Print;
using static IJPSystem.Platform.HMI.Common.Loc;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;

namespace IJPSystem.Platform.HMI.ViewModels
{
    /// <summary>
    /// Pattern Generator 화면 — 사각 영역(가로×세로)을 헤드팩으로 도장 인쇄하기 위한 파라미터를 입력받는다.
    /// 실제 인쇄 실행은 시퀀스/머신 레이어에서 수행하고 여기서는 사용자 입력값과 원점 캡처만 담당한다.
    /// </summary>
    public class PatternPrintViewModel : ViewModelBase
    {
        private readonly MainViewModel _mainVM;

        // ── 조그/모션 (Jog Control · Motion State) ──────────────────────
        // 공유 축 리스트. Motion State 위치 표시 및 조그 대상.
        public ObservableCollection<AxisViewModel> AxisList => _mainVM.SharedAxisList;

        /// <summary>티칭값 조회 — 패턴 생성 창이 인쇄 시작·종료 위치를 적는 데 쓴다.</summary>
        public Func<string, string, double?>? GetPointAxisMm => _mainVM.PointAxisMm;

        // 이름 부분일치로 축을 찾는다 (예: "T AXIS" → "T")
        public AxisViewModel? AxisX  => ResolveByTag("X");
        public AxisViewModel? AxisY  => ResolveByTag("Y");
        public AxisViewModel? AxisZ  => ResolveByTag("Z");
        public AxisViewModel? AxisT => ResolveByTag("T");
        private AxisViewModel? ResolveByTag(string tag) =>
            AxisList.FirstOrDefault(a => a.Info?.Name != null &&
                a.Info.Name.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0);

        // 조그 단위(UNIT): 0=Cont, 0.01=10µm, 0.1=100µm, 1.0=1000µm — 조그 시 대상 축에 적용
        private double _jogUnit = 0;
        public double JogUnit
        {
            get => _jogUnit;
            set
            {
                if (SetProperty(ref _jogUnit, value))
                    OnPropertyChanged(nameof(JogUnitIndex));
            }
        }

        // 콤보박스(Continuous / 10µm / 100µm / 1000µm) 선택 인덱스 ↔ JogUnit 매핑
        public int JogUnitIndex
        {
            get => _jogUnit switch { 0.01 => 1, 0.1 => 2, 1.0 => 3, _ => 0 };
            set => JogUnit = value switch { 1 => 0.01, 2 => 0.1, 3 => 1.0, _ => 0.0 };
        }

        // 조그 속도 배율(SPEED)
        private double _jogSpeedScale = 1.0;
        public double JogSpeedScale
        {
            get => _jogSpeedScale;
            set
            {
                if (SetProperty(ref _jogSpeedScale, value))
                {
                    OnPropertyChanged(nameof(IsJogSpeedSlow));
                    OnPropertyChanged(nameof(IsJogSpeedNormal));
                    OnPropertyChanged(nameof(IsJogSpeedFast));
                }
            }
        }
        public bool IsJogSpeedSlow   { get => _jogSpeedScale == 0.25; set { if (value) JogSpeedScale = 0.25; } }
        public bool IsJogSpeedNormal { get => _jogSpeedScale == 1.0;  set { if (value) JogSpeedScale = 1.0; } }
        public bool IsJogSpeedFast   { get => _jogSpeedScale == 2.0;  set { if (value) JogSpeedScale = 2.0; } }

        // ── Motion 패널 (Home / Absolute·Relative / Axis / Target / Move) ──
        //
        // 축 콤보는 항목을 박아 두지 않고 <b>config 가 실제로 올린 축</b>을 그대로 보여준다
        // (2026-08-28, DW-X/DW-Y 추가하면서). 3축기와 6축기가 같은 바이너리를 쓰므로 박아 두면
        // 없는 축이 유령 항목으로 남고, 골라도 Move 만 조용히 꺼진 채 이유를 말하지 않는다.
        // 이름도 "Axis X" 대신 config 의 Name("X AXIS")을 쓴다 — 로그·모터 화면과 표기가 맞는다.

        // 좌표 모드 콤보(0=Absolute, 1=Relative)
        private int _motionModeIndex = 0;
        public int MotionModeIndex
        {
            get => _motionModeIndex;
            set => SetProperty(ref _motionModeIndex, value);
        }

        // 입력 가능한 목표 위치(mm) — TextBox 양방향 바인딩
        private double _motionTarget;
        public double MotionTarget
        {
            get => _motionTarget;
            set => SetProperty(ref _motionTarget, value);
        }

        // +/- 버튼 증분(mm)
        private const double MotionStep = 1.0;

        // 현재 선택된 Motion 대상 축. 아직 아무것도 고르지 않았으면 첫 축이다 —
        // 계산 getter 로 두어, 축 목록이 뒤늦게 채워져도 빈 칸이 남지 않는다.
        private AxisViewModel? _selectedMotionAxis;
        public AxisViewModel? SelectedMotionAxis
        {
            get => _selectedMotionAxis ?? AxisList.FirstOrDefault();
            set => SetProperty(ref _selectedMotionAxis, value);
        }

        public ICommand MotionMoveCommand     { get; private set; } = null!;
        public ICommand MotionStepUpCommand   { get; private set; } = null!;
        public ICommand MotionStepDownCommand { get; private set; } = null!;

        /// <summary>
        /// 티칭 포인트 바로가기에 띄울 자리들 — 활성 레시피의 티칭 좌표로 전축 이동한다.
        ///
        /// <para><see cref="PointNames.All"/> 을 그대로 쓰지 않는 이유: 여기는 패턴 인쇄 화면이라
        /// 손으로 가 볼 일이 있는 자리만 둔다. PRINT HEAD UP/DOWN 은 Z 한 축의 상태이지
        /// 가는 자리가 아니고, PRINT END 는 인쇄가 끝나는 곳이라 손으로 갈 일이 없다.</para>
        ///
        /// <para>이름과 아이콘은 모터 화면의 TEACHING POSITION 과 <b>같은 것</b>을 쓴다
        /// (<c>MotorControlView</c>) — 같은 동작을 두 화면에서 다르게 부르면, 한쪽에서 익힌 것이
        /// 다른 쪽에서 안 통한다.</para>
        /// </summary>
        public IReadOnlyList<string> MotionPoints { get; } = new[]
        {
            PointNames.Ready, PointNames.GlassAlign, PointNames.Purge,
            PointNames.PrintOrigin, PointNames.DropWatcher,
        };

        /// <summary>티칭 위치로 이동. CommandParameter 로 포인트 이름을 받는다.</summary>
        public ICommand MovePointCommand { get; private set; } = null!;

        // 포인트 이동 중 중복 클릭 차단
        private bool _isPointMoving;
        public bool IsPointMoving
        {
            get => _isPointMoving;
            private set
            {
                if (!SetProperty(ref _isPointMoving, value)) return;
                (MovePointCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        // ── Spit (노즐 토출) ──────────────────────────────────────────
        // 상태는 장비 공용 SpitService 가 들고 있다 — 이 화면이 따로 기억하면 드랍와쳐에서
        // 켠 토출과 여기 표시가 어긋난다. 애니메이션은 이 값을 그대로 따라간다.
        public bool IsSpitting => SpitService.IsSpitting;
        public ICommand SpitCommand { get; private set; } = null!;

        /// <summary>
        /// 선택된 노즐 요약 — Nozzle Select 버튼 라벨과 툴팁이 바인딩한다.
        /// 장비 전역 값이라 네 화면이 같은 인스턴스를 본다.
        /// </summary>
        public Nozzle.NozzleSelectionWatcher NozzleSel => Nozzle.NozzleSelectionWatcher.Instance;

        // ── Purge 압력 (kPa) ──────────────────────────────────────────
        // 현재값(읽기 전용 표시) / 셋팅값(입력) / 적용된 셋팅값(Set Value 시 캡처)
        private double _purgeApplied;
        private double _purgeCurrent;
        public double PurgeCurrent  { get => _purgeCurrent;  private set => SetProperty(ref _purgeCurrent, value); }
        private double _purgeSetpoint;
        public double PurgeSetpoint { get => _purgeSetpoint; set => SetProperty(ref _purgeSetpoint, value); }
        private bool _isPurgeOn;
        public bool IsPurgeOn       { get => _isPurgeOn;     private set => SetProperty(ref _isPurgeOn, value); }
        public ICommand SetPurgeCommand    { get; private set; } = null!;
        public ICommand TogglePurgeCommand { get; private set; } = null!;
        public ICommand PurgeStepUpCommand   { get; private set; } = null!;
        public ICommand PurgeStepDownCommand { get; private set; } = null!;
        private const double PurgeStep = 0.1;   // kPa

        // ── Meniscus 압력 (Pa) ────────────────────────────────────────
        private double _meniscusApplied;
        private double _meniscusCurrent;
        public double MeniscusCurrent  { get => _meniscusCurrent;  private set => SetProperty(ref _meniscusCurrent, value); }
        private double _meniscusSetpoint;
        public double MeniscusSetpoint { get => _meniscusSetpoint; set => SetProperty(ref _meniscusSetpoint, value); }
        private bool _isMeniscusOn;
        public bool IsMeniscusOn       { get => _isMeniscusOn;     private set => SetProperty(ref _isMeniscusOn, value); }
        public ICommand SetMeniscusCommand    { get; private set; } = null!;
        public ICommand ToggleMeniscusCommand { get; private set; } = null!;
        public ICommand MeniscusStepUpCommand   { get; private set; } = null!;
        public ICommand MeniscusStepDownCommand { get; private set; } = null!;
        private const double MeniscusStep = 10.0;   // Pa

        // ── DMD 자가진단 ──────────────────────────────────────────────
        // 통신 → 주소 → 쓰기 검증 → 작은 SV 로 RUN 까지 한 번에 짚고 판정 한 줄을 로그에 남긴다.
        // 장비를 잠깐 돌리므로 정비 권한에서만 보인다.
        public ICommand DiagnoseMeniscusCommand { get; private set; } = null!;

        /// <summary>
        /// <b>관리자</b>에게만 보인다. 정비 권한보다 한 칸 위로 둔 이유는, 이 버튼이 보기만 하는 것이
        /// 아니라 <b>장비에 쓰고 RUN 까지 걸었다 끄기</b> 때문이다 — 운전 중에 눌리면 안 된다.
        /// </summary>
        public bool ShowMeniscusDiagnose => _mainVM.IsAdminMode;

        private bool _isMeniscusDiagnosing;
        /// <summary>진단 중 — 버튼을 잠가 두 번 돌지 않게 한다(포트 락을 서로 뺏는다).</summary>
        public bool IsMeniscusDiagnosing
        {
            get => _isMeniscusDiagnosing;
            private set => SetProperty(ref _isMeniscusDiagnosing, value);
        }

        // ── 메니스커스 DMD 실장치(Modbus RTU / 시리얼 상태머신) ────────
        // 연결 성공 시 상태머신이 백그라운드 폴링/쓰기를 실제 장치로 수행, 실패 시 mock.
        // UI 는 Pa, 상태머신은 kPa → 1 kPa = 1000 Pa 환산.
        private IJPSystem.Platform.Infrastructure.Devices.Meniscus.MeniscusStateMachine? _meniscus;
        private bool _meniscusErrLogged;
        private const double PaPerKpa = 1000.0;

        // ── 메니스커스 압력 추이 로그 ──
        // 토출 불량은 압력이 <b>서서히</b> 틀어진 것이 원인인 경우가 많은데, 로그에는 설정·RUN·오류 같은
        // 사건만 남아 시간에 따른 흐름을 볼 수 없었다(2026-09-13). 폴링(200ms)을 다 적으면 하루 43만 줄이라,
        // 평소에는 1분에 한 줄, 크게 움직이거나 RUN 이 바뀌면 바로 한 줄 적는다. 화면에는 띄우지 않는다.
        private DateTime _trendLoggedAt = DateTime.MinValue;
        private double   _trendLoggedPa = double.NaN;
        private bool?    _trendLoggedRun;

        /// <summary>평소 추이 간격.</summary>
        private static readonly TimeSpan TrendInterval = TimeSpan.FromMinutes(1);

        /// <summary>이만큼 움직이면 간격을 기다리지 않고 적는다 [Pa]. 노이즈로 줄이 쏟아지면 키울 것.</summary>
        private const double TrendJumpPa = 20.0;

        /// <summary>급변 기록의 최소 간격 — 흔들리는 신호가 폴링마다 줄을 만들지 않게.</summary>
        private static readonly TimeSpan TrendJumpMinGap = TimeSpan.FromSeconds(5);

        /// <summary>VV Control 패널(Final VV/Switching Pressure/Pump + 상태 LED) 로직.</summary>
        public IJPSystem.Platform.HMI.Print.VvControlViewModel Vv { get; }

        // ── Valve L / R (Fluidics 다이어그램 토글 → 디지털 출력) ──────
        // Valve L = Y003(DO_SOL_VV_INK_1, 바렐), Valve R = Y004(DO_SOL_VV_INK_2, 주사기)
        private const string DoValveL = "DO_SOL_VV_INK_1";
        private const string DoValveR = "DO_SOL_VV_INK_2";

        private bool _isValveLOn;
        public bool IsValveLOn { get => _isValveLOn; private set => SetProperty(ref _isValveLOn, value); }
        private bool _isValveROn;
        public bool IsValveROn { get => _isValveROn; private set => SetProperty(ref _isValveROn, value); }

        public ICommand ToggleValveLCommand { get; private set; } = null!;
        public ICommand ToggleValveRCommand { get; private set; } = null!;

        // ── Barrel 액위 센서 (X100=LOW, X101=HIGH) ───────────────────
        // 디지털 입력을 주기적으로 읽어 배럴 비주얼(LevelStatus)·센서 점에 반영.
        private const string DiLevelLow  = "DI_LEVEL_LOW";   // X100
        private const string DiLevelHigh = "DI_LEVEL_HIGH";  // X101
        private System.Threading.Timer? _levelPollTimer;

        private bool _levelSensorLow;
        /// <summary>LOW 액위 센서(X100) 감지 상태.</summary>
        public bool LevelSensorLow
        {
            get => _levelSensorLow;
            private set { if (SetProperty(ref _levelSensorLow, value)) OnPropertyChanged(nameof(BarrelLevel)); }
        }

        private bool _levelSensorHigh;
        /// <summary>HIGH 액위 센서(X101) 감지 상태.</summary>
        public bool LevelSensorHigh
        {
            get => _levelSensorHigh;
            private set { if (SetProperty(ref _levelSensorHigh, value)) OnPropertyChanged(nameof(BarrelLevel)); }
        }

        /// <summary>두 센서 조합으로 배럴 액위 비주얼을 결정.
        /// HIGH 감지=가득, LOW만 감지=중간, 둘 다 미감지=부족.</summary>
        public IJPSystem.Platform.Domain.Enums.LevelStatus BarrelLevel =>
            _levelSensorHigh ? IJPSystem.Platform.Domain.Enums.LevelStatus.HH
            : _levelSensorLow ? IJPSystem.Platform.Domain.Enums.LevelStatus.Set
            : IJPSystem.Platform.Domain.Enums.LevelStatus.Low;

        // ── Voltage offset (%) : -25 ~ 25 (빨간 범위) ─────────────────
        private const double VoltageOffsetMin = -25.0;
        private const double VoltageOffsetMax =  25.0;
        private double _voltageOffset;
        public double VoltageOffset
        {
            get => _voltageOffset;
            set => SetProperty(ref _voltageOffset, Math.Clamp(value, VoltageOffsetMin, VoltageOffsetMax));
        }
        public ICommand SetVoltageCommand { get; private set; } = null!;

        /// <summary>[Set Voltage] 결과 — 걸렸는지, 못 걸었으면 왜인지 화면에 남긴다.</summary>
        private string _voltageStatus = "";
        public string VoltageStatus
        {
            get => _voltageStatus;
            private set => SetProperty(ref _voltageStatus, value);
        }

        /// <summary>보정이 실제로 헤드에 들어갔는가 — 실패 문구를 빨갛게 띄우는 데 쓴다.</summary>
        private bool _voltageApplied;
        public bool VoltageApplied
        {
            get => _voltageApplied;
            private set => SetProperty(ref _voltageApplied, value);
        }

        // 전압 보정 경로. 설정(DriverMode.Head)이 고른다 — 실물이 실패해도 가상으로 떨어지지
        // 않는다. 안 붙은 헤드에 전압이 걸린 것처럼 보이는 쪽이 훨씬 위험하다.
        private IJPSystem.Platform.Domain.Models.Printing.IHeadVoltage? _headVoltage;
        private IJPSystem.Platform.Domain.Models.Printing.IHeadVoltage HeadVoltage
        {
            get
            {
                if (_headVoltage == null)
                {
                    string mode = Infrastructure.Config.AppSettingsService.Current?.DriverMode?.Head?.Trim() ?? "None";
                    _headVoltage = string.Equals(mode, "Virtual", StringComparison.OrdinalIgnoreCase)
                        ? new Infrastructure.Devices.PrintHead.VirtualHeadVoltage(
                              m => _mainVM.AddLog("[PRINT] " + m, LogLevel.Info))
                        : new Infrastructure.Devices.PrintHead.MeteorHeadVoltage(
                              string.Equals(mode, "Meteor", StringComparison.OrdinalIgnoreCase) ? _mainVM.HeadSource : null,
                              m => _mainVM.AddLog("[PRINT] " + m, LogLevel.Info));
                }
                return _headVoltage;
            }
        }

        /// <summary>
        /// [Set Voltage] — 화면의 보정값을 헤드에 건다.
        ///
        /// <para>결과를 반드시 화면에 남긴다. 예전에는 로그 한 줄만 찍고 아무 데도 보내지
        /// 않았는데, 눌리고 로그까지 찍히니 걸린 것처럼 보였다 — 안 걸린 채로 인쇄가
        /// 나가는 것이 이 버튼의 가장 나쁜 실패다.</para>
        /// </summary>
        private void ApplyVoltageOffset()
        {
            try
            {
                HeadVoltage.Apply(VoltageOffset);
                VoltageApplied = true;
                VoltageStatus  = $"적용 {HeadVoltage.AppliedPercent:F2} %";
            }
            catch (Exception ex)
            {
                VoltageApplied = false;
                VoltageStatus  = "미적용 — " + ex.Message;
                _mainVM.AddLog("[PRINT] 전압 보정 실패 — " + ex.Message, LogLevel.Warning);
            }
        }

        // Print Velocity 입력 클램프 범위 (mm/s). 화면에 범위 안내는 표시하지 않는다.
        private const double PrintVelocityMin = 30.0;
        private const double PrintVelocityMax = 100.0;

        // 인쇄 속도를 결정하는 스캔축(스테이지 이송). AutoPrintSequence.ScanAxisNo 와 동일해야 한다.
        private const string ScanAxisTag = "Y";

        // ── 헤드팩 선택 ───────────────────────────────────────────────
        public ObservableCollection<string> HeadPacks { get; } = new()
        {
            "Head Pack 1", "Head Pack 2", "Head Pack 3", "Head Pack 4",
        };

        private string _selectedHeadPack = "Head Pack 1";
        public string SelectedHeadPack
        {
            get => _selectedHeadPack;
            set => SetProperty(ref _selectedHeadPack, value);
        }

        // ── 파라미터 ──────────────────────────────────────────────────
        private int _nOverlapNz = 30;
        public int NOverlapNz
        {
            get => _nOverlapNz;
            set => SetProperty(ref _nOverlapNz, Math.Max(0, value));
        }

        private double _widthMm = 150.0;
        public double WidthMm
        {
            get => _widthMm;
            set => SetProperty(ref _widthMm, Math.Max(0, value));
        }

        private double _lengthMm = 150.0;
        public double LengthMm
        {
            get => _lengthMm;
            set => SetProperty(ref _lengthMm, Math.Max(0, value));
        }

        private int _usingHead = 1;
        public int UsingHead
        {
            get => _usingHead;
            set => SetProperty(ref _usingHead, Math.Max(1, value));
        }

        // ── DPI / Drop Pitch ─────────────────────────────────────────
        private int _dpi = 600;
        public int Dpi
        {
            get => _dpi;
            set
            {
                if (SetProperty(ref _dpi, Math.Max(1, value)))
                    OnPropertyChanged(nameof(DropPitchMm));
            }
        }

        public double DropPitchMm => DpiConverter.DpiToPitchMm(_dpi);

        // ── 인쇄 원점 관리자 (모달 + 저장) ────────────────────────────
        // HW 무관 코어(Platform.Application). 라이브 위치는 SharedAxisList 어댑터로 넘긴다.
        private IJPSystem.Platform.Application.Printing.PrintOriginManager? _originManager;

        /// <summary>인쇄 원점 관리자 — 모달 창이 공유해 Set/Reset 한다.</summary>
        public IJPSystem.Platform.Application.Printing.PrintOriginManager OriginManager
        {
            get
            {
                if (_originManager == null)
                {
                    // 원점의 주인은 레시피의 PRINT ORIGIN 티칭값이다 — 파일에 따로 두면 갈라진다.
                    _originManager = new IJPSystem.Platform.Application.Printing.PrintOriginManager(
                        new SharedAxisStageAdapter(_mainVM), new Services.RecipePrintOriginStore(_mainVM));
                    _originManager.Load();   // 티칭된 PRINT ORIGIN 을 원점으로 읽어 온다
                    _originManager.PrintOriginChanged += (_, _) => SyncOriginFromManager();
                    SyncOriginFromManager();

                    // 티칭 화면에서 자리를 옮기면 여기도 따라간다. 안 걸어 두면 이 화면은
                    // 처음 읽은 값을 계속 들고 있고, 어긋남은 인쇄가 엉뚱한 자리에서
                    // 시작해야 드러난다. (레시피를 갈아 끼울 때도 목록이 새로 만들어진다)
                    if (_mainVM.RecipeVM != null)
                        _mainVM.RecipeVM.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == nameof(RecipeViewModel.TeachingPoints))
                                _originManager?.Load();
                        };
                }
                return _originManager;
            }
        }

        // 관리자 → 화면 원점 필드 동기화.
        private void SyncOriginFromManager()
        {
            var p = _originManager!.PrintOrigin;
            XOrigin = p.X; YOrigin = p.Y; ZOrigin = p.Z;
            IsOriginSet = true;
        }

        // SharedAxisList 의 라이브 위치를 IStagePosition 으로 노출하는 어댑터(HW 무관 코어에 주입).
        private sealed class SharedAxisStageAdapter : IJPSystem.Platform.Application.Printing.IStagePosition
        {
            private readonly MainViewModel _vm;
            public SharedAxisStageAdapter(MainViewModel vm) => _vm = vm;

            public IJPSystem.Platform.Application.Printing.AxisPoint GetCurrentPosition()
                => new(Pos("X"), Pos("Y"), Pos("Z"));

            private double Pos(string prefix)
            {
                var ax = _vm.SharedAxisList.FirstOrDefault(a =>
                    (a.Info?.Name ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                return ax?.CurrentPos ?? 0.0;
            }
        }

        // ── 원점 (Set Print Origin 버튼으로 캡처) ─────────────────────
        private double _xOrigin;
        public double XOrigin { get => _xOrigin; private set => SetProperty(ref _xOrigin, value); }

        private double _yOrigin;
        public double YOrigin { get => _yOrigin; private set => SetProperty(ref _yOrigin, value); }

        private double _zOrigin;
        public double ZOrigin { get => _zOrigin; private set => SetProperty(ref _zOrigin, value); }

        private bool _isOriginSet = true;
        public bool IsOriginSet
        {
            get => _isOriginSet;
            private set
            {
                if (SetProperty(ref _isOriginSet, value))
                    (PrintCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        // ── Pattern Print 시퀀스 실행 상태 ────────────────────────────
        private System.Threading.CancellationTokenSource? _printCts;
        private bool _isPrinting;
        public bool IsPrinting
        {
            get => _isPrinting;
            private set
            {
                if (SetProperty(ref _isPrinting, value))
                {
                    (PrintCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (AbortCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    // ★이 줄이 없으면 [Load Print data] 의 !IsPrinting 가드가 걸리지 않는다.
                    //   RelayCommand 는 CommandManager 를 안 쓰고 수동 이벤트라, 아무도 알려
                    //   주지 않으면 CanExecute 를 다시 묻지 않는다 — 인쇄 중에도 버튼이 살아 있었다.
                    (LoadPrintDataCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(CanPickPrintData));
                }
            }
        }

        // ── 인쇄 진행 상태 표시(Status) ───────────────────────────────
        public enum PrintState { Idle, Running, Done, Stopped, Failed }

        private PrintState _statusState = PrintState.Idle;
        /// <summary>현재 인쇄 상태(Idle/Running/Done/Stopped/Failed). UI 색상/뱃지 바인딩.</summary>
        public PrintState StatusState
        {
            get => _statusState;
            private set
            {
                if (SetProperty(ref _statusState, value))
                {
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(StatusBrush));
                }
            }
        }

        /// <summary>상태 뱃지 텍스트(READY/PRINTING/DONE/STOPPED/FAILED).</summary>
        public string StatusText => _statusState switch
        {
            PrintState.Running => "PRINTING",
            PrintState.Done    => "DONE",
            PrintState.Stopped => "STOPPED",
            PrintState.Failed  => "FAILED",
            _                  => "READY",
        };

        /// <summary>상태 색상(녹/회/적).</summary>
        public System.Windows.Media.Brush StatusBrush => _statusState switch
        {
            PrintState.Running => MakeBrush("#10B981"),
            PrintState.Done    => MakeBrush("#22C55E"),
            PrintState.Stopped => MakeBrush("#F59E0B"),
            PrintState.Failed  => MakeBrush("#EF4444"),
            _                  => MakeBrush("#64748B"),
        };

        private static System.Windows.Media.Brush MakeBrush(string hex)
        {
            var b = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private string _statusMessage = "대기 중";
        /// <summary>현재 진행 단계 설명(번역된 step 이름 또는 결과 메시지).</summary>
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        private int _currentStep;
        /// <summary>현재 단계 번호(1-base, 미실행 시 0).</summary>
        public int CurrentStep
        {
            get => _currentStep;
            private set { if (SetProperty(ref _currentStep, value)) OnPropertyChanged(nameof(StepLabel)); }
        }

        private int _totalSteps;
        /// <summary>전체 단계 수.</summary>
        public int TotalSteps
        {
            get => _totalSteps;
            private set
            {
                if (SetProperty(ref _totalSteps, value))
                {
                    OnPropertyChanged(nameof(StepLabel));
                    OnPropertyChanged(nameof(ProgressPercent));
                }
            }
        }

        /// <summary>"3 / 17" 형태의 단계 라벨.</summary>
        public string StepLabel => _totalSteps > 0 ? $"{_currentStep} / {_totalSteps}" : "-";

        /// <summary>진행률 0~100(%).</summary>
        public double ProgressPercent =>
            _totalSteps > 0 ? (double)_currentStep / _totalSteps * 100.0 : 0;

        // ── Print Velocity (활성 레시피의 스캔축(Y) Print.Vel) ──────────
        private double _printVelocity;
        public double PrintVelocity
        {
            get => _printVelocity;
            set => SetProperty(ref _printVelocity, Math.Clamp(value, PrintVelocityMin, PrintVelocityMax));
        }

        // ── Print data Path (DXF Rasterizer 창에 초기 경로로 전달) ────
        private string _printDataPath = "";
        /// <summary>Print data Path 입력창 (인쇄할 이미지/DXF 파일 경로).</summary>
        public string PrintDataPath
        {
            get => _printDataPath;
            set => SetProperty(ref _printDataPath, value);
        }

        // ── 인쇄 데이터 로드 (랩뷰 6_WIZ_Print 의 "Load Print data") ──
        //
        // Meteor 가 파일을 읽는 게 아니다. PCC 는 PC 의 파일시스템을 모른다 —
        // 여기서 우리가 읽어 PCC 메모리로 올리고, Print 는 이미 올라간 것을 쏠 뿐이다.
        // 그래서 저장과 인쇄가 갈라져 있고, 저장해 둔 것을 나중에 여러 번 찍을 수 있다.
        // ★적재 상태는 MainViewModel 이 들고 있다 — 엔진 버퍼는 프로세스에 하나뿐이라
        //   "어디에 올라가 있는가" 가 화면마다 다르면 안 되고, 오토런도 같은 것을 봐야 한다.
        //   (이 화면은 처음 들어갈 때 만들어져서, 자기 것을 들고 있으면 오토런이 볼 수 없었다)
        private PrintJobController PrintJob => _mainVM.PrintJob;

        private string _printDataState = "대기";
        /// <summary>READY / 대기 / 오류 — 지금 PCC 에 무엇이 올라가 있는지.</summary>
        public string PrintDataStateText
        {
            get => _printDataState;
            private set => SetProperty(ref _printDataState, value);
        }

        private string _printDataSummary = "저장해 둔 인쇄 데이터를 불러오세요.";
        public string PrintDataSummary
        {
            get => _printDataSummary;
            private set => SetProperty(ref _printDataSummary, value);
        }

        private string _printDataBrush = "#94A3B8";
        public string PrintDataStateBrush
        {
            get => _printDataBrush;
            private set => SetProperty(ref _printDataBrush, value);
        }

        /// <summary>인쇄 데이터가 PCC 에 올라가 있는가.</summary>
        public bool IsPrintDataReady => PrintJob.CanPrint;

        /// <summary>인쇄 데이터가 쌓이는 자리. 래스터라이저가 저장하는 곳과 같아야 한다.</summary>
        private static string PatternRoot => Print.DxfRasterizer.PatternRoot;

        /// <summary>최근 저장된 인쇄 데이터 — 새것부터. 옛것을 다시 찍을 때 고른다.</summary>
        public ObservableCollection<PrintDataEntry> RecentPrintData { get; } = new();

        private PrintDataEntry? _selectedPrintData;
        /// <summary>
        /// 목록에서 고른 것. <b>고르기만 한다 — 올리지 않는다.</b>
        ///
        /// <para>★예전에는 여기서 곧바로 <see cref="LoadFrom"/> 을 불렀다. 그런데 그건 화면을
        /// 바꾸는 일이 아니라 <b>엔진 메모리에 쓰는 일</b>이다. 그래서 셋이 걸렸다:</para>
        /// <list type="bullet">
        ///   <item>목록을 눈으로 훑을 방법이 없다 — 콤보는 화살표로 지나가기만 해도 선택이
        ///         바뀌므로, 5개를 훑으면 적재가 5번 난다.</item>
        ///   <item>인쇄 중에 건드리면 쏘는 중인 버퍼가 바뀐다.</item>
        ///   <item>오토런은 <c>PrintJob.CurrentJob</c> 을 보므로, 목록을 잘못 건드리면
        ///         무엇을 찍을지가 조용히 달라진다.</item>
        /// </list>
        /// <para>원래 이 자동 적재가 있던 이유는 "버튼이 무조건 최신만 올려서 옛것을 올릴 길이
        /// 없다" 였는데, 버튼이 <c>고른 것 ?? 최신</c> 으로 바뀌면서 그 이유가 없어졌다.</para>
        /// </summary>
        public PrintDataEntry? SelectedPrintData
        {
            get => _selectedPrintData;
            set
            {
                if (!SetProperty(ref _selectedPrintData, value)) return;
                OnPropertyChanged(nameof(IsPrintDataStale));
            }
        }

        /// <summary>인쇄 중에는 목록을 못 건드린다 — 고르는 것 자체는 안전해졌지만, 쏘는 중에
        /// 무엇을 찍는지가 화면에서 흔들리면 안 된다.</summary>
        public bool CanPickPrintData => !IsPrinting;

        /// <summary>
        /// 고른 것과 <b>실제로 올라가 있는 것</b>이 다른가.
        ///
        /// <para>고르기만 해서는 안 올라가므로, 이 어긋남이 눈에 보여야 한다 — 안 보이면
        /// 목록에는 X 가 떠 있는데 Y 를 찍는다. 잉크가 나간 뒤에는 되돌릴 수 없다.</para>
        /// </summary>
        public bool IsPrintDataStale
        {
            get
            {
                string? sel = SelectedPrintData?.Folder;
                if (string.IsNullOrEmpty(sel)) return false;
                return !string.Equals(sel, PrintJob.CurrentJob?.Folder,
                                      StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>목록을 다시 읽는다. 화면에 들어올 때·저장 직후에 부른다.</summary>
        public void RefreshRecentPrintData() => RefreshRecentPrintData(null);

        /// <param name="prefer">
        /// 짚어 둘 폴더. 사용자가 고른 것을 <b>지키고 싶을 때</b> 넣는다 — 안 넣으면 지금
        /// 올라가 있는 것으로 되돌린다.
        /// </param>
        private void RefreshRecentPrintData(string? prefer)
        {
            // 목록을 갈아 끼우는 동안 선택을 되돌려도 괜찮다 — 고르는 것은 이제 적재를
            // 일으키지 않는다(예전에는 여기서 자동 적재가 나지 않게 플래그로 막아야 했다).
            var found = PrintJobFile.FindRecent(PatternRoot, 5);
            RecentPrintData.Clear();
            foreach (var e in found) RecentPrintData.Add(e);

            // 고른 것이 있으면 그것을, 없으면 이미 올라가 있는 것을 짚어 둔다.
            string? want = prefer ?? PrintJob.CurrentJob?.Folder;
            _selectedPrintData = want == null
                ? null
                : RecentPrintData.FirstOrDefault(e => string.Equals(e.Folder, want,
                                                      StringComparison.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(SelectedPrintData));
            OnPropertyChanged(nameof(IsPrintDataStale));
        }


        private void LoadPrintData()
        {
            // ★고른 것을 <b>먼저</b> 적어 둔다. RefreshRecentPrintData 는 선택을 "지금 올라가
            //   있는 것" 으로 되돌리므로, 순서가 반대면 사용자가 고른 것을 읽기도 전에 지운다 —
            //   옛것을 골라 눌러도 현재(또는 최신)가 올라간다. 선택만으로 적재되던 동안에는
            //   늘 선택 = 적재라 이 버그가 가려져 있었다.
            string? picked = SelectedPrintData?.Folder;

            RefreshRecentPrintData(picked);   // 방금 저장한 것이 목록에 없을 수 있다

            // 목록에 고른 것이 있으면 그것을, 없으면 가장 최근 것을 올린다.
            //
            // 예전에는 무조건 최신이었다. 그래서 목록에서 옛것을 골라 두고 이 버튼을 누르면
            // 화면이 가리키는 것과 다른 게 조용히 올라갔다. 게다가 콤보는 이미 고른 항목을
            // 다시 고를 수 없어서(값이 그대로면 이벤트가 안 온다), 최신이 아닌 것을 다시
            // 올릴 방법이 없었다.
            //
            // 방금 저장하고 돌아온 직후에는 아직 아무것도 올라가 있지 않아 선택이 비어 있다
            // — 그때는 예전처럼 최신이 잡힌다. 원래 의도(방금 만든 것을 그대로 올린다)는 그대로다.
            string? folder = picked ?? PrintJobFile.FindLatest(PatternRoot);
            if (folder == null)
            {
                PrintDataStateText  = "없음";
                PrintDataStateBrush = "#F87171";
                PrintDataSummary    = $"저장된 인쇄 데이터가 없습니다 — {PatternRoot}";
                _mainVM.AddLog($"[PRINT] 인쇄 데이터 없음 — {PatternRoot}", LogLevel.Warning);

                Dialogs.Show("저장된 인쇄 데이터가 없습니다.\n\n" +
                             $"찾은 자리\n{PatternRoot}\n\n" +
                             "[Print Image Design] 에서 변환하고 Save 를 먼저 하세요.",
                             "Load Print data",
                             System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);

                OnPropertyChanged(nameof(IsPrintDataReady));
                OnPropertyChanged(nameof(IsPrintDataStale));
                (PrintCommand as RelayCommand)?.RaiseCanExecuteChanged();
                return;
            }

            LoadFrom(folder);
        }

        /// <summary>폴더 하나를 읽어 PCC 로 올린다. 최근 것이든 목록에서 고른 것이든 여기로 온다.</summary>
        private void LoadFrom(string folder)
        {
            _mainVM.AddLog($"[PRINT] 인쇄 데이터 로드: {folder}", LogLevel.Info);
            var job = PrintJob.LoadAndDownload(folder);

            if (job == null)
            {
                PrintDataStateText  = "오류";
                PrintDataStateBrush = "#F87171";
                PrintDataSummary    = PrintJob.Message +
                    (PrintJob.Problems.Count > 1 ? $" (그 밖 {PrintJob.Problems.Count - 1}건)" : "");
                _mainVM.AddLog("[PRINT] 인쇄 데이터 로드 실패 — " + PrintJob.Message, LogLevel.Warning);

                Dialogs.Show("인쇄 데이터를 불러오지 못했습니다.\n\n" +
                             $"{folder}\n\n" +
                             string.Join("\n", PrintJob.Problems.Count > 0
                                               ? PrintJob.Problems : new[] { PrintJob.Message }),
                             "Load Print data",
                             System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            else
            {
                PrintDataPath       = folder;
                PrintDataStateText  = "READY TO PRINT";
                PrintDataStateBrush = "#34D399";
                // 적재 시각과 버퍼 번호를 같이 띄운다. 이 둘이 없으면 <b>같은 폴더를 다시 올렸을 때
                // 화면이 한 글자도 안 바뀌어</b> 눌린 건지 알 수가 없다. 버퍼 번호·DWORD 수는
                // 엔진 로그의 "Allocated image buffer DWORDs=… ID=…" 와 그대로 대조된다.
                string detail = PrintJob.LastTransferDetail is { Length: > 0 } d ? " · " + d : "";
                string at     = PrintJob.LoadedAt is DateTime t ? $" · {t:HH:mm:ss} 적재" : "";
                PrintDataSummary    =
                    $"{System.IO.Path.GetFileName(folder.TrimEnd(System.IO.Path.DirectorySeparatorChar))} · " +
                    $"{job.Steps}스텝 × {job.Nozzles}노즐 · " +
                    $"{job.Para.WidthMm:F1}×{job.Para.HeightMm:F1}mm · 방울 {job.DropCount:N0}개 · " +
                    $"{PrintJob.DownloaderName}{detail}{at}";
                _mainVM.AddLog($"[PRINT] READY — {job}{detail}", LogLevel.Success);
            }

            RefreshRecentPrintData();
            OnPropertyChanged(nameof(IsPrintDataReady));
            OnPropertyChanged(nameof(IsPrintDataStale));
            (PrintCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        // ── Commands ─────────────────────────────────────────────────
        public ICommand PrintCommand          { get; }
        public ICommand LoadPrintDataCommand  { get; }
        public ICommand AbortCommand          { get; }

        /// <summary>
        /// 화면 상단 Visual Monitor(라이브 뷰 + 크로스라인 + 뷰 툴). 공용 VisualMonitorViewModel 을 재사용한다.
        /// 기본 소스는 드랍와쳐. 라이브 시작/정지는 VisualMonitorView 의 Loaded/Unloaded 가 제어한다.
        /// </summary>
        public VisualMonitorViewModel Monitor { get; }

        public PatternPrintViewModel(MainViewModel mainVM)
        {
            _mainVM = mainVM;
            Monitor = new VisualMonitorViewModel(mainVM, "Drop");   // 드랍와쳐 기본

            PrintCommand          = new RelayCommand(async _ => await RunPatternPrintAsync(),
                                                     _ => IsOriginSet && !IsPrinting);
            AbortCommand          = new RelayCommand(_ => _printCts?.Cancel(), _ => IsPrinting);
            LoadPrintDataCommand  = new RelayCommand(_ => LoadPrintData(), _ => !IsPrinting);

            // Motion 패널 (활성화는 버튼 IsEnabled="SelectedMotionAxis.CanMove" 바인딩으로 처리)
            MotionMoveCommand     = new RelayCommand(async _ => await MotionMoveAsync());
            MotionStepUpCommand   = new RelayCommand(_ => MotionTarget = Math.Round(MotionTarget + MotionStep, 3));
            MotionStepDownCommand = new RelayCommand(_ => MotionTarget = Math.Round(MotionTarget - MotionStep, 3));

            MovePointCommand = new RelayCommand(
                async p => await MoveToPointAsync(p as string ?? ""),
                _ => !IsPointMoving && !IsPrinting);

            SpitCommand = new RelayCommand(async _ => await ToggleSpitAsync());

            // Purge 압력
            SetPurgeCommand    = new RelayCommand(_ => ApplyPurgeSetpoint());
            TogglePurgeCommand = new RelayCommand(_ => TogglePurge());
            PurgeStepUpCommand   = new RelayCommand(_ => PurgeSetpoint = Math.Round(PurgeSetpoint + PurgeStep, 3));
            PurgeStepDownCommand = new RelayCommand(_ => PurgeSetpoint = Math.Round(PurgeSetpoint - PurgeStep, 3));
            // Meniscus 압력
            SetMeniscusCommand    = new RelayCommand(_ => ApplyMeniscusSetpoint());
            ToggleMeniscusCommand = new RelayCommand(_ => ToggleMeniscus());
            MeniscusStepUpCommand   = new RelayCommand(_ => MeniscusSetpoint = Math.Round(MeniscusSetpoint + MeniscusStep, 0));
            MeniscusStepDownCommand = new RelayCommand(_ => MeniscusSetpoint = Math.Round(MeniscusSetpoint - MeniscusStep, 0));
            DiagnoseMeniscusCommand = new RelayCommand(_ => DiagnoseMeniscus(), _ => !IsMeniscusDiagnosing);

            // 권한이 바뀌면 진단 버튼이 같이 나타나고 사라져야 한다. 이 화면은 한 번 만들어 계속
            // 쓰는 인스턴스라(MainViewModel 의 ??=) 구독을 끊을 자리가 따로 없다.
            _mainVM.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsAdminMode))
                    OnPropertyChanged(nameof(ShowMeniscusDiagnose));
            };

            // Valve L/R (디지털 출력 토글)
            ToggleValveLCommand = new RelayCommand(_ => ToggleValve(DoValveL, !IsValveLOn, v => IsValveLOn = v, "Valve L"));
            ToggleValveRCommand = new RelayCommand(_ => ToggleValve(DoValveR, !IsValveROn, v => IsValveROn = v, "Valve R"));

            SetVoltageCommand = new RelayCommand(_ => ApplyVoltageOffset());

            RefreshPrintVelocity();
            RefreshValveStates();
            InitMeniscusDevice();

            // VV Control 패널(Final VV / Switching Pressure / Pump + 상태 LED) — 머신 IO 지연 바인딩.
            //
            // ★MPC AL = <b>장비가 세운 알람</b>(에러 상태 레지스터 52번)이다.
            //   예전에는 전용 레지스터를 몰라 HasError(우리 쪽 통신·명령 실패)로 대신 켰다.
            //   그래서 [Set Value] 가 실패할 때마다 램프가 깜빡였고 — 실패로 켜졌다가 다음
            //   폴링 성공에 꺼진다 — 장비가 알람을 낸 것처럼 보였다(2026-09-22 10호기).
            //   통신 실패는 상태 표시줄 DMD 점이 이미 맡고 있으므로, 이 램프는 장비만 비춘다.
            //   압력 = DMD 실측(kPa). 상태머신 미연결이면 각각 off / 0.
            Vv = new IJPSystem.Platform.HMI.Print.VvControlViewModel(
                     () => _mainVM.GetController()?.GetMachine()?.IO,
                     msg => _mainVM.AddLog(msg, LogLevel.Info),
                     mpcAlarmProvider: () => _meniscus?.State?.DeviceAlarm ?? false,
                     pressureProvider: () => _meniscus?.State?.Pressure ?? 0.0);

            // 배럴 액위 센서(X100/X101) 주기 폴링 시작 (300ms)
            _levelPollTimer = new System.Threading.Timer(_ => PollLevelSensors(), null, 0, 300);
        }

        // ── Valve L / R 출력 제어 ─────────────────────────────────────
        /// <summary>지정 밸브 출력(Y100/Y101)을 on/off 하고 UI 상태를 갱신.</summary>
        private void ToggleValve(string index, bool on, Action<bool> setState, string label)
        {
            var io = _mainVM.GetController()?.GetMachine()?.IO;
            if (io == null)
            {
                _mainVM.AddLog($"[VALVE] {label} — IO 미연결", LogLevel.Warning);
                return;
            }
            try
            {
                io.SetOutput(index, on);
                setState(on);
                _mainVM.AddLog($"[VALVE] {label} ({index}) {(on ? "ON" : "OFF")}", LogLevel.Info);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[VALVE] {label} 출력 실패: {ex.Message}", LogLevel.Warning);
            }
        }

        /// <summary>현재 출력 상태를 읽어 밸브 토글 표시를 초기화(IO 연결 시).</summary>
        private void RefreshValveStates()
        {
            var io = _mainVM.GetController()?.GetMachine()?.IO;
            if (io == null) return;
            try
            {
                IsValveLOn = io.GetOutput(DoValveL);
                IsValveROn = io.GetOutput(DoValveR);
            }
            catch { /* IO 미연결/미초기화 시 무시 */ }
        }

        // ── Barrel 액위 센서 폴링 ─────────────────────────────────────
        /// <summary>X100/X101 디지털 입력을 주기적으로 읽어 배럴 액위 비주얼에 반영.</summary>
        private void PollLevelSensors()
        {
            var io = _mainVM.GetController()?.GetMachine()?.IO;
            if (io == null) return;
            bool low, high;
            try
            {
                low  = io.GetInput(DiLevelLow);
                high = io.GetInput(DiLevelHigh);
            }
            catch { return; }   // IO 미연결/미초기화 시 무시

            // ★ 종료 중에는 Dispatcher.Invoke 가 TaskCanceledException 을 던진다. 300ms 타이머라
            //   앱을 닫는 순간 높은 확률로 이 자리에 걸리는데, 스레드풀 스레드에서 나므로
            //   전역 처리기가 [FATAL] 로 남긴다 — 정상 종료인데 로그만 보면 비정상 종료로 읽힌다
            //   (2026-09-07 11호기). 화면이 사라지는 마당의 표시 갱신이라 조용히 접는 것이 맞다.
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            try
            {
                dispatcher.Invoke(() =>
                {
                    LevelSensorLow  = low;
                    LevelSensorHigh = high;
                });
            }
            catch (System.Threading.Tasks.TaskCanceledException) { /* 종료 중 — 갱신할 화면이 없다 */ }
            catch (OperationCanceledException) { }
        }

        /// <summary>
        /// Spit — 헤드 토출 ON/OFF. 예전에는 이 화면의 플래그만 뒤집고 로그만 남겨,
        /// 드랍와쳐에서 켠 토출과 이 버튼의 상태가 서로 달랐다. 지금은 장비 공용
        /// <see cref="SpitService"/> 를 거쳐 네 화면이 같은 헤드를 본다.
        /// </summary>
        private async Task ToggleSpitAsync()
        {
            if (IsSpitting)
            {
                await SpitService.StopAsync();
            }
            else
            {
                var settings = new SpitSettings
                {
                    Nozzles     = Nozzle.NozzleControlGlobal.Instance.UsingNozzle.UsingNozzles,
                    FrequencyHz = SpitFrequencyHz,
                };
                if (!SpitService.TryStart(settings, out string? reason))
                    _mainVM.AddLog($"[PATTERN] Spit — {reason}", LogLevel.Warning);
            }
            OnPropertyChanged(nameof(IsSpitting));
        }

        /// <summary>
        /// 이 화면의 스핏 주파수[Hz]. 전용 입력이 없어 드랍와쳐와 같은 기본값을 쓴다 —
        /// 값을 화면에 노출할 때 이 속성만 바인딩하면 된다.
        /// </summary>
        public double SpitFrequencyHz { get; set; } = 1000;

        // ── Purge 압력 ───────────────────────────────────────────────
        /// <summary>Set Value — 입력한 셋팅값을 Purge 압력 명령으로 적용. 출력 ON 상태면 현재값에 즉시 반영.</summary>
        private void ApplyPurgeSetpoint()
        {
            _purgeApplied = PurgeSetpoint;
            if (IsPurgeOn) PurgeCurrent = _purgeApplied;
            _mainVM.AddLog($"[PRESSURE] Purge setpoint = {PurgeSetpoint:F3} kPa", LogLevel.Info);
        }
        /// <summary>Toggle Purge — 출력 ON/OFF. ON이면 적용된 셋팅값, OFF면 0 을 현재값으로.</summary>
        private void TogglePurge()
        {
            IsPurgeOn = !IsPurgeOn;
            PurgeCurrent = IsPurgeOn ? _purgeApplied : 0.0;
            _mainVM.AddLog($"[PRESSURE] Purge {(IsPurgeOn ? "ON" : "OFF")}", LogLevel.Info);
        }

        // ── Meniscus 압력 (실장치 연동 + mock 폴백) ───────────────────
        /// <summary>
        /// Set Value — 목표압력을 DMD 에 쓰고 <b>RUN 까지 건다</b>(랩뷰 "DMD Set" 과 같은 한 동작).
        /// 미연결이면 mock.
        /// </summary>
        private void ApplyMeniscusSetpoint()
        {
            _meniscusApplied = MeniscusSetpoint;

            if (IsMeniscusDevice)
            {
                double kpa = MeniscusSetpoint / PaPerKpa;
                var sm = _meniscus!;
                // ★결과를 보고 적는다. 예전에는 명령을 던지자마자 성공한 것처럼 찍어, 쓰기가 통째로
                //   실패한 로그에도 "setpoint = 10 Pa + RUN" 만 남았다(읽기 오류가 이미 한 번 찍힌 뒤라
                //   뒤따른 실패는 폴링 스팸 방지에 걸려 사라졌다 — 2026-09-17 10호기).
                System.Threading.Tasks.Task.Run(() =>
                {
                    bool ok = sm.SetPressure(kpa);
                    // ★raw 를 두 해석으로 같이 적는다. 스케일이 확정되기 전의 로그라도,
                    //   나중에 압력계로 가리고 나면 지난 줄까지 소급해서 읽을 수 있다.
                    _mainVM.AddLog(
                        ok ? $"[MENISCUS] setpoint = {MeniscusSetpoint:F0} Pa + RUN — 내보낸 값 {sm.Config.DescribeRaw(sm.State.RawSetpoint)}"
                           : $"[MENISCUS] setpoint {MeniscusSetpoint:F0} Pa 적용 실패 — {sm.State.ErrorMessage}",
                        ok ? LogLevel.Info : LogLevel.Warning);
                });
                // 현재값·램프는 상태머신 폴링(StateChanged)이 실물 값으로 갱신
            }
            else
            {
                if (IsMeniscusOn) MeniscusCurrent = _meniscusApplied;
                _mainVM.AddLog($"[PRESSURE] Meniscus setpoint = {MeniscusSetpoint:F0} Pa (mock)", LogLevel.Info);
            }
        }

        /// <summary>
        /// DMD 자가진단 — 통신·주소·쓰기·RUN 을 순서대로 짚고 판정을 로그에 남긴다.
        ///
        /// <para>현장에서 되돌아오는 말은 늘 "음압이 안 걸린다" 한 줄이고, 그 한 줄로는 회선·주소·
        /// 값·장비 조건 중 무엇인지 가릴 수가 없다. 9/21~9/22 에 그것을 손으로 가리느라 이틀을 썼다.
        /// 같은 순서를 버튼 하나로 돌리고, 마지막 줄에 <b>다음에 할 일</b>을 적는다.</para>
        /// </summary>
        private void DiagnoseMeniscus()
        {
            var sm = _meniscus;
            if (sm == null || !sm.State.Connected)
            {
                _mainVM.AddLog("[MENISCUS] 자가진단 — DMD 가 붙어 있지 않습니다(mock). " +
                               "AppConfig.json 의 DriverMode.Meniscus 와 MeniscusConfig.json 의 ComPort 를 보세요.",
                               LogLevel.Warning);
                return;
            }
            if (IsMeniscusDiagnosing) return;

            // 쓰기 시험(장비를 잠깐 돌린다)은 관리자에게만. 그 밖에는 읽기까지만 하고 끝낸다.
            bool allowWrites = _mainVM.IsAdminMode;
            IsMeniscusDiagnosing = true;

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    foreach (string line in sm.Diagnose(allowWrites))
                        _mainVM.AddLog("[MENISCUS] " + line, LogLevel.Info);
                }
                catch (Exception ex)
                {
                    _mainVM.AddLog($"[MENISCUS] 자가진단 실패 — {ex.GetType().Name}: {ex.Message}", LogLevel.Warning);
                }
                finally { IsMeniscusDiagnosing = false; }
            });
        }

        /// <summary>
        /// Toggle Meniscus — 메니스커스 적용/해제(디지털). <b>DMD 가 아니다.</b>
        ///
        /// <para>랩뷰에서 이 버튼은 SV Meni 솔레노이드 밸브(EtherCAT DO, TOG_MENI) 또는 Meteor
        /// SIG_TOGGLE_MENISCUS 를 켜고 끈다. 예전 코드는 DMD 의 RUN/STOP(주소 0)을 썼고, 목표압력 없이
        /// RUN 만 들어가 장비가 STOP 으로 남았다(2026-09-11 10호기).</para>
        ///
        /// <para>어느 쪽에 물렸는지와 DO 채널이 확정되기 전에는 실장비에서 아무것도 움직이지 않는다 —
        /// <see cref="Print.VvDoChannel"/> 의 번호는 placeholder 라 틀린 번호로 켜면 엉뚱한 밸브가 동작한다.</para>
        /// </summary>
        private void ToggleMeniscus()
        {
            if (IsMeniscusDevice)
            {
                _mainVM.AddLog("[MENISCUS] Toggle Meniscus — 대상(SV Meni 밸브 / Meteor 신호)이 확정되지 않아 " +
                               "동작하지 않습니다. 압력 제어 RUN 은 [Set Value] 가 켭니다.", LogLevel.Warning);
                return;
            }

            IsMeniscusOn = !IsMeniscusOn;
            MeniscusCurrent = IsMeniscusOn ? _meniscusApplied : 0.0;
            _mainVM.AddLog($"[PRESSURE] Meniscus {(IsMeniscusOn ? "ON" : "OFF")} (mock)", LogLevel.Info);
        }

        /// <summary>
        /// 실장 DMD 가 붙어 있는가. 에러 표시와 무관하게 연결 여부만 본다 — 경고 한 번에
        /// mock 경로로 빠지면 실장비 앞에서 가짜 값이 화면에 뜬다.
        /// </summary>
        private bool IsMeniscusDevice => _meniscus?.State.Connected == true;

        /// <summary>
        /// DMD 상태 — 상태바 DMD 점이 본다. 아직 연결을 시작하지 않았으면(인쇄 화면을 열기 전) null.
        /// 읽기 전용으로만 쓸 것 — 상태머신 자체를 넘기면 화면 두 곳이 포트를 건드리게 된다.
        /// </summary>
        public IJPSystem.Platform.Infrastructure.Devices.Meniscus.DmdState? MeniscusState => _meniscus?.State;

        /// <summary>
        /// 설정상 DMD 실물을 붙이는가 — 로그 없이 판정만. <see cref="MeniscusEnabled"/> 와 같은 규칙이고,
        /// 상태바가 인쇄 화면을 열기 전에도 "설정에 있음" 을 알아야 해서 따로 둔다.
        /// </summary>
        public static bool IsMeniscusConfigured(IJPSystem.Platform.Domain.Models.Config.AppSettings? cfg)
        {
            if (cfg == null) return false;
            string mode = cfg.DriverMode?.Meniscus ?? "";
            return !string.IsNullOrWhiteSpace(mode)
                ? mode.Trim().Equals("Dmd", StringComparison.OrdinalIgnoreCase)
                : cfg.MeniscusEnabled;
        }

        /// <summary>앱 종료 — 랩뷰 "DMD Stop" 처럼 압력 제어를 멈추고 포트를 닫는다.</summary>
        public void ShutdownMeniscus()
        {
            var sm = _meniscus;
            _meniscus = null;
            if (sm == null) return;
            try { sm.Shutdown(); sm.Dispose(); } catch { /* 종료 중 — 막지 않는다 */ }
        }

        // ── 메니스커스 장치 연결 / 폴링(상태머신) ─────────────────────
        /// <summary>
        /// 설정에 따라 DMD Modbus RTU 상태머신을 백그라운드로 연결·폴링 시작.
        ///
        /// <para>
        /// 실물 여부는 <c>DriverMode.Meniscus</c>("Dmd"), 배선·레지스터는 <c>MeniscusConfig.json</c> 이
        /// 정한다. 둘 다 없으면 옛 AppConfig 키로 폴백한다 — 자세한 규칙은
        /// <see cref="MeniscusEnabled"/> / <see cref="LoadMeniscusConfig"/> 참고.
        /// </para>
        /// </summary>
        private void InitMeniscusDevice()
        {
            var cfg = IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current;
            if (!MeniscusEnabled(cfg)) return;

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var dmdCfg = LoadMeniscusConfig(cfg);
                    var sm = new IJPSystem.Platform.Infrastructure.Devices.Meniscus.MeniscusStateMachine(dmdCfg);
                    sm.StateChanged += OnMeniscusStateChanged;
                    _meniscus = sm;

                    sm.Init();                       // 시리얼 Modbus 연결
                    if (sm.State.Connected)
                    {
                        _mainVM.AddLog($"[MENISCUS] DMD 연결됨 — {dmdCfg.ComPort} @ {dmdCfg.BaudRate} " +
                                       $"(UnitId {dmdCfg.UnitId})", LogLevel.Info);
                        sm.StartRead();              // 백그라운드 압력 폴링
                    }
                    else
                    {
                        _mainVM.AddLog($"[MENISCUS] DMD 미연결(mock) — {dmdCfg.ComPort}: {sm.State.ErrorMessage}",
                                       LogLevel.Warning);
                    }
                }
                catch (Exception ex)
                {
                    _mainVM.AddLog($"[MENISCUS] 연결 실패(mock 전환): {ex.Message}", LogLevel.Warning);
                }
            });
        }

        /// <summary>
        /// 메니스커스 실물을 붙일지 판정. <c>DriverMode.Meniscus = "Dmd"</c> 가 기준이고,
        /// 비어 있으면 옛 <c>AppConfig.MeniscusEnabled</c> 를 따른다(현장 파일 하위호환).
        /// </summary>
        private bool MeniscusEnabled(IJPSystem.Platform.Domain.Models.Config.AppSettings? cfg)
        {
            if (cfg == null) return false;

            if (string.IsNullOrWhiteSpace(cfg.DriverMode?.Meniscus) && cfg.HasLegacyMeniscusKeys)
                _mainVM.AddLog("[MENISCUS] DriverMode.Meniscus 가 없어 옛 AppConfig 의 MeniscusEnabled 를 씁니다 — " +
                               "AppConfig 에 \"Meniscus\": \"Dmd\" 를 넣으세요.", LogLevel.Warning);
            return IsMeniscusConfigured(cfg);
        }

        /// <summary>
        /// MeniscusConfig.json 로드. 파일이 없으면 옛 AppConfig 키 3개로 만들어 쓴다.
        ///
        /// <para>
        /// 폴백이 필요한 이유: 제어 PC 의 AppConfig.json 에는 이미 COM 포트가 현장 값으로 들어 있다.
        /// 파일이 없다고 기본값(COM3)을 쓰면 배포 직후 조용히 연결이 끊긴다 — 로그만 보고는
        /// "장비가 안 붙네" 로만 보인다. 그래서 폴백하고, 옮기라고 경고한다.
        /// </para>
        /// </summary>
        private IJPSystem.Platform.Infrastructure.Devices.Meniscus.DmdConfig LoadMeniscusConfig(
            IJPSystem.Platform.Domain.Models.Config.AppSettings cfg)
        {
            string path = IJPSystem.Platform.Common.Utilities.PathUtils.GetConfigPath(
                              IJPSystem.Platform.Common.Constants.AppConstants.MeniscusConfigFile);

            var loaded = new IJPSystem.Platform.Infrastructure.Config.ConfigLoader().LoadMeniscusConfig(path);
            if (loaded != null) return loaded;

            _mainVM.AddLog($"[MENISCUS] {IJPSystem.Platform.Common.Constants.AppConstants.MeniscusConfigFile} " +
                           $"이 없어 AppConfig 의 옛 값으로 연결합니다 ({cfg.MeniscusComPort} @ {cfg.MeniscusBaudRate}) — " +
                           "레지스터 주소·스케일은 코드 기본값입니다. 파일로 옮기세요.", LogLevel.Warning);

            return new IJPSystem.Platform.Infrastructure.Devices.Meniscus.DmdConfig
            {
                ComPort  = cfg.MeniscusComPort,
                BaudRate = cfg.MeniscusBaudRate,
                UnitId   = cfg.MeniscusUnitId,
            };
        }

        /// <summary>상태머신 상태 변경 알림 → 연결 플래그 갱신 + 현재 압력(Pa) UI 반영.</summary>
        private void OnMeniscusStateChanged(IJPSystem.Platform.Infrastructure.Devices.Meniscus.DmdState st)
        {
            // 에러는 발생 전이(edge)에서만 1회 로깅(폴링 스팸 방지)
            if (st.HasError && !_meniscusErrLogged)
            {
                _meniscusErrLogged = true;
                _mainVM.AddLog($"[MENISCUS] {st.ErrorMessage}", LogLevel.Warning);
            }
            else if (!st.HasError)
            {
                _meniscusErrLogged = false;
            }

            if (st.Connected && !st.HasError)
            {
                double pa = st.Pressure * PaPerKpa;
                bool running = st.Running;
                LogMeniscusTrend(pa, st.Value * PaPerKpa, running, st.RawPressure);
                System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                {
                    MeniscusCurrent = pa;
                    // 램프는 실물을 비춘다. 명령값을 그대로 켜 두면 RUN 이 안 먹은 상태가
                    // 초록불로 보이고, 압력이 걸린 줄 알고 다음 단계로 넘어가게 된다.
                    IsMeniscusOn = running;
                });
            }
        }

        /// <summary>
        /// 압력 추이를 한 줄 남긴다 — 1분마다, 또는 <see cref="TrendJumpPa"/> 이상 움직였을 때, 또는 RUN 이 바뀌었을 때.
        /// 폴링 스레드에서 불린다(파일·DB 기록뿐이라 화면 스레드를 거치지 않는다).
        /// </summary>
        /// <param name="svPa">설정값 — 목표압력을 넣을 때 장비가 되돌려 준 값이다(폴링마다 다시 읽지는 않는다).</param>
        /// <param name="rawPv">
        /// PV 원시 레지스터 값. 스케일이 확정될 때까지 같이 남긴다 — 표시가 0.0Pa 일 때
        /// 장비가 0 을 주는 것인지 스케일이 작아 0 으로 보이는 것인지 이것으로만 갈린다.
        /// </param>
        private void LogMeniscusTrend(double pvPa, double svPa, bool running, ushort rawPv)
        {
            var now = DateTime.Now;
            bool runChanged = _trendLoggedRun != running;
            bool jumped = !double.IsNaN(_trendLoggedPa)
                          && Math.Abs(pvPa - _trendLoggedPa) >= TrendJumpPa
                          && now - _trendLoggedAt >= TrendJumpMinGap;
            bool due = now - _trendLoggedAt >= TrendInterval;
            if (!runChanged && !jumped && !due) return;

            string why = runChanged ? "RUN 변화" : jumped ? "급변" : "주기";
            _mainVM.AddLogQuiet(
                $"[MENISCUS] 추이 — 현재 {pvPa:F1}Pa · 설정 {svPa:F1}Pa · {(running ? "RUN" : "STOP")} ({why}) [raw PV={rawPv}]");

            _trendLoggedAt  = now;
            _trendLoggedPa  = pvPa;
            _trendLoggedRun = running;
        }

        /// <summary>
        /// 활성 레시피에 티칭된 포인트(READY/PRINT ORIGIN/PRINT END/PURGE) 좌표로 이동한다.
        /// 좌표는 RecipeVM 의 활성 스냅샷에서 오므로, 레시피를 APPLY 하지 않았으면 이동할 축이 없다
        /// (MotionService 가 그 상황을 경고 로그로 남긴다).
        /// </summary>
        private async System.Threading.Tasks.Task MoveToPointAsync(string pointName)
        {
            if (_mainVM.HasActiveAlarm)
            {
                _mainVM.AddLog($"[PATTERN] {pointName} 이동 — 중단 (미해제 알람 존재)", LogLevel.Warning);
                return;
            }
            if (string.IsNullOrEmpty(_mainVM.RecipeVM?.ActiveRecipeName))
            {
                _mainVM.AddLog($"[PATTERN] {pointName} 이동 — 중단 (적용된 레시피 없음)", LogLevel.Warning);
                return;
            }

            // 미원점 상태의 절대좌표 이동은 위험 — 인쇄 시작과 동일한 기준으로 막는다.
            var allAxes = _mainVM.GetController()?.GetMachine()?.Motion?.GetAllStatus();
            if (allAxes == null || allAxes.Count == 0)
            {
                _mainVM.AddLog($"[PATTERN] {pointName} 이동 — 중단 (축 정보 없음 — 모션 드라이버 확인)", LogLevel.Error);
                return;
            }
            var notHomed = allAxes.Where(a => !a.IsHomeDone).Select(a => a.AxisNo).ToList();
            if (notHomed.Count > 0)
            {
                _mainVM.AddLog(
                    $"[PATTERN] {pointName} 이동 — 중단 (INITIALIZE 미수행, 미원점 축: {string.Join(", ", notHomed)})",
                    LogLevel.Warning);
                return;
            }

            IsPointMoving = true;
            try
            {
                var motion = _mainVM.Motion;
                await motion.MoveToPointAsync(pointName, System.Threading.CancellationToken.None);
                _mainVM.AddLog($"[PATTERN] {pointName} 이동 완료", LogLevel.Info);
            }
            catch (Exception ex)
            {
                _mainVM.AddLog($"[PATTERN] {pointName} 이동 실패 — {ex.Message}", LogLevel.Error);
            }
            finally
            {
                IsPointMoving = false;
            }
        }

        /// <summary>선택 축을 Absolute/Relative 모드로 MotionTarget 위치까지 이동.</summary>
        private async System.Threading.Tasks.Task MotionMoveAsync()
        {
            var ax = SelectedMotionAxis;
            if (ax == null)
            {
                _mainVM.AddLog("[PATTERN] Move — 대상 축을 찾을 수 없습니다.", LogLevel.Warning);
                return;
            }
            ax.IsAbsMode      = (_motionModeIndex == 0); // 0=Absolute, 1=Relative
            ax.TargetPosition = MotionTarget;
            await ax.MoveAsync();
        }

        // 인쇄 원점 캡처는 PrintOriginWindow 모달 + PrintOriginManager 로 이관됨
        // (현재 위치 실시간 표시 + Set/Reset + 저장). SharedAxisStageAdapter 가 라이브 위치를 제공한다.

        /// <summary>
        /// 활성(APPLY된) 레시피의 스캔축 Printing 프로파일 속도를 화면에 반영한다.
        /// 인쇄 속도를 결정하는 건 스캔축(Y, 스테이지 이송)이다 — X는 스와스 스텝오버 축이라 무관.
        /// (AutoPrintSequence.ScanAxisNo 와 반드시 같은 축이어야 함)
        ///
        /// 뷰모델이 캐시되어 생성자에서 한 번만 읽으면 레시피를 바꿔 APPLY 해도 옛 값이 남으므로,
        /// 화면 진입(Loaded) 때마다 다시 호출한다.
        /// </summary>
        public void RefreshPrintVelocity()
        {
            var scanAxis = _mainVM.SharedAxisList.FirstOrDefault(a =>
                (a.Info?.Name ?? "").StartsWith(ScanAxisTag, StringComparison.OrdinalIgnoreCase));
            var cfg = scanAxis == null ? null : _mainVM.RecipeVM?.GetActiveMotionConfig(scanAxis.Info.AxisNo);

            // 활성 스냅샷에 스캔축 Printing 프로파일이 없으면(레시피 미적용 등) 범위 상한으로 표시
            PrintVelocity = cfg?.Printing?.Velocity ?? PrintVelocityMax;
        }

        /// <summary>
        /// Print 버튼 → Pattern Print 시퀀스(PatternPrintSequence) 실행.
        /// 사전조건(머신 초기화·적용 레시피·알람 없음·원점복귀) 확인 후 단계별 실행.
        /// Abort(=_printCts.Cancel)로 중단 가능.
        /// </summary>
        private async System.Threading.Tasks.Task RunPatternPrintAsync()
        {
            if (IsPrinting) return;

            var machine = _mainVM.GetController()?.GetMachine();
            if (machine == null)
            {
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 중단 (머신 미초기화)", LogLevel.Warning);
                Dialogs.Show("머신이 초기화되지 않았습니다.\n\n시스템 초기화 완료 후 다시 시도하세요.",
                    T("Log_PrereqDialogTitle"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
            // 시퀀스는 활성 레시피의 티칭 포인트(PRINT ORIGIN/END 등)를 참조
            if (string.IsNullOrEmpty(_mainVM.RecipeVM?.ActiveRecipeName))
            {
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 중단 (적용된 레시피 없음)", LogLevel.Warning);
                return;
            }
            if (_mainVM.HasActiveAlarm)
            {
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 중단 (미해제 알람 존재)", LogLevel.Warning);
                return;
            }
            var allAxes = machine.Motion?.GetAllStatus();
            if (allAxes == null || allAxes.Count == 0)
            {
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 중단 (축 정보 없음 — 모션 드라이버 확인)", LogLevel.Error);
                return;
            }
            var notHomed = allAxes.Where(a => !a.IsHomeDone).Select(a => a.AxisNo).ToList();
            if (notHomed.Count > 0)
            {
                _mainVM.AddLog($"[SEQ] PATTERN PRINT — 중단 (INITIALIZE 미수행, 미원점 축: {string.Join(", ", notHomed)})", LogLevel.Warning);
                // 오토런(MainDashboard.CheckPrerequisites)과 동일한 안내 팝업.
                Dialogs.Show(T("Log_PrereqNotHomed", string.Join(", ", notHomed)),
                    T("Log_PrereqDialogTitle"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            // 운전 모드가 Print Run 이면 올라간 인쇄 데이터가 있어야 한다 — 없는데 그냥 돌면
            // 모션만 도는 것을 인쇄한 것으로 오해한다. 여기서 이유를 대고 멈춘다.
            var runOpts = _mainVM.BuildPrintRunOptions(out string? blocked);
            if (blocked != null)
            {
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 중단 (" + blocked + ")", LogLevel.Warning);
                Dialogs.Show(blocked, "PATTERN PRINT",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            IsPrinting = true;
            _mainVM.SetSequenceRunning(true);   // 실행 중 화면 전환 차단

            var motion = _mainVM.Motion;
            var steps  = PatternPrintSequence.Build(machine, motion, runOpts);
            _printCts  = new System.Threading.CancellationTokenSource();
            var token  = _printCts.Token;

            // 진행 상태 초기화
            TotalSteps    = steps.Count;
            CurrentStep   = 0;
            StatusState   = PrintState.Running;
            StatusMessage = "인쇄 준비 중…";

            _mainVM.AddLog(
                $"[SEQ] PATTERN PRINT — 시작 ({steps.Count} 단계, {SelectedHeadPack}, " +
                $"W={WidthMm:F1}×L={LengthMm:F1}mm, {Dpi}dpi)", LogLevel.Info);

            try
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = steps[i];

                    // 상태 업데이트 (step.Name 은 번역 키 → Loc.T 로 번역)
                    CurrentStep   = i + 1;
                    StatusMessage = IJPSystem.Platform.HMI.Common.Loc.T(step.Name);
                    OnPropertyChanged(nameof(ProgressPercent));

                    await SequenceStepLogger.RunAsync(step, "PatternPrint", token, _mainVM.AddLog);
                }
                CurrentStep   = steps.Count;
                OnPropertyChanged(nameof(ProgressPercent));
                StatusState   = PrintState.Done;
                StatusMessage = "인쇄 완료";
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 완료", LogLevel.Success);
            }
            catch (OperationCanceledException)
            {
                StatusState   = PrintState.Stopped;
                StatusMessage = "사용자 STOP 으로 중단됨";
                _mainVM.AddLog("[SEQ] PATTERN PRINT — 사용자 STOP 으로 중단됨", LogLevel.Warning);
            }
            catch (TimeoutException ex)
            {
                StatusState   = PrintState.Failed;
                StatusMessage = $"타임아웃: {ex.Message}";
                _mainVM.AddLog($"[SEQ] PATTERN PRINT — 타임아웃: {ex.Message}", LogLevel.Error);
                _mainVM.AlarmVM?.RaiseAlarm("SEQ-MOTION-TIMEOUT");
            }
            catch (Exception ex)
            {
                StatusState   = PrintState.Failed;
                StatusMessage = $"실패: {ex.Message}";
                _mainVM.AddLog($"[SEQ] PATTERN PRINT — 실패: {ex.Message}", LogLevel.Error);
                _mainVM.AlarmVM?.RaiseAlarm("SEQ-STEP-FAIL");
            }
            finally
            {
                _printCts?.Dispose();
                _printCts = null;
                IsPrinting = false;
                _mainVM.SetSequenceRunning(false);
            }
        }
    }
}
