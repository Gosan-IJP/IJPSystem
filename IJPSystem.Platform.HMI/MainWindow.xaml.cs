using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.HMI.ViewModels;
using static IJPSystem.Platform.HMI.Common.Loc;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace IJPSystem.Platform.HMI
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            // 창 제목에 본체 DLL 의 수정시각을 붙인다 — 실장에서 DLL 을 복사한 뒤
            // 로그를 열지 않고도 "그 파일이 실제로 도는지"를 바로 확인하기 위해서다.
            // 호기도 같이 붙인다 — Config 폴더는 호기마다 모양이 같아서, 다른 호기 파일이 섞여도
            // 첫 화면에서는 알 수 없었다(AppConfig.json 의 MachineNo).
            string machine = IJPSystem.Platform.Infrastructure.Config.AppSettingsService.Current?.MachineNoText
                             ?? "호기 미지정";
            Title = $"{Title} — {machine} — {BuildInfo.Stamp}";
            BuildStampText.Text = $"{machine} · {BuildInfo.Stamp}";

            // DLL 을 손으로 복사하다 일부만 바꾸면 어긋난 조합이 되고, 그 조합은 한참 뒤
            // 엉뚱한 화면에서 MethodNotFound 로 죽는다. 여기서 눈에 띄게 세워 둔다.
            string? mismatch = BuildInfo.MismatchSummary();
            if (mismatch != null)
            {
                BuildStampText.Text = $"⚠ {machine} · {BuildInfo.Stamp} · 빌드 불일치";
                BuildStampText.Foreground = System.Windows.Media.Brushes.Tomato;
                BuildStampText.ToolTip = mismatch;
                IJPSystem.Platform.Common.Utilities.LoggerService.WriteToFile("WARN", "[BOOT] " + mismatch);
            }
        }
        // ── 제목 표시줄의 닫기(X) ────────────────────────────────────────────
        //
        // 종료는 <b>메뉴 EXIT 한 길</b>로만 가게 한다. X 를 남겨 두면 운전 중에 손이 스쳐도
        // 종료 확인 창이 뜨고, 그 창이 뜬 동안 조작이 멈춘다.
        //
        // ★막는 것은 <b>사용자가 누르는 길</b>뿐이다. 메뉴 EXIT 가 부르는 Close() 는 그대로
        //   동작하고, 종료 확인·드라이버 정리도 종전과 같다(WM_SYSCOMMAND 를 타지 않는다).
        //
        // ※Windows 기본 제목 표시줄에서는 버튼을 <b>지울 수</b> 없다 — 시스템 메뉴에서 [닫기]를
        //   빼면 X 가 <b>흐려지고 눌리지 않는</b> 상태가 된다(Alt+F4·작업표시줄 닫기도 같이 막힌다).
        //   버튼 자체를 없애려면 제목 표시줄을 통째로 직접 그려야 하고, 그러면 최소화·최대화도
        //   우리가 만들어야 한다. 얻는 것에 비해 잃는 것이 커서 여기까지만 한다.
        private const uint SC_CLOSE     = 0xF060;
        private const uint MF_BYCOMMAND = 0x0;

        [DllImport("user32.dll")] private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);
        [DllImport("user32.dll")] private static extern bool   DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);
        [DllImport("user32.dll")] private static extern bool   DrawMenuBar(IntPtr hWnd);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            // 창 핸들은 여기서 처음 생긴다 — 생성자에서는 아직 없다.
            try
            {
                IntPtr hWnd = new WindowInteropHelper(this).Handle;
                if (hWnd == IntPtr.Zero) return;

                IntPtr menu = GetSystemMenu(hWnd, false);
                if (menu == IntPtr.Zero) return;

                DeleteMenu(menu, SC_CLOSE, MF_BYCOMMAND);
                DrawMenuBar(hWnd);
            }
            catch (Exception ex)
            {
                // 닫기 버튼을 못 막았다고 앱이 안 뜨면 안 된다 — 남기고 넘어간다.
                IJPSystem.Platform.Common.Utilities.LoggerService.WriteToFile(
                    "WARN", $"[BOOT] 닫기 버튼 비활성화 실패: {ex.Message}");
            }
        }

        // 로그가 추가될 때마다 스크롤을 끝으로 내리는 핸들러
        private void LogScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentHeightChange > 0)
                (sender as ScrollViewer)?.ScrollToEnd();
        }

        // 모든 종료 경로의 단일 확인 지점.
        // (제목 표시줄 X·Alt+F4 는 OnSourceInitialized 에서 막았으므로 실질적으로 메뉴 EXIT 뿐이다)
        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            var vm = DataContext as MainViewModel;

            // 운전 중 종료 차단 — 메인 대시보드 Auto Print / Sequence·Pnid 화면의 Initialize·Purge 등
            // 어느 경로로 실행 중이든 데이터 유실·라인 정지 방지를 위해 종료를 막고 사유 안내
            if (vm?.IsOperationRunning == true)
            {
                Dialogs.Show(T("Msg_ExitBlockedRunning"), T("Msg_ExitBlockedTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                e.Cancel = true;
                return;
            }

            var result = Dialogs.Show(T("Msg_ExitConfirm"), T("Msg_ExitTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }


            vm?.OnApplicationClosing();
            // 드라이버 정리(IO/Motion/Vision)는 App.OnExit가 처리
        }
    }
}