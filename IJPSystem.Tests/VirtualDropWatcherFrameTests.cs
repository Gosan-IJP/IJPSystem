using System;
using System.Collections.Generic;
using System.Linq;
using IJPSystem.Drivers.Vision;
using IJPSystem.Platform.Domain.Models.Vision;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 가상 드랍와쳐 합성 프레임이 <b>실제 분석 경로를 통과하는지</b>.
    ///
    /// <para>
    /// 예전 합성 프레임은 액적 반경을 화면 비율(height/40)로 잡아, 2856×2848 에서 지름 142px
    /// = 97µm 가 됐다. 배경억제 커널(81px)보다 커서 닫힘 연산이 그 구멍을 못 메우고, 결과적으로
    /// 배경에도 액적이 남아 <b>차분이 0</b> 이 된다 — 대비 3, 검출은 노이즈, 2점 측정 속도 -2.41m/s
    /// (편차 38)라는 쓰레기 값이 나왔다(2026-08-10).
    /// </para>
    /// <para>
    /// 그래서 여기서는 합성 프레임만 보지 않고 <b>DropWatcherProcessor 로 실제 측정까지</b> 해서
    /// 설정한 속도가 되돌아오는지 확인한다. 가상 모드로 2점 측정을 검증할 수 있다는 뜻이다.
    /// </para>
    /// </summary>
    public class VirtualDropWatcherFrameTests
    {
        // 실장 CAM_DW (GOX-8105M-PGE) + DropWatcherConfig.json 과 같은 값.
        private const int    Width  = 2856;
        private const int    Height = 2848;
        private const double FovXUm = 1956.4;
        private const double Upp    = FovXUm / Width;      // 0.685 µm/px

        private const double Delay1Us = 890.0;
        private const double Delay2Us = 920.0;

        private static VirtualVisionDriver Driver()
        {
            var d = new VirtualVisionDriver();
            d.Initialize(new List<CameraDeviceInfo>
            {
                new() { CameraId = "CAM_DW", Name = "DWC", PixelWidth = Width, PixelHeight = Height },
            });
            return d;
        }

        /// <summary>DropWatcherConfig.json 의 실장 값(측정창·배경커널·피치)을 그대로 옮긴 설정.</summary>
        private static DropWatcherProcessorConfig ProcConfig() => new()
        {
            MicronsPerPixel   = Upp,
            DropletsAreDark   = true,
            BackgroundKernel  = 81,
            MinAreaPx         = 20,
            UseFixedNozzleRoi = true,
            NozzlePitchUm     = 84.7,
            MeasureAreaXUm    = 150,
            NozzleYPixel      = 0,
            MeasureStartUm    = 130,
            MeasureEndUm      = 910,
            FieldOfViewXUm    = FovXUm,
            FieldOfViewYUm    = 1950.9,
            MinContrast       = 20,
        };

        private static VisionImage Grab(VirtualVisionDriver d, double delayUs)
        {
            d.VirtualStrobeDelayUs = delayUs;
            return d.CaptureAsync("CAM_DW", saveToDisk: false).GetAwaiter().GetResult();
        }

        // 액적이 배경억제 커널보다 작다
        [Fact]
        public void Drop_SmallerThanBackgroundKernel()
        {
            var d = Driver();

            // 이 부등식이 깨지면 닫힘 연산이 액적을 배경으로 삼켜 검출이 통째로 죽는다.
            double diameterPx = d.VirtualDropDiameterUm / Upp;
            Assert.True(diameterPx < ProcConfig().BackgroundKernel,
                        $"액적 지름 {diameterPx:F0}px 이 배경커널 {ProcConfig().BackgroundKernel}px 이상입니다.");
        }

        // 프레임 품질이 경고 없이 통과한다
        [Fact]
        public void FrameQuality_PassesWithoutWarning()
        {
            var q = new DropWatcherProcessor(ProcConfig()).AnalyzeQuality(Grab(Driver(), Delay1Us));

            Assert.True(q.Contrast > ProcConfig().MinContrast,
                        $"대비 {q.Contrast:F0} — 액적이 배경억제에 먹혔습니다.");
            Assert.True(string.IsNullOrEmpty(q.Summary), $"품질 경고: {q.Summary}");
        }

        // 액적이 측정창 안에 들어온다
        [Fact]
        public void Drop_InsideMeasurementWindow()
        {
            var drops = new DropWatcherProcessor(ProcConfig()).DetectDroplets(Grab(Driver(), Delay2Us));

            Assert.NotEmpty(drops);
            Assert.All(drops, x => Assert.False(x.ClippedByWindow));

            // 늦은 쪽 지연이 창 안이면 이른 쪽도 안이다(낙하거리는 지연에 비례).
            var cfg = ProcConfig();
            Assert.All(drops, x => Assert.InRange(x.CentroidYPixel * Upp,
                                                  cfg.MeasureStartUm, cfg.MeasureEndUm));
        }

        // 검출 직경이 설정한 액적 크기와 맞는다
        [Fact]
        public void DetectedDiameter_MatchesConfiguredDropSize()
        {
            var d = Driver();
            var drops = new DropWatcherProcessor(ProcConfig()).DetectDroplets(Grab(d, Delay1Us));

            // 이진화·픽셀 격자 때문에 정확히 같을 수는 없다 — 15% 안이면 충분하다.
            double avg = drops.Average(x => x.DiameterMicron);
            Assert.InRange(avg, d.VirtualDropDiameterUm * 0.85, d.VirtualDropDiameterUm * 1.15);
        }

        /// <summary>
        /// 2점 측정의 핵심 — 두 지연의 ΔY 로 낸 속도가 설정한 속도와 같아야 한다.
        /// 이게 맞으면 실장 없이 Time Interval Measure 를 끝까지 검증할 수 있다.
        /// </summary>
        // 두 지연의 낙하거리차로 설정한 속도가 나온다
        [Fact]
        public void TwoDelays_DistanceDelta_GivesConfiguredVelocity()
        {
            var d = Driver();
            var proc = new DropWatcherProcessor(ProcConfig());

            var d1 = proc.DetectDroplets(Grab(d, Delay1Us));
            var d2 = proc.DetectDroplets(Grab(d, Delay2Us));

            Assert.NotEmpty(d1);
            Assert.Equal(d1.Count, d2.Count);          // 지연만 달라졌으니 검출 수는 같아야 한다

            double dtUs = Delay2Us - Delay1Us;
            var vel = d1.Zip(d2, (a, b) => (b.CentroidYPixel - a.CentroidYPixel) * Upp / dtUs).ToArray();

            Assert.All(vel, v => Assert.InRange(v, d.VirtualDropVelocityMps * 0.9,
                                                   d.VirtualDropVelocityMps * 1.1));
        }

        /// <summary>
        /// 토출 전(지연 &lt; <c>VirtualFireDelayUs</c>) 프레임에는 액적을 그리지 않는다.
        ///
        /// <para>
        /// "검출 0개" 를 요구하지는 않는다 — Otsu 는 순수 노이즈에서도 어딘가에서 잘라 얼룩을
        /// 만들고, 그 얼룩은 오히려 진짜 액적보다 크게 뭉친다(실측 137µm). 액적 없는 프레임을
        /// 걸러내는 것은 검출기가 아니라 <b>품질 게이트</b>라, 그쪽이 실제로 막는지를 본다.
        /// </para>
        /// </summary>
        // 토출 전 지연은 품질 게이트가 막는다
        [Fact]
        public void DelayBeforeEjection_BlockedByQualityGate()
        {
            var d = Driver();
            var proc = new DropWatcherProcessor(ProcConfig());

            var q = proc.AnalyzeQuality(Grab(d, d.VirtualFireDelayUs - 10));

            Assert.True(q.Contrast < ProcConfig().MinContrast,
                        $"액적 없는 프레임인데 대비가 {q.Contrast:F0} 입니다.");
            Assert.False(string.IsNullOrEmpty(q.Summary), "품질 경고가 없습니다.");
        }

        // ── 다른 해상도에서 잰 픽셀 격자 ──────────────────────────────────────
        // 1624px 샘플에서 잰 113.2px 을 2856px 프레임(실제 123.6px)에 쓰면 창이 액적에서 밀려
        // 24개 중 10개가 창에 걸린다(2026-08-11). 값은 나오는데 부피만 주기적으로 꺼져
        // 역추적이 어려운 증상이라, 경고로 잡아야 한다.

        // 다른 해상도의 픽셀 격자는 액적을 창 밖으로 민다
        [Fact]
        public void PixelGridFromOtherResolution_PushesDropOutOfWindow()
        {
            var cfg = ProcConfig();
            cfg.ExpectedImageWidth  = Width;
            cfg.ExpectedImageHeight = Height;
            cfg.NozzlePitchPx = 113.2;                 // 1624px 샘플에서 잰 값

            var drops = new DropWatcherProcessor(cfg).DetectDroplets(Grab(Driver(), Delay1Us));

            Assert.NotEmpty(drops);
            Assert.True(drops.Count(x => x.ClippedByWindow) > 0, "격자가 어긋났는데 걸린 액적이 없습니다.");
        }

        // 픽셀 격자가 다른 해상도에서 왔으면 경고한다
        [Fact]
        public void PixelGridFromOtherResolution_Warns()
        {
            var cfg = ProcConfig();
            cfg.ExpectedImageWidth  = 1624;            // 샘플 파일 크기로 저장돼 있는 상태
            cfg.ExpectedImageHeight = 1240;
            cfg.NozzlePitchPx = 113.2;

            string? warn = new DropWatcherProcessor(cfg).ValidatePixelGrid(Grab(Driver(), Delay1Us));

            Assert.NotNull(warn);
            Assert.Contains("1624", warn);
            Assert.Contains(Width.ToString(), warn);
            Assert.Contains("199", warn);              // 113.2 × (2856/1624) = 199.1 — 고쳐야 할 값
        }

        // 픽셀 격자를 안 쓰면 해상도가 달라도 경고하지 않는다
        [Fact]
        public void NoPixelGrid_DifferentResolution_NoWarning()
        {
            var cfg = ProcConfig();
            cfg.ExpectedImageWidth  = 1624;
            cfg.ExpectedImageHeight = 1240;
            // NozzlePitchPx = 0 → µm 에서 계산하므로 해상도와 무관하다

            Assert.Null(new DropWatcherProcessor(cfg).ValidatePixelGrid(Grab(Driver(), Delay1Us)));
        }

        // 해상도가 같으면 픽셀 격자를 써도 경고하지 않는다
        [Fact]
        public void SameResolution_PixelGrid_NoWarning()
        {
            var cfg = ProcConfig();
            cfg.ExpectedImageWidth  = Width;
            cfg.ExpectedImageHeight = Height;
            cfg.NozzlePitchPx = 123.6;

            Assert.Null(new DropWatcherProcessor(cfg).ValidatePixelGrid(Grab(Driver(), Delay1Us)));
        }

        /// <summary>해상도를 바꿔도 µm 기준이라 같은 크기·같은 속도가 나온다(비닝/크롭 대비).</summary>
        // 해상도가 절반이어도 같은 결과가 나온다
        [Fact]
        public void HalfResolution_SameResult()
        {
            int w = Width / 2, h = Height / 2;
            var d = new VirtualVisionDriver();
            d.Initialize(new List<CameraDeviceInfo>
            {
                new() { CameraId = "CAM_DW", Name = "DWC", PixelWidth = w, PixelHeight = h },
            });

            var cfg = ProcConfig();
            cfg.MicronsPerPixel = FovXUm / w;          // 검출기도 같은 규칙으로 스케일을 다시 잡는다
            var proc = new DropWatcherProcessor(cfg);

            var a = proc.DetectDroplets(Grab(d, Delay1Us));
            var b = proc.DetectDroplets(Grab(d, Delay2Us));
            Assert.NotEmpty(a);

            double dtUs = Delay2Us - Delay1Us;
            var vel = a.Zip(b, (p, q) => (q.CentroidYPixel - p.CentroidYPixel) * cfg.MicronsPerPixel / dtUs);
            Assert.All(vel, v => Assert.InRange(v, d.VirtualDropVelocityMps * 0.85,
                                                   d.VirtualDropVelocityMps * 1.15));
        }
    }
}
