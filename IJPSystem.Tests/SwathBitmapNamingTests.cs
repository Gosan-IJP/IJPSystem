using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 폭마다 따로 내보낸 그림(<c>…s1.bmp</c>)과 <b>대표 그림</b>(<c>{폴더이름}.bmp</c>)을
    /// 가르는 규칙.
    ///
    /// <para>★왜 시험하는가: <c>pattern.bin</c> 이 없는 옛 폴더에서는 폴더에서 고른 .bmp 한 장이
    /// 그대로 <b>인쇄 소스</b>가 된다. 폭별 그림이 생기기 전에는 .bmp 가 한 장뿐이라 아무거나
    /// 집어도 맞았지만, 이제는 잘못 집으면 둘째 폭을 첫 폭 자리에 찍는다 — 덜 찍히는 것과 달리
    /// 눈에 띄지 않고 잉크·글라스를 버린다.</para>
    /// </summary>
    public class SwathBitmapNamingTests
    {
        // 대표 그림은 폭별 그림이 아니다
        [Theory]
        [InlineData(@"C:\p\261019_111107\261019_111107.bmp")]
        [InlineData(@"C:\p\261019_111107\pattern.bmp")]
        [InlineData(@"C:\p\260822_215552\260822_215552.bmp")]
        public void RepresentativeBitmap_IsNotSwathBitmap(string path)
            => Assert.False(PrintJobFile.IsSwathBitmap(path));

        // 폭별·패스별 그림은 후보에서 빠진다
        [Theory]
        [InlineData(@"C:\p\261019_111107\261019_111107.s1.bmp")]
        [InlineData(@"C:\p\261019_111107\261019_111107.s2.bmp")]
        [InlineData(@"C:\p\261019_111107\261019_111107.s10.bmp")]
        [InlineData(@"C:\p\261019_111107\261019_111107.s1.p1.bmp")]
        [InlineData(@"C:\p\261019_111107\261019_111107.s3.p2.bmp")]
        [InlineData(@"C:\p\261019_111107\261019_111107.S2.BMP")]   // 대소문자 무관
        public void SwathBitmap_IsExcluded(string path)
            => Assert.True(PrintJobFile.IsSwathBitmap(path));

        /// <summary>
        /// 이름 가운데 s숫자 가 들어 있다고 폭별 그림인 것은 아니다 — 끝에 붙어야 한다.
        /// 사용자가 붙인 이름을 통째로 버리면 옛 폴더가 "패턴 없음" 이 된다.
        /// </summary>
        // 끝이 아닌 s숫자 는 폭 표시가 아니다
        [Theory]
        [InlineData(@"C:\p\x\sample.s1.원본.bmp")]
        [InlineData(@"C:\p\x\s1.bmp")]              // 폭 표시에는 앞에 이름이 붙는다
        [InlineData(@"C:\p\x\test_s1_final.bmp")]
        public void LookAlikeNames_AreKept(string path)
            => Assert.False(PrintJobFile.IsSwathBitmap(path));
    }
}
