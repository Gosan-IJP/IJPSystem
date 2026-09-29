using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 헤드를 <b>이름으로</b> 고르는 규칙.
    ///
    /// <para>지금까지 배치를 가르는 기준은 <c>칩 수 &gt; 1</c> 이었다. 엡손 둘일 때는 그것으로
    /// 갈렸지만 셋째 헤드가 붙으면 깨진다. 그래서 이름을 먼저 보게 바꿨고, 여기서 지키는 것은
    /// <b>이름을 모를 때 종전과 똑같이 굴러야 한다</b>는 쪽이다 — 현장 레시피에는 이 칸이 없다.</para>
    /// </summary>
    public class HeadCatalogTests
    {
        // 아는 헤드 두 개가 목록에 있다
        [Fact]
        public void Catalog_HasBothEpsonHeads()
        {
            Assert.Contains(HeadCatalog.EpsonS800,  HeadCatalog.Names);
            Assert.Contains(HeadCatalog.EpsonS3200, HeadCatalog.Names);
        }

        // S3200 기본값이 도면과 맞는다
        [Fact]
        public void S3200Defaults_MatchDrawing()
        {
            var e = HeadCatalog.Find(HeadCatalog.EpsonS3200)!;

            Assert.Equal(3200, e.NozzleCount);
            Assert.Equal(4,    e.ChipCount);
            Assert.Equal(2,    e.Rows);
            Assert.Equal(400,  e.NozzlesPerRow);
            Assert.True(e.UsesChips);

            // 한 열 안 간격 = 실효 42.3333 의 두 배. 폭은 도면의 120.184mm.
            Assert.Equal(ChipHeadLayout.S3200EffectivePitchUm * 2, e.InRowPitchUm, precision: 4);
            Assert.Equal(120.184, e.HeadWidthMm, precision: 3);

            // 칩 수 × 열 × 열당 = 총 노즐 수. 이 셋이 어긋난 채로 목록에 들어가면
            // 고르는 순간 화면이 스스로 틀린 값을 채운다.
            Assert.Equal(e.NozzleCount, e.ChipCount * e.Rows * e.NozzlesPerRow);
        }

        // S800 기본값이 맞고 칩 헤드가 아니다
        [Fact]
        public void S800Defaults_AreCorrectAndChipless()
        {
            var e = HeadCatalog.Find(HeadCatalog.EpsonS800)!;

            Assert.Equal(800, e.NozzleCount);
            Assert.Equal(1,   e.ChipCount);
            Assert.Equal(84.7, e.InRowPitchUm, precision: 3);
            Assert.False(e.UsesChips);
            Assert.Equal(e.NozzleCount, e.ChipCount * e.Rows * e.NozzlesPerRow);
        }

        // 구분자가 달라도 같은 헤드로 본다
        [Theory]
        [InlineData("EPSON_S3200")]
        [InlineData("EPSON-S3200")]
        [InlineData("epson s3200")]
        [InlineData("  EpsonS3200  ")]
        public void NameMatching_IgnoresSeparatorsAndCase(string typed)
        {
            // 현장에서 손으로 적는 칸이다. 하이픈 하나로 "모르는 헤드" 가 되면 조용히
            // 칩 수 판단으로 떨어지는데, 그게 가장 찾기 어려운 종류다.
            Assert.Equal(HeadCatalog.EpsonS3200, HeadCatalog.Find(typed)?.Name);
        }

        // ── 옛 레시피 호환 ────────────────────────────────────────────────────

        // 이름이 없으면 종전대로 칩 수로 판단한다
        [Theory]
        [InlineData(null, 1, HeadCatalog.Geometry.Plain)]
        [InlineData("",   1, HeadCatalog.Geometry.Plain)]
        [InlineData(null, 4, HeadCatalog.Geometry.ChippedOverlap)]
        [InlineData("   ", 4, HeadCatalog.Geometry.ChippedOverlap)]
        public void NoName_FallsBackToChipCount(string? name, int chips, HeadCatalog.Geometry expected)
        {
            Assert.Equal(expected, HeadCatalog.ShapeOf(name, chips));
        }

        // 모르는 이름도 칩 수로 판단한다
        [Fact]
        public void UnknownName_FallsBackToChipCount()
        {
            // 후지 헤드처럼 아직 목록에 없는 것을 손으로 적어 넣어도 앱이 막지 않아야 한다.
            Assert.Equal(HeadCatalog.Geometry.Plain,          HeadCatalog.ShapeOf("DIMATIX_SAMBA", 1));
            Assert.Equal(HeadCatalog.Geometry.ChippedOverlap, HeadCatalog.ShapeOf("DIMATIX_SAMBA", 4));
        }

        // 이름이 칩 수보다 우선한다
        [Fact]
        public void Name_WinsOverChipCount()
        {
            // ★이것이 이 변경의 핵심이다. 칩 수 칸이 비어 1 로 읽혀도 이름이 S3200 이면 칩 배치다.
            Assert.Equal(HeadCatalog.Geometry.ChippedOverlap,
                         HeadCatalog.ShapeOf(HeadCatalog.EpsonS3200, 1));

            // 반대도 성립 — 이름이 S800 이면 칩 수가 잘못 들어 있어도 평면 배치다.
            Assert.Equal(HeadCatalog.Geometry.Plain,
                         HeadCatalog.ShapeOf(HeadCatalog.EpsonS800, 4));
        }
    }
}
