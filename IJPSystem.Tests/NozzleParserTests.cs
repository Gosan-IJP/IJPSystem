using IJPSystem.Platform.Infrastructure.Print;
using System.Collections.Generic;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 노즐 선택 입력창의 문법. 여기서 나온 번호가 그대로 사용 노즐이 되므로, 해석이 바뀌면
    /// 사용자가 늘 치던 식이 다른 노즐을 고른다 — 지금 받아 주는 느슨한 입력(줄바꿈, 래퍼 없는 목록,
    /// a-b, ALL, 범위 밖 잘라내기, 닫는 괄호 누락)을 그대로 지킨다.
    /// </summary>
    public class NozzleParserTests
    {
        private static List<int> Parse(string input, out List<string> invalid, int min = 1, int max = 10)
            => NozzleParser.Parse(input, min, max, out invalid);

        [Fact]
        public void ADD_뒤의_DEL_은_빼고_남긴다()
        {
            var r = Parse("ADD(1~10); DEL(4~6)", out var invalid);

            Assert.Equal(new[] { 1, 2, 3, 7, 8, 9, 10 }, r);
            Assert.Empty(invalid);
        }

        /// <summary>순서대로 적용한다 — 먼저 뺀 것은 뒤의 ADD 가 되살린다.</summary>
        [Fact]
        public void 명령은_입력_순서대로_적용한다()
            => Assert.Equal(new[] { 1, 2, 3 }, Parse("DEL(2); ADD(1~3)", out _));

        [Fact]
        public void 홀짝은_범위를_한정할_수_있다()
            => Assert.Equal(new[] { 1, 3, 5 }, Parse("ADD(ODD:1~6)", out _));

        [Fact]
        public void 홀짝과_ALL_을_단독으로_쓰면_전체_범위다()
        {
            Assert.Equal(new[] { 2, 4, 6, 8, 10 }, Parse("ADD(EVEN)", out _));
            Assert.Equal(10, Parse("ALL", out _).Count);
        }

        /// <summary>LabVIEW 입력창이 여러 줄이라 줄바꿈으로 나눠 쓴다.</summary>
        [Fact]
        public void 줄바꿈도_명령_구분자다()
            => Assert.Equal(new[] { 1, 3 }, Parse("ADD(1~3)\r\nDEL(2)", out _));

        [Fact]
        public void 래퍼가_없으면_ADD_로_본다()
            => Assert.Equal(new[] { 1, 2, 5, 6, 7 }, Parse("1,2,5~7", out _));

        [Fact]
        public void 하이픈_범위와_역순_범위도_받는다()
        {
            Assert.Equal(new[] { 1, 2, 3 }, Parse("ADD(1-3)", out _));
            Assert.Equal(new[] { 3, 4, 5 }, Parse("ADD(5~3)", out _));
        }

        [Fact]
        public void 닫는_괄호가_없어도_받는다()
            => Assert.Equal(new[] { 1, 2, 3 }, Parse("ADD(1~3", out _));

        /// <summary>일부라도 범위 안이면 잘라서 쓰고, 전부 밖이면 무시된 토큰으로 알린다.</summary>
        [Fact]
        public void 범위_밖은_잘라내고_전부_밖이면_무효로_알린다()
        {
            Assert.Equal(new[] { 8, 9, 10 }, Parse("ADD(8~15)", out var partial));
            Assert.Empty(partial);

            Assert.Empty(Parse("ADD(20)", out var outside));
            Assert.Equal(new[] { "20" }, outside);
        }

        [Fact]
        public void 숫자가_아닌_항목은_무효로_알리고_나머지는_쓴다()
        {
            var r = Parse("ADD(1, abc, 3)", out var invalid);

            Assert.Equal(new[] { 1, 3 }, r);
            Assert.Equal(new[] { "abc" }, invalid);
        }

        [Fact]
        public void 빈_입력은_빈_목록이다()
        {
            Assert.Empty(Parse("  ", out var invalid));
            Assert.Empty(invalid);
        }
    }
}
