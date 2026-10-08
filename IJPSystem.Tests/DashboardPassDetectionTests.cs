using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Domain.Models.Printing;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 대시보드 애니메이션이 <b>주행(인쇄 스캔) 스텝을 어떻게 알아보는가</b>.
    ///
    /// <para>화면은 "패스 한 묶음 = N 스텝" 으로 나눠 주행을 가렸다(양방향 4 · 단방향 6).
    /// 그 N 이 운전 모드마다 다르다는 것이 2026-10-08 실장에서 드러났다 — Print Run 단방향은
    /// 패스마다 <c>Step_Print_StartSwath</c> 가 하나 더 붇어 7스텝인데 6으로 나눴다. 그러면
    /// 두 번째 패스부터 주행 스텝을 못 알아보고, 주행 내내 "인쇄 외 구간" 으로 떨어져 인쇄
    /// 밴드가 <b>시작과 동시에 꽉 찼다</b> — 이미 인쇄한 것처럼 보였다.</para>
    ///
    /// <para>여기서 박는 못은 하나다: <b>묶음 크기는 고정이 아니다.</b> 그러니 화면은
    /// 나누지 말고 <c>Step_Print_Scan</c> 의 번호 목록을 받아 써야 한다.</para>
    /// </summary>
    public class DashboardPassDetectionTests
    {
        private sealed class NoopJob : IPrintJobCommands
        {
            public string Name => "테스트";
            public void StartJob(int jobId) { }
            public void StartSwath(bool forward) { }
            public void SendImage(uint b, int p, int x, int y, int w) { }
            public void EndSwath() { }
            public void EndJob() { }
        }

        private static readonly uint[] Buffers = { 1, 2, 3, 4, 5, 6, 7, 8 };

        private static int[] ScanNumbers(PrintRunOptions opts) =>
            PrintPassSequence.Embedded(null!, null!, opts, 1)
                             .Where(s => s.Name == "Step_Print_Scan")
                             .Select(s => s.Number)
                             .ToArray();

        private static PrintRunOptions Opts(bool printRun, bool bidi, int swaths = 3) =>
            new PrintRunOptions
            {
                SwathCount    = swaths,
                SwathPitchMm  = 120,
                Bidirectional = bidi,
                Job           = printRun ? new NoopJob() : null,
                BufferIds     = Buffers,
            };

        // 실장에서 터진 구성 — Print Run 단방향은 패스 묶음이 7스텝이다(6 이 아니다)
        [Fact]
        public void PrintRun_Unidirectional_PassBlockIsSevenSteps()
        {
            var scans = ScanNumbers(Opts(printRun: true, bidi: false));

            // 2026-10-08 실장 로그와 같은 모양: 주행이 26 · 33 · 40 이었다.
            Assert.Equal(3, scans.Length);
            Assert.Equal(7, scans[1] - scans[0]);
            Assert.Equal(7, scans[2] - scans[1]);
        }

        /// <summary>
        /// ★묶음 크기를 상수로 둘 수 없다는 증거. 네 모드가 네 가지 값을 낸다.
        ///   Dry Run  양방향 4 · 단방향 6   (예전 코드가 알던 둘)
        ///   Print Run 양방향 5 · 단방향 7   (StartSwath 가 하나 더 붇는다)
        /// </summary>
        // 패스 묶음 크기는 운전 모드마다 다르다
        [Fact]
        public void PassBlockSize_DiffersByRunMode()
        {
            int Stride(bool printRun, bool bidi)
            {
                var s = ScanNumbers(Opts(printRun, bidi));
                Assert.Equal(3, s.Length);
                return s[1] - s[0];
            }

            Assert.Equal(4, Stride(printRun: false, bidi: true));
            Assert.Equal(6, Stride(printRun: false, bidi: false));
            Assert.Equal(5, Stride(printRun: true,  bidi: true));
            Assert.Equal(7, Stride(printRun: true,  bidi: false));
        }

        /// <summary>
        /// ★인터레이스가 있으면 <b>주행 수 ≠ 스와스 수</b>다. 화면 세로 밴드는 스와스 단위라야
        /// 한다 — 인터레이스 패스는 같은 자리를 촘촘하게 만들 뿐 옆으로 가지 않으므로, 주행
        /// 번호를 그대로 밴드 번호로 쓰면 덮인 폭이 두 배로 세어진다.
        ///
        /// <para>화면이 쓰는 셈(밴드 = 주행번호 ÷ 스와스당 주행수)을 그대로 박아 둔다.</para>
        /// </summary>
        // 인터레이스에서는 주행 수와 스와스 수가 다르다
        [Fact]
        public void Interlace_BandIsPerSwath_NotPerPass()
        {
            const int swaths = 2, passes = 2;

            var scans = ScanNumbers(new PrintRunOptions
            {
                SwathCount = swaths, SwathPitchMm = 120,
                PassCount  = passes, PassPitchMm  = 0.05,
                Bidirectional = false,
                Job = new NoopJob(), BufferIds = Buffers,
            });

            Assert.Equal(swaths * passes, scans.Length);

            int perSwath = scans.Length / swaths;
            Assert.Equal(passes, perSwath);

            var bands = Enumerable.Range(0, scans.Length).Select(i => i / perSwath).ToArray();
            Assert.Equal(new[] { 0, 0, 1, 1 }, bands);
        }

        /// <summary>
        /// 화면이 다시 묶음 산수로 돌아가지 않게 막는다. 번호를 세는 코드는 <b>목록</b>에서
        /// 받아야 하고, 헤드업 자리도 식이 아니라 이름으로 찾아야 한다.
        /// </summary>
        // 대시보드는 주행 스텝을 목록으로 받는다
        [Fact]
        public void Dashboard_ResolvesScanStepsFromList()
        {
            string view = File.ReadAllText(
                FindUp(@"IJPSystem.Platform.HMI\Views\Main\MainDashboardView.xaml.cs"));

            Assert.Contains("ScanStepNumbers()", view);
            Assert.DoesNotContain("stepsPerPass", view);
            Assert.DoesNotContain("4 * swath + 6", view);
        }

        /// <summary>
        /// 인쇄 영역은 <b>실제로 주행한 만큼</b>까지만 칠해야 한다. 티칭 구간 전체를 칠하면
        /// 잉크가 안 나간 자리가 찍힌 것처럼 보인다 — 이 장비에서 가장 나쁜 표시다.
        /// </summary>
        // 인쇄 영역은 주행 거리까지만 칠한다
        [Fact]
        public void Dashboard_FillsOnlyThePrintedLength()
        {
            string view = File.ReadAllText(
                FindUp(@"IJPSystem.Platform.HMI\Views\Main\MainDashboardView.xaml.cs"));

            Assert.Contains("fillLimit", view);
            Assert.Contains("PrintTravelMm", view);
            Assert.DoesNotContain("_passFill = 1.0", view);     // 패스 끝에서 전폭으로 밀던 식
            Assert.DoesNotContain("1.0 - t", view);             // 역방향을 반대편에서 채우던 식
        }


        private static string FindUp(string relative)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                string p = Path.Combine(d.FullName, relative);
                if (File.Exists(p)) return p;
            }
            throw new FileNotFoundException(relative);
        }
    }
}
