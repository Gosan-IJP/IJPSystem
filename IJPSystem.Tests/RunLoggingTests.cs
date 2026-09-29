using IJPSystem.Platform.Common.Utilities;
using System;
using System.Threading.Tasks;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 출하 후 분석용 로그 도구 — 운전 번호와 예외 요약. 둘 다 틀리면 로그는 남는데 쓸 수가 없다
    /// (번호가 겹치면 두 운전이 섞이고, 요약이 겉껍데기만 적으면 원인이 안 보인다).
    /// </summary>
    // ★RunContext 는 정적이다. 이 시험이 운전 번호를 쥐고 있는 동안 StateRecorderTests 가
    //   줄을 만들면 run 칸에 남의 번호가 섞여 들어가 그쪽이 깨진다(실제로 간헐 실패했다,
    //   2026-09-29). 같은 컬렉션에 넣어 병렬로 겹치지 않게 한다.
    [Collection("RunContext")]
    public class RunLoggingTests
    {
        // RunContext 는 정적이라 테스트끼리 섞이면 안 된다 — 이 클래스 안에서만 쓰고, 끝에는 반드시 비운다.

        // 운전 중에만 줄 끝 표지가 붙는다
        [Fact]
        public void RunTag_OnlyDuringRun()
        {
            string id = RunContext.Begin();
            try
            {
                Assert.StartsWith("R", id);
                Assert.Equal(id, RunContext.CurrentId);
                Assert.Contains(id, RunContext.Suffix);
            }
            finally { RunContext.End(id); }

            Assert.Null(RunContext.CurrentId);
            Assert.Equal("", RunContext.Suffix);
        }

        // 같은 초에 두 번 시작해도 번호가 겹치지 않는다
        [Fact]
        public void TwoStartsSameSecond_UniqueIds()
        {
            string a = RunContext.Begin();
            string b = RunContext.Begin();
            try
            {
                Assert.NotEqual(a, b);
            }
            finally { RunContext.End(b); RunContext.End(a); }
        }

        /// <summary>늦게 도착한 끝내기가 다음 운전의 번호를 지우면, 그 운전의 뒷줄이 전부 번호 없이 남는다.</summary>
        // 끝내기는 자기 번호일 때만 지운다
        [Fact]
        public void End_ClearsOnlyOwnId()
        {
            string first  = RunContext.Begin();
            string second = RunContext.Begin();
            try
            {
                RunContext.End(first);
                Assert.Equal(second, RunContext.CurrentId);
            }
            finally { RunContext.End(second); }
        }

        // 예외 요약에 종류와 안쪽 예외가 나온다
        [Fact]
        public void ExceptionSummary_IncludesTypeAndInner()
        {
            var ex = new InvalidOperationException("바깥", new System.IO.IOException("안쪽"));

            string s = ExceptionText.Summary(ex);

            Assert.Contains("InvalidOperationException: 바깥", s);
            Assert.Contains("IOException: 안쪽", s);
        }

        /// <summary>await 에서 새는 AggregateException 은 메시지가 "One or more errors occurred." 뿐이다.</summary>
        // 한 겹짜리 AggregateException 은 벗겨서 적는다
        [Fact]
        public void SingleAggregateException_Unwrapped()
        {
            var ex = new AggregateException(new TimeoutException("축 X 정지 대기 초과"));

            string s = ExceptionText.Summary(ex);

            Assert.StartsWith("TimeoutException: 축 X 정지 대기 초과", s);
        }

        // 상세에는 스택이 들어간다
        [Fact]
        public async Task Detail_IncludesStackTrace()
        {
            Exception? caught = null;
            try { await Throw(); }
            catch (Exception e) { caught = e; }

            string d = ExceptionText.Detail(caught);

            Assert.Contains("NotSupportedException", d);
            Assert.Contains(nameof(Throw), d);   // 어느 함수에서 났는지가 남아야 한다
        }

        private static async Task Throw()
        {
            await Task.Yield();
            throw new NotSupportedException("시험");
        }

        // 권한을 모르면 표시를 붙이지 않는다
        [Fact]
        public void UnknownRole_NoTag()
        {
            string before = SessionUser.Role;
            try
            {
                SessionUser.Role = "";
                Assert.Equal("", SessionUser.Tag);

                SessionUser.Role = "Engineer";
                Assert.Equal(" (Engineer)", SessionUser.Tag);
            }
            finally { SessionUser.Role = before; }
        }
    }
}
