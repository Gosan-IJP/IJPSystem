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
        // 참이 되는 순간에만 한 번 부른다
        [Fact]
        public void FiresOnceOnRisingEdge()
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
        // 미리 눌린 EMO 도 운전이 시작되는 순간 잡힌다
        [Fact]
        public void EmoPressedBeforehand_CaughtWhenRunStarts()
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

        // 조건 읽기나 처리가 던져도 감시는 계속된다
        [Fact]
        public void ConditionOrHandlerThrows_WatchContinues()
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

        // 시작하면 백그라운드에서 스스로 본다
        [Fact]
        public async Task Start_PollsInBackground()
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
