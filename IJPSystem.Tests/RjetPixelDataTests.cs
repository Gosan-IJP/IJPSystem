using System;
using IJPSystem.Platform.Infrastructure.Print;
using IJPSystem.Platform.Infrastructure.Print.Rjet;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 발사 지도 → RJet 전송 모양 변환. <b>하드웨어가 없어도 전부 확인되는 자리</b>라
    /// 실장 전에 잡을 수 있는 오류는 거의 다 여기서 난다.
    ///
    /// <para>Meteor 는 비트를 포장하는 것이 전부였지만(MSB-first DWORD), RJet 은
    /// <b>엔코더 좌표를 PC 가 계산</b>한다. 이 셈이 틀리면 그림이 스캔 방향으로 늘거나
    /// 줄고, 그건 다 찍은 뒤에야 보인다.</para>
    /// </summary>
    public class RjetPixelDataTests
    {
        /// <summary>단계 배열로 패턴 하나. 행=스텝, 열=노즐.</summary>
        private static PrintPattern Pattern(byte[,] levels, double scanStepUm = 10.0) =>
            new() { Levels = levels, ScanStepUm = scanStepUm };

        // ── 희소성: 빈 스텝은 보내지 않는다 ────────────────────────────────

        [Fact]
        public void 방울이없는스텝은_위치목록에서_빠진다()
        {
            // 스텝 0,2 만 찍는다.
            var p = Pattern(new byte[,]
            {
                { 1, 0 },
                { 0, 0 },
                { 0, 1 },
            });

            var b = RjetPixelData.FromPattern(p, encoderUmPerCount: 10.0);

            Assert.Equal(2, b.PixelCount);
            Assert.Equal(new[] { 0, 2 }, b.Positions);
        }

        [Fact]
        public void 전부빈패턴은_거부된다()
        {
            var p = Pattern(new byte[,] { { 0, 0 }, { 0, 0 } });
            Assert.Throws<ArgumentException>(() => RjetPixelData.FromPattern(p, 10.0));
        }

        // ── 엔코더 좌표 ────────────────────────────────────────────────────

        [Fact]
        public void 위치는_스캔스텝을_엔코더카운트로_환산한다()
        {
            // 스텝 20µm, 엔코더 5µm/카운트 → 스텝마다 4카운트.
            var p = Pattern(new byte[,] { { 1 }, { 1 }, { 1 } }, scanStepUm: 20.0);

            var b = RjetPixelData.FromPattern(p, encoderUmPerCount: 5.0);

            Assert.Equal(new[] { 0, 4, 8 }, b.Positions);
        }

        [Fact]
        public void 스와스시작카운트가_위치에_더해진다()
        {
            var p = Pattern(new byte[,] { { 1 }, { 1 } }, scanStepUm: 10.0);

            var b = RjetPixelData.FromPattern(p, encoderUmPerCount: 10.0, startCount: 1000);

            Assert.Equal(new[] { 1000, 1001 }, b.Positions);
        }

        [Fact]
        public void 스캔스텝이_엔코더보다촘촘하면_거부된다()
        {
            // 서로 다른 스텝이 같은 카운트로 뭉쳐 방울이 조용히 사라지는 자리.
            var p = Pattern(new byte[,] { { 1 }, { 1 }, { 1 } }, scanStepUm: 2.0);

            var ex = Assert.Throws<ArgumentException>(
                () => RjetPixelData.FromPattern(p, encoderUmPerCount: 10.0));

            Assert.Contains("겹쳐", ex.Message);
        }

        [Fact]
        public void 엔코더분해능이_없으면_거부된다()
        {
            var p = Pattern(new byte[,] { { 1 } });
            Assert.Throws<ArgumentOutOfRangeException>(() => RjetPixelData.FromPattern(p, 0));
        }

        [Fact]
        public void 스캔스텝이_0이면_거부된다()
        {
            var p = Pattern(new byte[,] { { 1 } }, scanStepUm: 0);
            Assert.Throws<ArgumentException>(() => RjetPixelData.FromPattern(p, 10.0));
        }

        // ── 노즐 바이트 배치 ───────────────────────────────────────────────

        [Fact]
        public void 데이터는_픽셀마다_노즐수만큼_나란히_놓인다()
        {
            var p = Pattern(new byte[,]
            {
                { 1, 0, 3 },
                { 0, 2, 0 },
            });

            var b = RjetPixelData.FromPattern(p, 10.0);

            Assert.Equal(3, b.NozzleCount);
            Assert.Equal(6, b.TotalBytes);
            Assert.Equal(new byte[] { 1, 0, 3, 0, 2, 0 }, b.Data);
        }

        [Fact]
        public void 헤드노즐이_패턴보다많으면_남는자리는_0이다()
        {
            // 패턴은 2컬럼인데 헤드는 16노즐(RD16B).
            var p = Pattern(new byte[,] { { 1, 2 } });

            var b = RjetPixelData.FromPattern(p, 10.0, nozzleCount: 16);

            Assert.Equal(16, b.NozzleCount);
            Assert.Equal(16, b.TotalBytes);
            Assert.Equal(1, b.Data[0]);
            Assert.Equal(2, b.Data[1]);
            for (int i = 2; i < 16; i++) Assert.Equal(0, b.Data[i]);
        }

        [Fact]
        public void 헤드노즐이_패턴보다적으면_거부된다()
        {
            // 조용히 자르면 그림의 일부가 사라진 채 찍힌다 — 스와스 분할이 틀렸다는 신호다.
            var p = Pattern(new byte[,] { { 1, 1, 1 } });

            var ex = Assert.Throws<ArgumentException>(
                () => RjetPixelData.FromPattern(p, 10.0, nozzleCount: 2));

            Assert.Contains("잘려", ex.Message);
        }

        [Fact]
        public void 노즐역순헤드는_전체노즐수를_기준으로_뒤집는다()
        {
            var p = Pattern(new byte[,] { { 1, 2 } });

            var b = RjetPixelData.FromPattern(p, 10.0, nozzleCount: 4, reverseNozzleOrder: true);

            // 컬럼 0 → 노즐 3, 컬럼 1 → 노즐 2.
            Assert.Equal(new byte[] { 0, 0, 2, 1 }, b.Data);
        }

        // ── 파형 전압 배율 ─────────────────────────────────────────────────

        [Fact]
        public void 전압만_배율이걸리고_시간은_그대로다()
        {
            // {t,V, t,V, …}
            var basis = new[] { 0.0, 0.0, 1.5, 20.0, 3.0, 0.0 };

            var cp = RjetPixelData.ScaleVoltages(basis, 1.25);

            Assert.Equal(0.0, cp[0]);    // t
            Assert.Equal(0.0, cp[1]);    // V
            Assert.Equal(1.5, cp[2]);    // t — 안 바뀐다
            Assert.Equal(25.0, cp[3]);   // V — 20 × 1.25
            Assert.Equal(3.0, cp[4]);    // t
            Assert.Equal(0.0, cp[5]);
        }

        [Fact]
        public void 전압은_헤드상한에서_잘린다()
        {
            var basis = new[] { 0.0, 38.0 };

            // RD16B 상한 40V. 38 × 1.25 = 47.5 → 40 으로 조인다.
            var cp = RjetPixelData.ScaleVoltages(basis, 1.25, maxVolt: 40.0);

            Assert.Equal(0.0, cp[0]);
            Assert.Equal(40.0, cp[1]);
        }

        [Fact]
        public void 음전압도_상한에서_잘린다()
        {
            var basis = new[] { 0.0, -38.0 };

            var cp = RjetPixelData.ScaleVoltages(basis, 1.25, maxVolt: 40.0);

            Assert.Equal(-40.0, cp[1]);
        }

        [Fact]
        public void 제어점이_홀수개면_거부된다()
        {
            Assert.Throws<ArgumentException>(
                () => RjetPixelData.ScaleVoltages(new[] { 0.0, 10.0, 1.0 }, 1.0));
        }

        // ── 보관함: 번호는 목록 순번이다 ───────────────────────────────────

        [Fact]
        public void 보관함은_없는번호를_내주지않는다()
        {
            var store = new RjetImageStore();
            store.Set(new[] { new RjetPixelBlock(new[] { 0 }, new byte[] { 1 }, 1) });

            Assert.True(store.TryGet(0, out _));
            Assert.False(store.TryGet(1, out _));

            store.Clear();
            Assert.False(store.TryGet(0, out _));
        }
    }
}
