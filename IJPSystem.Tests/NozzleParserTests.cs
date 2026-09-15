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

        // ADD 뒤의 DEL 은 빼고 남긴다
        [Fact]
        public void DelAfterAdd_RemovesFromSet()
        {
            var r = Parse("ADD(1~10); DEL(4~6)", out var invalid);

            Assert.Equal(new[] { 1, 2, 3, 7, 8, 9, 10 }, r);
            Assert.Empty(invalid);
        }

        /// <summary>순서대로 적용한다 — 먼저 뺀 것은 뒤의 ADD 가 되살린다.</summary>
        // 명령은 입력 순서대로 적용한다
        [Fact]
        public void Commands_AppliedInInputOrder()
            => Assert.Equal(new[] { 1, 2, 3 }, Parse("DEL(2); ADD(1~3)", out _));

        // 홀짝은 범위를 한정할 수 있다
        [Fact]
        public void OddEven_CanBeRangeLimited()
            => Assert.Equal(new[] { 1, 3, 5 }, Parse("ADD(ODD:1~6)", out _));

        // 홀짝과 ALL 을 단독으로 쓰면 전체 범위다
        [Fact]
        public void OddEvenAll_Alone_CoverFullRange()
        {
            Assert.Equal(new[] { 2, 4, 6, 8, 10 }, Parse("ADD(EVEN)", out _));
            Assert.Equal(10, Parse("ALL", out _).Count);
        }

        /// <summary>LabVIEW 입력창이 여러 줄이라 줄바꿈으로 나눠 쓴다.</summary>
        // 줄바꿈도 명령 구분자다
        [Fact]
        public void Newline_SeparatesCommands()
            => Assert.Equal(new[] { 1, 3 }, Parse("ADD(1~3)\r\nDEL(2)", out _));

        // 래퍼가 없으면 ADD 로 본다
        [Fact]
        public void NoWrapper_TreatedAsAdd()
            => Assert.Equal(new[] { 1, 2, 5, 6, 7 }, Parse("1,2,5~7", out _));

        // 하이픈 범위와 역순 범위도 받는다
        [Fact]
        public void AcceptsHyphenAndReversedRanges()
        {
            Assert.Equal(new[] { 1, 2, 3 }, Parse("ADD(1-3)", out _));
            Assert.Equal(new[] { 3, 4, 5 }, Parse("ADD(5~3)", out _));
        }

        // 닫는 괄호가 없어도 받는다
        [Fact]
        public void AcceptsMissingClosingParen()
            => Assert.Equal(new[] { 1, 2, 3 }, Parse("ADD(1~3", out _));

        /// <summary>일부라도 범위 안이면 잘라서 쓰고, 전부 밖이면 무시된 토큰으로 알린다.</summary>
        // 범위 밖은 잘라내고 전부 밖이면 무효로 알린다
        [Fact]
        public void OutOfRange_Clipped_AllOutside_ReportedInvalid()
        {
            Assert.Equal(new[] { 8, 9, 10 }, Parse("ADD(8~15)", out var partial));
            Assert.Empty(partial);

            Assert.Empty(Parse("ADD(20)", out var outside));
            Assert.Equal(new[] { "20" }, outside);
        }

        // 숫자가 아닌 항목은 무효로 알리고 나머지는 쓴다
        [Fact]
        public void NonNumericItems_ReportedInvalid_RestUsed()
        {
            var r = Parse("ADD(1, abc, 3)", out var invalid);

            Assert.Equal(new[] { 1, 3 }, r);
            Assert.Equal(new[] { "abc" }, invalid);
        }

        // 빈 입력은 빈 목록이다
        [Fact]
        public void EmptyInput_EmptyList()
        {
            Assert.Empty(Parse("  ", out var invalid));
            Assert.Empty(invalid);
        }
    }
}
