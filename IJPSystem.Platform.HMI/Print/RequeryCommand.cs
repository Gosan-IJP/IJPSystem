using System;
using System.Windows.Input;

namespace IJPSystem.Platform.HMI.Print
{
    /// <summary>
    /// MVVM 용 ICommand 구현 (CommandManager.RequerySuggested 기반).
    /// DXF Rasterizer 처럼 CanExecute 가 UI 상태(레이어 선택/결과 유무)에 따라
    /// 자동 재평가되어야 하는 경우에 사용한다.
    ///
    /// <para>예전 이름은 RelayCommand 였다(2026-09-13 개명). Domain.Common 의 RelayCommand 와 이름이
    /// 같아, HMI.Print 네임스페이스 안에서는 using 과 무관하게 이쪽이 잡혔다 — 같은 이름인데
    /// 버튼 활성화 갱신 방식이 달라(이쪽은 자동, 저쪽은 RaiseCanExecuteChanged 수동) 헷갈렸다.</para>
    /// </summary>
    public sealed class RequeryCommand : ICommand
    {
        private readonly Action<object?> _execute;
        private readonly Predicate<object?>? _canExecute;

        public RequeryCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
        public void Execute(object? parameter) => _execute(parameter);

        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }
}
