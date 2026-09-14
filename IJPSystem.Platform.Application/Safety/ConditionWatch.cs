using System;
using System.Threading;
using System.Threading.Tasks;

namespace IJPSystem.Platform.Application.Safety
{
    /// <summary>
    /// 조건이 <b>거짓 → 참</b>으로 바뀌는 순간을 백그라운드에서 잡는다(EMO 등).
    ///
    /// <para><b>왜 화면 타이머가 아닌가</b>(2026-09-14): 운전 중 EMO 감지가 대시보드의 100ms DispatcherTimer 안에
    /// 있었다. 화면 스레드가 큰 그림 그리기·대화상자로 막히면 그동안 틱이 안 돌아, 시퀀스 취소가 화면 사정에 따라
    /// 늦어질 수 있었다. 여기서는 스레드 풀에서 따로 돈다.</para>
    ///
    /// <para><b>에지로 부르는 이유</b>: 조건이 계속 참인 동안 매 주기 부르면 같은 알람·로그가 쌓인다.
    /// 조건을 "EMO 눌림 <b>그리고</b> 운전 중" 처럼 합쳐 두면, START 전에 이미 눌려 있던 EMO 도
    /// 운전이 시작되는 순간 참으로 바뀌어 잡힌다.</para>
    ///
    /// <para><paramref name="onRaised"/> 는 <b>백그라운드 스레드</b>에서 불린다. 거기서 던져도 감시는 계속된다.</para>
    /// </summary>
    public sealed class ConditionWatch : IDisposable
    {
        private readonly Func<bool> _condition;
        private readonly Action _onRaised;
        private readonly Action<Exception>? _onError;
        private readonly TimeSpan _period;
        private readonly CancellationTokenSource _stop = new();
        private bool _last;
        private int _started;

        public ConditionWatch(Func<bool> condition, Action onRaised, int periodMs = 50, Action<Exception>? onError = null)
        {
            _condition = condition ?? throw new ArgumentNullException(nameof(condition));
            _onRaised  = onRaised  ?? throw new ArgumentNullException(nameof(onRaised));
            _onError   = onError;
            _period    = TimeSpan.FromMilliseconds(Math.Max(10, periodMs));
        }

        /// <summary>감시를 시작한다. 두 번 불러도 한 번만 돈다.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            using var timer = new PeriodicTimer(_period);
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                    Poll();
            }
            catch (OperationCanceledException) { /* Dispose */ }
        }

        /// <summary>
        /// 한 번 본다. 거짓 → 참으로 바뀌었으면 <c>onRaised</c> 를 부르고 true 를 돌려준다.
        /// 루프가 부르는 것이지만, 시험이 시간 없이 에지 규칙만 볼 수 있게 열어 둔다.
        /// </summary>
        public bool Poll()
        {
            bool now;
            try { now = _condition(); }
            catch (Exception ex) { _onError?.Invoke(ex); return false; }   // 읽기 실패는 상태를 바꾸지 않는다

            bool raised = now && !_last;
            _last = now;
            if (!raised) return false;

            try { _onRaised(); }
            catch (Exception ex) { _onError?.Invoke(ex); }
            return true;
        }

        public void Dispose()
        {
            try { _stop.Cancel(); } catch { }
            _stop.Dispose();
        }
    }
}
