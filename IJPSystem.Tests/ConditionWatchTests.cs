using IJPSystem.Platform.Application.Safety;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 운전 중 EMO 감시의 에지 규칙. 이 규칙이 틀리면 EMO 알람이 매 주기 쌓이거나(계속 참일 때 반복),
    /// START 전에 눌려 있던 EMO 를 놓친다(운전 시작 순간을 에지로 못 봄).
    /// </summary>
    public class ConditionWatchTests
    {
        [Fact]
        public void 참이_되는_순간에만_한_번_부른다()
        {
            bool cond = false;
            int raised = 0;
            using var w = new ConditionWatch(() => cond, () => raised++);

            w.Poll();
            cond = true;  w.Poll(); w.Poll(); w.Poll();
            Assert.Equal(1, raised);

            cond = false; w.Poll();
            cond = true;  w.Poll();
            Assert.Equal(2, raised);
        }

        /// <summary>조건을 "운전 중 && EMO" 로 합치면, 미리 눌린 EMO 도 운전 시작 순간 잡힌다.</summary>
        [Fact]
        public void 미리_눌린_EMO_도_운전이_시작되는_순간_잡힌다()
        {
            bool emo = true, running = false;
            int raised = 0;
            using var w = new ConditionWatch(() => running && emo, () => raised++);

            w.Poll();
            Assert.Equal(0, raised);

            running = true;
            w.Poll();
            Assert.Equal(1, raised);
        }

        [Fact]
        public void 조건_읽기나_처리가_던져도_감시는_계속된다()
        {
            int calls = 0, errors = 0;
            bool cond = false;
            using var w = new ConditionWatch(
                () => calls++ == 0 ? throw new InvalidOperationException("IO") : cond,
                () => throw new InvalidOperationException("handler"),
                onError: _ => errors++);

            w.Poll();                    // 읽기 실패
            cond = true;
            Assert.True(w.Poll());       // 에지는 잡힌다(처리기가 던져도)
            Assert.Equal(2, errors);
        }

        [Fact]
        public async Task 시작하면_백그라운드에서_스스로_본다()
        {
            bool cond = false;
            using var hit = new ManualResetEventSlim();
            using var w = new ConditionWatch(() => cond, () => hit.Set(), periodMs: 10);

            w.Start();
            await Task.Delay(30);
            cond = true;

            Assert.True(hit.Wait(TimeSpan.FromSeconds(2)));
        }
    }
}
