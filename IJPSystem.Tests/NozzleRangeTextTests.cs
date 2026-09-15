using IJPSystem.Platform.Infrastructure.Print;
using System;
using System.Linq;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 노즐 목록 구간 요약. 800개짜리 헤드에서 콤마 목록은 읽을 수 없는 숫자 벽이 된다 —
    /// 이 표기가 화면에서 "무엇을 쓰고 있는지"를 읽는 유일한 수단이라 정확해야 한다.
    /// </summary>
    public class NozzleRangeTextTests
    {
        // 연속 번호는 구간으로 접는다
        [Fact]
        public void ConsecutiveNumbers_CollapseToRange()
            => Assert.Equal("1~100", NozzleRangeText.Summarize(Enumerable.Range(1, 100)));

        // 끊긴 구간은 쉼표로 나눈다
        [Fact]
        public void SeparateRanges_CommaSeparated()
            => Assert.Equal("1~5, 10, 20~22",
                            NozzleRangeText.Summarize(new[] { 1, 2, 3, 4, 5, 10, 20, 21, 22 }));

        // 하나짜리는 번호만 적는다
        [Fact]
        public void SingleNumber_WrittenAlone()
            => Assert.Equal("437", NozzleRangeText.Summarize(new[] { 437 }));

        /// <summary>붙어 있으면 개수와 무관하게 구간 — 읽는 규칙이 하나여야 한다.</summary>
        // 두개짜리도 구간으로 적는다
        [Fact]
        public void TwoNumbers_WrittenAsRange()
            => Assert.Equal("5~6", NozzleRangeText.Summarize(new[] { 5, 6 }));

        /// <summary>정렬해서 주지 않아도 맞아야 한다 — 안 그러면 구간이 잘게 쪼개져 조용히 틀린다.</summary>
        // 뒤섞인 입력도 정렬해 접는다
        [Fact]
        public void ShuffledInput_SortedAndCollapsed()
            => Assert.Equal("1~3, 9", NozzleRangeText.Summarize(new[] { 3, 9, 1, 2 }));

        // 중복은 한번만 센다
        [Fact]
        public void Duplicates_CountedOnce()
            => Assert.Equal("7~8", NozzleRangeText.Summarize(new[] { 7, 8, 7, 8, 8 }));

        // 비어 있으면 빈 문자열
        [Fact]
        public void Empty_ReturnsEmptyString()
        {
            Assert.Equal("", NozzleRangeText.Summarize(Array.Empty<int>()));
            Assert.Equal("", NozzleRangeText.Summarize(null));
        }

        // 구간 목록을 그대로 얻을 수 있다
        [Fact]
        public void RangeList_Available()
        {
            var r = NozzleRangeText.Ranges(new[] { 1, 2, 3, 10, 11 });

            Assert.Equal(2, r.Count);
            Assert.Equal((1, 3),  r[0]);
            Assert.Equal((10, 11), r[1]);
        }

        /// <summary>구간이 너무 많으면 상태줄이 넘친다 — 앞부분만 보이고 나머지는 개수로.</summary>
        // 구간이 많으면 뒤는 개수로 줄인다
        [Fact]
        public void ManyRanges_TailSummarizedAsCount()
        {
            var many = Enumerable.Range(0, 10).Select(i => i * 10 + 1);   // 1,11,21,... 구간 10개

            string s = NozzleRangeText.Summarize(many, maxRanges: 3);

            Assert.StartsWith("1, 11, 21", s);
            Assert.Contains("구간 7개 더", s);
        }

        // 구간 수가 한도 이하면 그대로 적는다
        [Fact]
        public void RangesWithinLimit_WrittenInFull()
            => Assert.Equal("1~3", NozzleRangeText.Summarize(new[] { 1, 2, 3 }, maxRanges: 3));

        /// <summary>표기를 그대로 ADD( ) 안에 붙여 쓸 수 있어야 한다 — 그래서 구간 기호가 ~ 다.</summary>
        // 기본 구간기호는 입력문법과 같은 물결표다
        [Fact]
        public void DefaultRangeSymbol_IsTilde()
            => Assert.Contains("~", NozzleRangeText.Summarize(new[] { 1, 2, 3 }));

        /// <summary>실사용 규모에서 요약이 한 줄에 들어가는지 — 이게 이 기능의 목적이다.</summary>
        // 실사용 규모에서 한줄로 읽힌다
        [Fact]
        public void RealisticScale_ReadsOnOneLine()
        {
            var nozzles = Enumerable.Range(1, 100)
                          .Concat(new[] { 150 })
                          .Concat(Enumerable.Range(200, 51));

            string s = NozzleRangeText.Summarize(nozzles);

            Assert.Equal("1~100, 150, 200~250", s);
            Assert.True(s.Length < 30, $"요약이 너무 길다: {s.Length}자");
        }
    }
}
