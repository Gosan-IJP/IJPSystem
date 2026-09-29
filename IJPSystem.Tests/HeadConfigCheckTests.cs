using IJPSystem.Platform.Infrastructure.Config;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 레시피의 헤드 종류와 PCC cfg 의 <c>HeadType</c> 맞춰 보기.
    ///
    /// <para>이 둘이 어긋나면 <b>어느 쪽도 오류를 내지 않는다</b> — 엔진은 자기 cfg 대로 찍고
    /// 화면은 자기 배치대로 그린다. "인쇄는 도는데 결과가 이상하다" 로만 나타나서, 말해 주지
    /// 않으면 헤드·잉크·정렬부터 뒤지게 된다.</para>
    /// </summary>
    public class HeadConfigCheckTests
    {
        [Fact]
        public void SameHead_IsOk()
        {
            Assert.Equal(HeadConfigCheck.Verdict.Ok,
                HeadConfigCheck.Compare("EPSON_S800", "EPSON_S800", cfgExists: true));
        }

        // 구분자가 달라도 같은 헤드다 — cfg 는 벤더 표기라 우리 표기와 다를 수 있다
        [Theory]
        [InlineData("EPSON_S3200", "EPSON-S3200")]
        [InlineData("EPSON_S3200", "epson s3200")]
        [InlineData("EpsonS3200",  "EPSON_S3200")]
        public void SameHead_IgnoresSeparatorsAndCase(string recipe, string cfg)
        {
            Assert.Equal(HeadConfigCheck.Verdict.Ok,
                HeadConfigCheck.Compare(recipe, cfg, cfgExists: true));
        }

        // ★이것을 잡으려고 만든 검사다
        [Fact]
        public void DifferentHead_IsMismatch()
        {
            Assert.Equal(HeadConfigCheck.Verdict.Mismatch,
                HeadConfigCheck.Compare("EPSON_S3200", "EPSON_S800", cfgExists: true));

            Assert.Equal(HeadConfigCheck.Verdict.Mismatch,
                HeadConfigCheck.Compare("EPSON_S800", "EPSON_S3200", cfgExists: true));
        }

        // 목록에 없는 헤드끼리도 비교된다 — 후지 헤드를 손으로 적어 넣어도 검사가 살아 있어야 한다
        [Fact]
        public void UnknownHeads_StillCompared()
        {
            Assert.Equal(HeadConfigCheck.Verdict.Ok,
                HeadConfigCheck.Compare("DIMATIX_SAMBA", "DIMATIX-SAMBA", cfgExists: true));

            Assert.Equal(HeadConfigCheck.Verdict.Mismatch,
                HeadConfigCheck.Compare("DIMATIX_SAMBA", "EPSON_S800", cfgExists: true));
        }

        // ── 경고를 내면 안 되는 자리 ──────────────────────────────────────────

        // 옛 레시피에는 헤드 종류 칸이 없다. 여기서 경고하면 현장 레시피 전부가 빨개진다.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void NoHeadTypeInRecipe_IsNotChecked(string? recipeHead)
        {
            Assert.Equal(HeadConfigCheck.Verdict.NotChecked,
                HeadConfigCheck.Compare(recipeHead, "EPSON_S800", cfgExists: true));

            // cfg 가 없어도 마찬가지다 — 판단 근거 자체가 없다
            Assert.Equal(HeadConfigCheck.Verdict.NotChecked,
                HeadConfigCheck.Compare(recipeHead, "", cfgExists: false));
        }

        // 파일이 없는 쪽이 더 급하다 — 헤드가 말없이 가상으로 떨어진다
        [Fact]
        public void MissingCfg_ReportedBeforeHeadType()
        {
            Assert.Equal(HeadConfigCheck.Verdict.CfgMissing,
                HeadConfigCheck.Compare("EPSON_S800", "EPSON_S800", cfgExists: false));
        }

        // cfg 는 있는데 HeadType 줄이 없으면 "맞다" 가 아니라 "모른다" 다
        [Fact]
        public void CfgWithoutHeadType_IsSilentNotOk()
        {
            Assert.Equal(HeadConfigCheck.Verdict.CfgSilent,
                HeadConfigCheck.Compare("EPSON_S800", "", cfgExists: true));
        }

        // HeadCatalog.SameHead — 한쪽이라도 비면 "같다" 가 아니다
        [Theory]
        [InlineData(null, "EPSON_S800")]
        [InlineData("EPSON_S800", null)]
        [InlineData("", "")]
        public void SameHead_EmptyIsNeverEqual(string? a, string? b)
        {
            Assert.False(HeadCatalog.SameHead(a, b));
        }
    }
}
