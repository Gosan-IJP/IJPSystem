using IJPSystem.Drivers.IO;
using IJPSystem.Drivers.IO.Comizoa;
using IJPSystem.Drivers.Motion;
using IJPSystem.Drivers.Motion.ACS;
using IJPSystem.Drivers.Motion.Comizoa;
using IJPSystem.Drivers.Vision;
using IJPSystem.Drivers.Vision.Imaqdx;
using IJPSystem.Drivers.Vision.Ebus;
using IJPSystem.Drivers.Vision.Hikrobot;
using IJPSystem.Machines.Pulse;
using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.Config;
using IJPSystem.Platform.Domain.Models.Motion;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.HMI.Common.Models;
using IJPSystem.Platform.HMI.ViewModels;
using IJPSystem.Platform.HMI.Views;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Diagnostics;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace IJPSystem.Platform.HMI
{
    public partial class App : System.Windows.Application
    {
        private IMachine? _machine;
        private bool _errorDialogOpen;   // 미처리 예외 창 중복(무한 중첩) 방지

        // 단일 인스턴스 가드 — 이미 실행 중일 때 재실행하면 드라이버(COM 포트/EtherCAT/카메라)를
        // 이중 점유하려다 장비가 오동작한다(실장 요청 2026-07-23). OS 뮤텍스로 두 번째 실행을 차단.
        private static System.Threading.Mutex? _singleInstanceMutex;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _singleInstanceMutex = new System.Threading.Mutex(true, @"Global\IJPSystem_HMI_Instance",
                                                              out bool isFirstInstance);
            if (!isFirstInstance)
            {
                Dialogs.Show("IJPSystem 이 이미 실행 중입니다.\n\n기존 창을 사용하세요. 이 창은 종료됩니다.",
                             "중복 실행", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown();
                return;
            }

            // 글로벌 미처리 예외 → LoggerService 에 기록 (다음 충돌 진단용)
            DispatcherUnhandledException += (s, ev) =>
            {
                ev.Handled = true; // 앱이 즉시 죽지 않게 막음
                if (!LogFatalDeduped("[UI thread]", ev.Exception)) return;

                // 같은 예외가 타이머 등에서 반복되면 창이 무한히 쌓이므로, 한 번에 하나만 표시.
                if (_errorDialogOpen) return;
                _errorDialogOpen = true;
                try
                {
                    Dialogs.Show($"미처리 예외:\n\n{ev.Exception.Message}\n\n자세한 내용은 C:\\Logs 의 .txt 로그를 확인하세요.",
                                    "Application Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally { _errorDialogOpen = false; }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
            {
                if (ev.ExceptionObject is Exception ex) LogFatalDeduped("[non-UI thread]", ex);
                else LoggerService.WriteToFile("FATAL", $"[non-UI thread] {ev.ExceptionObject}");
            };
            TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                LogFatalDeduped("[Task]", ev.Exception);
                ev.SetObserved();
            };

            // SplashWindow 즉시 표시 (이후 머신/드라이버 초기화 진행 상황 단계별 표시)
            var splashVM = new SplashViewModel();
            var splash   = new SplashWindow { DataContext = splashVM };
            splash.Show();

            try
            {
                // ① 현장 진단용 시작 배너 — 버전/비트수/관리자권한/OS (디버거 없이 환경 확인)
                LogStartupBanner();

                // 주소공간 감시 시작. 32비트라 천장이 낮고(2GB 또는 4GB), 거기에 닿으면
                // WPF 렌더가 0x80070008 로 죽는다 — 터지기 전에 로그로 보이게 한다.
                Common.MemoryWatchdog.Start();

                var loader = new ConfigLoader();

                var appSettings = await splashVM.RunStepAsync(
                    "System Configuration", "AppConfig.json 로드",
                    () => loader.LoadAppSettings(GetConfigPath("AppConfig.json")));
                IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Initialize(appSettings);

                // 장비 설정(노즐 헤드 사양 등) — 레시피 DB 와 <b>분리</b>한다. 레시피는 호기 간에
                // 복사해 다니지만 장비 설정이 따라오면 다른 장비의 피치·배율로 측정하게 된다.
                IJPSystem.Platform.Infrastructure.Config.MachineSettings.Initialize(
                    GetConfigPath("MachineData.db"));

                // 차트 축 글꼴 — 차트가 처음 그려지기 전에 정해야 한다.
                // Typeface 를 한 번 읽어 해석을 끝낸 뒤 로그를 남긴다(지연 해석이라 그냥 찍으면
                // 항상 "미해석"만 나온다 — 실제로 그래서 실장 로그가 쓸모없었다, 2026-08-07).
                Common.ChartFont.Configure(appSettings.ChartFontFile);
                _ = Common.ChartFont.Typeface;
                LoggerService.WriteToFile("INFO", $"[BOOT] 차트 축 글꼴: {Common.ChartFont.Description}");

                // 로그 보존 정리 — 기동 시 1회. 파일 수가 많으면 수 초 걸릴 수 있어 백그라운드로 돌린다
                // (스플래시 진행을 막지 않는다). 실패해도 기동에 영향 없음.
                int keepDays = appSettings.LogSaveDays;
                int maxMb    = appSettings.LogMaxTotalMB;
                _ = Task.Run(() => LogRetentionService.Cleanup(keepDays, maxMb));

                // 실장 진단: 실제로 읽은 설정 파일 경로와 파싱된 DriverMode 값을 기록.
                // 스플래시/화면이 Virtual 로 뜨는 원인(잘못된 파일/파싱 실패)을 이 로그로 즉시 확인.
                LoggerService.WriteToFile("INFO",
                    $"[Config] AppConfig 로드: {GetConfigPath("AppConfig.json")} → " +
                    $"DriverMode IO={appSettings.DriverMode.IO}, Motion={appSettings.DriverMode.Motion}, " +
                    $"Vision={appSettings.DriverMode.Vision}, Head={appSettings.DriverMode.Head}");

                // ── 드라이버 연결 ─────────────────────────────────────────────
                // ★각 단계가 <b>실제로 Connect() 까지</b> 한다. 예전에는 여기서 객체만 만들고
                //   연결은 뒤의 Machine Setup 이 몰아서 했다. 그래서 모터가 아예 분리돼 있어도
                //   "Motion Driver ✓" 가 먼저 찍히고 6초 뒤 Machine Setup 에서 멈췄다 —
                //   화면의 초록은 "연결됐다"로 읽히는데 사실이 아니었다(2026-09-21 10호기).
                //   이제 초록 ✓ 는 연결됨, 노랑 ! 는 미연결이며, 어디서 막혔는지 화면만 봐도 된다.
                //
                // ★순서 제약: Motion → IO. 코미조아 등 공유 EtherCAT 구성에서는 모션이 먼저
                //   마스터를 enumerate 해야 IO 가 그 위에 붙는다. 그래서 표시 순서도 모션이 먼저다
                //   (예전 화면은 I/O 가 위였지만 그때는 여기서 연결을 안 했으므로 순서가 무의미했다).
                var motionDriver = await splashVM.RunStepAsync(
                    "Motion Driver", $"{appSettings.DriverMode.Motion} Motion 드라이버 연결",
                    () => { var d = InitializeMotionDriver(); d.Connect(); return d; },
                    report: d => LinkStep(d.IsConnected, appSettings.DriverMode.Motion, "모션 컨트롤러"));

                var ioDriver = await splashVM.RunStepAsync(
                    "I/O Driver", $"{appSettings.DriverMode.IO} I/O 드라이버 연결",
                    () => { var d = InitializeIODriver(); d.Connect(); return d; },
                    report: d => LinkStep(d.IsConnected, appSettings.DriverMode.IO, "I/O 보드"));

                // 비전은 카메라가 여러 대라 "붙었다/안 붙었다"가 아니라 <b>몇 대 중 몇 대</b>다.
                // 실제로 GV 는 붙고 DW 만 실패했는데도 초록이었다 — 대수를 같이 보여준다.
                var visionDriver = await splashVM.RunStepAsync(
                    "Vision Driver", $"{appSettings.DriverMode.Vision} Vision 드라이버 연결",
                    () => { var d = InitializeVisionDriver(); d.Connect(); return d; },
                    report: d => CameraStep(d, appSettings.DriverMode.Vision));

                // ★헤드(Print Head)는 스플래시 단계가 아니다 — 여기서 물어봐야 답이 정해져 있다.
                //
                //   엔진은 앱이 뜬 뒤 MainViewModel 의 폴링이 스스로 띄운다(TryAutoStartEngine).
                //   즉 스플래시 시점에는 엔진이 아직 없는 것이 <b>정상</b>이라, 여기서 확인하면
                //   매 부팅 느낌표가 떴다. 항상 뜨는 경고는 경고가 아니라 배경 소음이 되고,
                //   안내 문구도 "[엔진 시작] 을 누르세요" 라 자동 시작과 어긋나 있었다.
                //   (실장 2026-09-09 — 사용자가 "항상 느낌표" 를 지적)
                //
                //   헤드 상태는 이후가 전부 맡는다: 상태 표시줄 HEAD, 자동 시작 로그,
                //   그리고 PCC 가 30초 안에 안 붙으면 뜨는 알림. 구성값(Head=Meteor/Virtual/None)은
                //   위의 [Config] 부팅 로그에 이미 남으므로 가상 여부도 로그로 따라갈 수 있다.

                _machine = await splashVM.RunStepAsync(
                    "Machine Setup", "PulseMachine 구성 + Motor Config 로드",
                    () => appSettings.MachineType.ToUpper() switch
                    {
                        "PULSE" => CreatePulse(loader, ioDriver, motionDriver, visionDriver),
                        _ => throw new NotSupportedException($"Unsupported: {appSettings.MachineType}"),
                    });

                // 드라이버 Connect 후 실제 로드된 네이티브 DLL(ComiEcatSdk 등) 경로·버전 기록
                LogLoadedNativeModules();

                // 축 상태를 주기적으로 남긴다 — 사고가 난 뒤의 한 줄로는 "언제부터 나빠졌나" 를 못 본다.
                StartStateRecorder(_machine);

                splashVM.MachineName = _machine.MachineName.ToUpper();

                // MainViewModel 은 DispatcherTimer 등을 만들기 때문에 UI 스레드에서 생성
                var mainVM = await splashVM.RunStepAsync(
                    "HMI 준비", "메인 ViewModel 구성 + 화면 진입",
                    () =>
                    {
                        var controller = new PulseController(_machine);
                        return new MainViewModel(controller);
                    },
                    background: false);

                // 마지막 ✓ 잠깐 보여주기
                await Task.Delay(350);

                // SplashWindow 가 먼저 인스턴스화되어 Application.MainWindow 로 잡히므로
                // 실제 메인 창을 명시적으로 지정 — 종료 커맨드(MainWindow.Close())가 올바른 창을 닫게 함
                var mainWindow = new MainWindow { DataContext = mainVM };
                Current.MainWindow = mainWindow;
                mainWindow.Show();
            }
            catch (Exception ex)
            {
                LoggerService.WriteToFile("FATAL", $"Startup failed: {ex}");
                Dialogs.Show($"Startup failed: {ex.Message}");
                Shutdown();
            }
            finally
            {
                splash.Close();
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 모든 종료 경로(메뉴 EXIT / X 버튼 / Alt+F4 / Shutdown)의 단일 정리 지점
            try { _machine?.Terminate(); }
            catch (Exception ex) { LoggerService.WriteToFile("ERROR", $"Machine.Terminate failed: {ex}"); }

            base.OnExit(e);
        }

        /// <summary>
        /// 드라이버 연결 단계의 표시 상태. 붙었으면 ✓, 못 붙었으면 <b>노랑 !</b> 다.
        ///
        /// <para>✗(Failed)로 두지 않는 이유: 기동을 막지 않기 때문이다. 모터를 떼고 비전만
        /// 시험하는 식으로 일부만 붙인 채 쓰는 일이 실제로 있다. 다만 "안 붙었다"는 사실은
        /// 반드시 화면에 남아야 한다 — 초록으로 덮으면 뒤에서 멈췄을 때 원인을 못 찾는다.</para>
        /// </summary>
        private static (InitStepStatus Status, string Description) LinkStep(bool connected, string mode, string what)
            => connected
                ? (InitStepStatus.Done,    $"{mode} — {what} 연결됨")
                : (InitStepStatus.Warning, $"{mode} — {what} 미연결 (C:\\Logs 확인)");

        /// <summary>비전 단계의 표시 상태 — 카메라는 여러 대라 대수로 말한다.</summary>
        private static (InitStepStatus Status, string Description) CameraStep(IVisionDriver vision, string mode)
        {
            var cams = vision.GetAllStatus();
            if (cams.Count == 0)
                return (InitStepStatus.Skipped, $"{mode} — 구성된 카메라 없음");

            int ok = cams.Count(c => c.IsConnected);
            if (ok == cams.Count)
                return (InitStepStatus.Done, $"{mode} — 카메라 {ok}/{cams.Count} 연결됨");

            string missing = string.Join(", ", cams.Where(c => !c.IsConnected).Select(c => c.CameraId));
            return (InitStepStatus.Warning, $"{mode} — 카메라 {ok}/{cams.Count} 연결 (미연결: {missing})");
        }

        private IMachine CreatePulse(ConfigLoader loader, IIODriver io, IMotionDriver motion, IVisionDriver vision)
        {
            var machine = new PulseMachine(io, motion, vision);
            machine.Config = loader.LoadMotionConfig(GetConfigPath(AppConstants.MotorConfigFile))
                             ?? new MotionAxisRoot();

            // machine.Initialize() 를 부르지 않는다 — 그 안은 세 드라이버의 Connect() 뿐이고,
            // 이제 각 스플래시 단계가 제 손으로 연결한다(그래야 ✓ 가 사실이 된다).
            // 여기서 또 부르면 ComiEcat LoadDevice 가 두 번 돌아 연결이 꼬인다.
            return machine;
        }

        /// <summary>AppConfig.json 의 DriverMode 값(대소문자·공백 무시). 미설정 시 Virtual.</summary>
        private static string DriverMode(Func<DriverModeSettings, string> pick)
            => (pick(AppSettingsService.Current?.DriverMode ?? new DriverModeSettings()) ?? "Virtual")
               .Trim().ToLowerInvariant();

        private IIODriver InitializeIODriver()
        {
            string path = GetConfigPath(AppConstants.IoConfigFile);
            var loader = new ConfigLoader();
            var ioConfig = loader.LoadIOConfig(path);

            IIODriver ioDriver = DriverMode(d => d.IO) switch
            {
                "comizoa"  => new ComizoaIODriver(),
                "ethercat" => new EtherCatIODriver(),
                _          => new VirtualIODriver(),   // Virtual / 미인식
            };
            ioDriver.Initialize(ioConfig.GetAllDevices());

            return ioDriver;
        }

        private IMotionDriver InitializeMotionDriver()
        {
            string path = GetConfigPath(AppConstants.MotorConfigFile);
            var loader = new ConfigLoader();
            var motionConfig = loader.LoadMotionConfig(path);

            IMotionDriver motionDriver = DriverMode(d => d.Motion) switch
            {
                // 실장 EtherCAT 설정(ComiEcatLibCfg.ini)을 Config 폴더에서 로드
                "comizoa" => new ComizoaMotionDriver { IniPath = GetConfigPath("ComiEcatLibCfg.ini") },
                "acs"     => new AcsMotionDriver(),
                _         => new VirtualMotionDriver(),  
            };
            if (motionConfig?.MotionAxisList != null)
            {
                motionDriver.Initialize(motionConfig.MotionAxisList);

                // 티칭 저장 범위를 드라이버와 무관하게 남긴다. Comizoa 드라이버 로그에만 있으면
                // Virtual 모드에서 설정이 빠진 걸 알 길이 없다 — 실제로 MotorConfig.json 에서
                // TeachLimit 줄이 사라진 채 범위 밖 값이 저장됐다(2026-08-10).
                var limits = motionConfig.MotionAxisList.Where(a => a.TeachLimit != null).ToList();
                LoggerService.WriteToFile("INFO", limits.Count == 0
                    ? $"[Config] 티칭 저장 범위 설정 없음 — {path}"
                    : $"[Config] 티칭 저장 범위: {string.Join(", ", limits.Select(a => $"{a.Name} {a.TeachLimitText}"))}");
            }

            return motionDriver;
        }
        private IVisionDriver InitializeVisionDriver()
        {
            string path = GetConfigPath(AppConstants.VisionConfigFile);
            var loader = new ConfigLoader();
            var root = loader.LoadVisionConfig(path);

            // 카메라별 Driver 지정(VisionConfig)이 우선, 없으면 전역 DriverMode.Vision.
            // 9호기처럼 벤더가 섞이면(JAI=eBUS / 하이크로봇=별도) 카메라마다 달라진다.
            string global = DriverMode(d => d.Vision);

            // ★단 Virtual 은 예외 — 카메라별 지정보다 전역이 이긴다.
            //   Virtual 은 "이 PC 에는 하드웨어가 없다"는 선언이라, 카메라별 Driver 가 이기면
            //   개발 PC 에서 벤더 SDK(MVS 등)를 로드하려다 실패하고 그 카메라만 미연결로 남는다.
            //   시뮬레이션이 목적인데 일부만 가상이 되는 셈이라 전 카메라를 가상으로 내린다.
            if (global == "virtual")
            {
                var overridden = root.VisionCameraList
                                     .Where(c => !string.IsNullOrWhiteSpace(c.Driver))
                                     .Select(c => $"{c.CameraId}={c.Driver}")
                                     .ToList();
                if (overridden.Count > 0)
                    LoggerService.WriteToFile("INFO",
                        $"[VISION] DriverMode.Vision=Virtual — VisionConfig 의 카메라별 Driver 무시(전 카메라 가상): {string.Join(", ", overridden)}");

                var virtualDriver = CreateVisionDriver("virtual");
                virtualDriver.Initialize(root.VisionCameraList);
                return virtualDriver;
            }

            var keys = root.VisionCameraList
                           .Select(c => CompositeVisionDriver.ResolveKey(c, global))
                           .Distinct(StringComparer.OrdinalIgnoreCase)
                           .ToList();

            // 드라이버가 한 종류뿐이면 다중화 계층을 끼우지 않는다 — 0호기 같은 단일 벤더
            // 장비의 동작 경로를 그대로 둔다.
            IVisionDriver visionDriver = keys.Count > 1
                ? new CompositeVisionDriver(global, CreateVisionDriver)
                : CreateVisionDriver(keys.Count == 1 ? keys[0] : global);

            visionDriver.Initialize(root.VisionCameraList);
            return visionDriver;
        }

        /// <summary>드라이버 키 → 인스턴스. 미인식 키는 Virtual 로 떨어져 앱이 뜨는 것을 막지 않는다.</summary>
        private static IVisionDriver CreateVisionDriver(string key) => key switch
        {
            "imaqdx"   => new ImaqdxVisionDriver(),      // 0호기 — NI-IMAQdx(niimaqdx.dll)
            "ebus"     => new EbusVisionDriver(),        // 9호기 드랍와처 — Pleora eBUS SDK(JAI)
            "hikrobot" => new HikrobotVisionDriver(),    // 9호기 글라스뷰 — Hikrobot MVS SDK
            _          => new VirtualVisionDriver(),
        };
        private static string GetConfigPath(string fileName) => PathUtils.GetConfigPath(fileName);

        // ── 같은 예외 반복 억제 ───────────────────────────────────────────────
        // 2026-09-03 실장: 렌더 스레드가 죽자 같은 COMException 이 초당 12번 올라왔고,
        // 한 번에 4KB 짜리 스택이 통째로 찍혔다. 20초 만에 로그가 이것만으로 찼고
        // <b>첫 발생</b>이 그 안에 파묻혔다 — 원인을 찾을 때 가장 필요한 한 줄이었는데.
        // 그래서 같은 예외(형식+첫 프레임)는 처음 한 번만 전체를 남기고, 뒤로는
        // 주기적으로 횟수만 요약한다.
        private static string _lastFatalKey = "";
        private static int _lastFatalCount;
        private static DateTime _lastFatalLogAt = DateTime.MinValue;
        private static readonly TimeSpan FatalRepeatSummaryInterval = TimeSpan.FromSeconds(10);

        /// <summary>FATAL 을 기록한다. 반복이라 요약만 남겼으면 <c>false</c>(대화상자도 띄우지 말 것).</summary>
        private static bool LogFatalDeduped(string tag, Exception ex)
        {
            string firstFrame = ex.StackTrace?.Split('\n')[0].Trim() ?? "";
            string key = $"{tag}|{ex.GetType().FullName}|{ex.Message}|{firstFrame}";

            if (key != _lastFatalKey)
            {
                // 앞의 반복이 요약되지 않고 끝났으면 마무리 줄을 남긴다.
                if (_lastFatalCount > 0)
                    LoggerService.WriteToFile("FATAL", $"[반복 종료] 위 예외가 {_lastFatalCount}회 더 발생했습니다.");

                _lastFatalKey   = key;
                _lastFatalCount = 0;
                _lastFatalLogAt = DateTime.Now;
                LoggerService.WriteToFile("FATAL", $"{tag} {ex}");
                return true;
            }

            _lastFatalCount++;
            if (DateTime.Now - _lastFatalLogAt < FatalRepeatSummaryInterval) return false;

            _lastFatalLogAt = DateTime.Now;
            LoggerService.WriteToFile("FATAL",
                $"[반복] 같은 예외가 {_lastFatalCount}회 발생 — {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        /// <summary>시작 배너: 앱 버전·프로세스 비트수·관리자권한·런타임·OS 를 1회 기록.</summary>
        private static void LogStartupBanner()
        {
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                string ver     = asm.GetName().Version?.ToString() ?? "?";
                string bitness = Environment.Is64BitProcess ? "x64(64bit)" : "x86(32bit)";

                // ★빌드 도장(InformationalVersion = "1.0.0+20261006-0805")을 같이 남긴다.
                //   어셈블리 버전은 1.0.0.0 으로 고정이라 <b>어느 빌드가 올라가 있는지</b>를 못 가린다 —
                //   현장 로그만 받아 보는 쪽에서는 이것이 유일한 단서다. 핫픽스를 올리고도
                //   적용됐는지 확인할 길이 없어 빌드 시각을 손으로 대조해 왔다.
                string stamp = asm
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion ?? "?";

                bool admin = false;
                try
                {
                    using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                    admin = new System.Security.Principal.WindowsPrincipal(id)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { /* 권한 조회 실패는 무시 */ }

                LoggerService.WriteToFile("INFO",
                    $"[BOOT] IJPSystem HMI v{ver} (빌드 {stamp}) | {bitness} | Admin={admin} | " +
                    $".NET {Environment.Version} | OS {Environment.OSVersion.Version} | PC {Environment.MachineName}");

                // 어셈블리 버전은 빌드마다 안 바뀌어 "새 DLL 이 적용됐는지"를 못 가린다 —
                // 실제로 로드된 파일의 경로·수정시각을 남겨야 복사가 먹었는지 확인할 수 있다.
                foreach (string line in Common.BuildInfo.DescribeLoaded())
                    LoggerService.WriteToFile("INFO", line);
            }
            catch { /* 배너 실패는 앱 진행에 영향 없음 */ }
        }

        /// <summary>
        /// 축 상태를 10초마다 CSV 로 남기기 시작한다(<c>C:\Logs\State-yyyy-MM-dd.csv</c>).
        ///
        /// <para><b>왜 축만인가</b>: 음압은 이미 본 로그에 추세로 남고 리포트가 그려 준다.
        /// 남은 구멍이 축이었다 — 추종오차가 몇 주에 걸쳐 커지는 것은 지금 어디에도 안 남는다.</para>
        ///
        /// <para>불감대를 둔다 — 장비가 서 있는 밤에는 줄이 쌓이지 않고, 5분마다 한 줄만 남아
        /// "기록기는 살아 있고 값이 안 변했다" 를 말한다. 운전 중에는 위치가 계속 바뀌므로
        /// 10초마다 한 줄이다(8시간 운전 ≈ 2,900줄 ≈ 0.7MB).</para>
        /// </summary>
        private static void StartStateRecorder(object? machine)
        {
            try
            {
                var m = machine as IJPSystem.Machines.Pulse.PulseMachine;
                var motion = m?.Motion;
                var axes   = m?.Config?.MotionAxisList;
                if (motion == null || axes == null || axes.Count == 0)
                {
                    LoggerService.WriteToFile("INFO", "[STATE] 축 정보가 없어 상태 기록을 시작하지 않습니다.");
                    return;
                }

                var channels = new List<StateRecorder.Channel>();
                foreach (var ax in axes)
                {
                    string id = ax.AxisNo;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    // 위치 — 0.01mm 보다 작은 움직임은 잡음으로 본다(엔코더 최저 자리가 떠는 폭).
                    channels.Add(new StateRecorder.Channel(
                        $"{id}.pos", () => motion.GetActualPosition(id), 0.01));

                    // 추종오차 — 이것이 서서히 커지는 것이 이 기록의 본래 목적이다.
                    channels.Add(new StateRecorder.Channel(
                        $"{id}.err", () => motion.GetStatus(id)?.FollowingError, 0.005));
                }

                // 주소공간 여유 — x86 이라 이것이 마르면 렌더가 죽는다. [MEM] 줄과 함께 보면
                // "언제부터 줄기 시작했나" 가 그래프로 보인다.
                channels.Add(new StateRecorder.Channel(
                    "mem.freeMB", () => Common.MemoryWatchdog.TotalFreeMb, 16.0, "F0"));

                StateRecorder.Start(channels);
            }
            catch (Exception ex)
            {
                // 기록기를 못 띄웠다고 장비가 안 뜨면 안 된다.
                LoggerService.WriteToFile("WARN", $"[STATE] 상태 기록을 시작하지 못했습니다 — {ExceptionText.Summary(ex)}");
            }
        }

        /// <summary>로드된 벤더 네이티브 DLL(ComiEcat/cmm 등)의 경로·파일버전 기록 — 비트수/버전 불일치 진단.</summary>
        private static void LogLoadedNativeModules()
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                bool any = false;
                foreach (System.Diagnostics.ProcessModule m in proc.Modules)
                {
                    string name = m.ModuleName ?? "";
                    if (name.IndexOf("Comi",   StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("cmm",    StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("niimaq", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    any = true;
                    string fver = "";
                    try { fver = m.FileVersionInfo?.FileVersion ?? ""; } catch { }
                    LoggerService.WriteToFile("INFO", $"[BOOT] 네이티브 모듈: {name} v{fver} @ {m.FileName}");
                }
                if (!any)
                    LoggerService.WriteToFile("WARN",
                        "[BOOT] 벤더 네이티브 모듈(ComiEcatSdk 등)이 로드되지 않음 — DriverMode Virtual 이거나 DLL 로드 실패 가능.");
            }
            catch { /* 모듈 열거 실패는 무시 */ }
        }
    }
}