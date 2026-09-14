using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.HMI.Common;
using IJPSystem.Platform.HMI.Services;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace IJPSystem.Platform.HMI.ViewModels
{
    // ── UI 바인딩용 단계 모델 (HMI 전용) ─────────────────────────────────────
    public class SequenceStep : ViewModelBase
    {
        public int Number  { get; init; }
        // 원본 번역 키 — 언어 변경 시 Name 을 다시 계산하기 위해 보존
        public string NameKey { get; init; } = "";

        // 표시명 — 보통 Loc.T(NameKey) 결과. 언어 변경 시 ViewModel 이 재할당.
        private string _name = "";
        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value);
        }

        public Func<CancellationToken, Task> Action { get; init; } = _ => Task.CompletedTask;

        private StepStatus _status = StepStatus.Waiting;
        public StepStatus Status
        {
            get => _status;
            set
            {
                if (SetProperty(ref _status, value))
                {
                    OnPropertyChanged(nameof(StatusIcon));
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(IsRunning));
                }
            }
        }

        private string _elapsed = "-";
        public string Elapsed
        {
            get => _elapsed;
            set => SetProperty(ref _elapsed, value);
        }

        public string StatusIcon => Status switch
        {
            StepStatus.Waiting => "⬜",
            StepStatus.Running => "▶",
            StepStatus.Done    => "✅",
            StepStatus.Failed  => "❌",
            StepStatus.Aborted => "⏹",
            _ => ""
        };

        public string StatusText => Status switch
        {
            StepStatus.Waiting => "Wait",
            StepStatus.Running => "Running",
            StepStatus.Done    => "Completed",
            StepStatus.Failed  => "Failed",
            StepStatus.Aborted => "Stopped",
            _ => ""
        };

        public bool IsRunning => Status == StepStatus.Running;
    }

    // ── SequenceViewModel ─────────────────────────────────────────────────────
    public class SequenceViewModel : ViewModelBase
    {
        private readonly MainViewModel      _mainVM;
        private readonly Domain.Interfaces.IMotionService _motion;
        private CancellationTokenSource?    _cts;
        private readonly ManualResetEventSlim _pauseGate = new(true);

        private readonly RelayCommand _startCmd;
        private readonly RelayCommand _pauseResumeCmd;
        private readonly RelayCommand _abortCmd;

        public ObservableCollection<SequenceDefinition> Sequences   { get; } = new();
        public ObservableCollection<SequenceStep>       ActiveSteps { get; } = new();
        public ObservableCollection<string>             ExecutionLogs { get; } = new();

        private SequenceDefinition? _selectedSequence;
        public SequenceDefinition? SelectedSequence
        {
            get => _selectedSequence;
            set
            {
                if (SetProperty(ref _selectedSequence, value))
                {
                    RebuildActiveSteps();
                    RefreshCommands();
                }
            }
        }

        private SequenceState _state = SequenceState.Idle;
        public SequenceState State
        {
            get => _state;
            set
            {
                if (SetProperty(ref _state, value))
                {
                    OnPropertyChanged(nameof(StateText));
                    OnPropertyChanged(nameof(StateBadgeColor));
                    OnPropertyChanged(nameof(PauseResumeLabel));
                    RefreshCommands();
                }
            }
        }

        private double _progress;
        public double Progress
        {
            get => _progress;
            set => SetProperty(ref _progress, value);
        }

        private string _progressText = "0 / 0";
        public string ProgressText
        {
            get => _progressText;
            set => SetProperty(ref _progressText, value);
        }

        public string StateText => State switch
        {
            SequenceState.Idle      => "READY",
            SequenceState.Running   => "RUNNING",
            SequenceState.Paused    => "PAUSED",
            SequenceState.Completed => "DONE",
            SequenceState.Aborted   => "ABORTED",
            SequenceState.Error     => "ERROR",
            _ => "READY"
        };

        public string StateBadgeColor => State switch
        {
            SequenceState.Running   => "#1D4ED8",
            SequenceState.Paused    => "#92400E",
            SequenceState.Completed => "#166534",
            SequenceState.Aborted   => "#7C2D12",
            SequenceState.Error     => "#7F1D1D",
            _ => "#334155"
        };

        public string PauseResumeLabel => State == SequenceState.Paused ? "▶  RESUME" : "⏸  PAUSE";

        public ICommand StartCommand       => _startCmd;
        public ICommand PauseResumeCommand => _pauseResumeCmd;
        public ICommand AbortCommand       => _abortCmd;

        public SequenceViewModel(MainViewModel mainViewModel)
        {
            _mainVM = mainViewModel;
            _motion = mainViewModel.Motion;

            // 정렬 시퀀스가 쓸 서비스를 꽂는다. ??= 인 이유: 글라스 화면이 이미 꽂아 두었다면
            // 그쪽이 낫다 — 거기서 고른 패턴을 알고 있어 패턴이 여러 개여도 헤매지 않는다.
            GlassAlignServices.Current ??= new Infrastructure.Vision.GlassAlignService(new GlassAlignContext(mainViewModel));

            _startCmd = new RelayCommand(
                async _ => await RunSequenceAsync(),
                _ => SelectedSequence != null &&
                     State is SequenceState.Idle or SequenceState.Completed
                          or SequenceState.Aborted or SequenceState.Error);

            _pauseResumeCmd = new RelayCommand(
                _ => TogglePause(),
                _ => State is SequenceState.Running or SequenceState.Paused);

            _abortCmd = new RelayCommand(
                _ => Abort(),
                _ => State is SequenceState.Running or SequenceState.Paused);

            // Registry 로부터 SequenceDefinition 받아오면서 현재 언어로 Name/Description 번역
            foreach (var def in SequenceRegistry.GetAll())
            {
                def.Name        = IJPSystem.Platform.HMI.Common.Loc.T(def.NameKey);
                def.Description = IJPSystem.Platform.HMI.Common.Loc.T(def.DescriptionKey);
                Sequences.Add(def);
            }

            SelectedSequence = Sequences.FirstOrDefault();
        }

        // ── 실행 엔진 ─────────────────────────────────────────────────────────
        private async Task RunSequenceAsync()
        {
            if (SelectedSequence is not { } seq) return;   // 끝 로그도 시작한 시퀀스 이름으로 남긴다

            // 시퀀스 동작은 활성 레시피의 티칭 포인트를 참조하므로 적용된 레시피가 없으면 거부
            if (string.IsNullOrEmpty(_mainVM.RecipeVM.ActiveRecipeName))
            {
                _mainVM.AddLog($"[SEQ] {SelectedSequence.Name} 중단 — 적용된 레시피 없음", LogLevel.Warning);
                _mainVM.AlarmVM.RaiseAlarm("SEQ-NO-ACTIVE-RECIPE");
                return;
            }

            // 미해제 알람이 남아 있으면 시퀀스 시작 거부 (알람 클리어 후 재시도)
            if (_mainVM.HasActiveAlarm)
            {
                _mainVM.AddLog($"[SEQ] {SelectedSequence.Name} 중단 — 미해제 알람 존재", LogLevel.Warning);
                Dialogs.Show(
                    "미해제 알람이 있습니다.\n알람 화면에서 알람을 모두 해제(Clear)한 뒤 다시 시도하세요.",
                    "시퀀스 시작 불가",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            _cts = new CancellationTokenSource();
            _pauseGate.Set();

            // 정렬 구간에 들어가면 대시보드 애니메이션이 따라오게 한다. 단계마다 열고 닫지 않고
            // <b>구간이 이어지는 동안 하나</b>를 들고 있는다 — 단계 사이마다 껐다 켜면 메인 화면의
            // 글라스가 한 프레임씩 파킹 자리로 튄다. 실패로 return 하는 길이 있어 finally 가 내린다.
            IDisposable? alignScope = null;

            // ── 운전 기록 시작 ── 자동 인쇄와 같은 방식이다(MainDashboardViewModel.RunAutoPrintAsync).
            // 시퀀스 화면에서 돌린 INITIALIZE·PURGE 도 출하 후에는 똑같이 추적 대상이다.
            string runId    = RunContext.Begin();
            var    runStart = DateTime.Now;
            _mainVM.AddLog($"[RUN] ▶ {runId} 시퀀스 '{seq.Name}' 시작{SessionUser.Tag}", LogLevel.Info);
            foreach (var line in _mainVM.DescribeRunContext())   // 항목마다 따로 잡으므로 여기서 새지 않는다
                _mainVM.AddLog($"[RUN]   {line}", LogLevel.Info);

            // 시퀀스 실제 실행 시작 — 화면 전환 차단 ON (try/finally 로 OFF 보장)
            _mainVM.SetSequenceRunning(true);
            try
            {

            RebuildActiveSteps();
            State    = SequenceState.Running;
            Progress = 0; //진행율 초기화
            ExecutionLogs.Clear(); //로그 초기화

            int total = ActiveSteps.Count;
            AddExecLog($"[{SelectedSequence.Name}] 시퀀스 시작 ({total} 단계)");
            _mainVM.AddLog($"[SEQ] {SelectedSequence.Name} 시작", LogLevel.Info);

            for (int i = 0; i < ActiveSteps.Count; i++)
            {
                try { await Task.Run(() => _pauseGate.Wait(_cts.Token), _cts.Token); }
                catch (OperationCanceledException) { break; }

                if (_cts.Token.IsCancellationRequested) break;

                var step = ActiveSteps[i];

                bool isAlign = step.NameKey.StartsWith("Step_GlassAlign_", StringComparison.Ordinal);
                if (isAlign && alignScope == null)
                    alignScope = IJPSystem.Platform.Application.Sequences.GlassAlignServices.BeginRun();
                else if (!isAlign && alignScope != null)
                {
                    alignScope.Dispose();
                    alignScope = null;
                }

                step.Status  = StepStatus.Running;
                step.Elapsed = "-";
                UpdateProgress(i, total);
                AddExecLog($"Step {step.Number}  {step.Name}");

                var sw = Stopwatch.StartNew();
                try
                {
                    await SequenceStepLogger.RunAsync(
                        step.Number, step.NameKey, step.Action,
                        SelectedSequence?.Name ?? "Sequence", _cts.Token, _mainVM.AddLog);
                    sw.Stop();
                    step.Elapsed = $"{sw.Elapsed.TotalSeconds:F1}s";
                    step.Status  = StepStatus.Done;
                    UpdateProgress(i + 1, total);
                    AddExecLog($"  → 완료 ({step.Elapsed})");
                }
                catch (OperationCanceledException)
                {
                    step.Status = StepStatus.Aborted;
                    break;
                }
                catch (TimeoutException ex)
                {
                    step.Status = StepStatus.Failed;
                    AddExecLog($"  → 타임아웃: {ex.Message}");
                    // 스택은 SequenceStepLogger 가 이미 파일에 남겼다 — 여기서 또 쓰면 두 번 찍힌다.
                    _mainVM.AddLog($"[SEQ] Step {step.Number} 타임아웃: {ExceptionText.Summary(ex)}", LogLevel.Error);
                    State = SequenceState.Error;
                    _mainVM.AlarmVM.RaiseAlarm("SEQ-STEP-TIMEOUT");
                    return;
                }
                catch (Exception ex)
                {
                    step.Status = StepStatus.Failed;
                    AddExecLog($"  → 실패: {ex.Message}");
                    _mainVM.AddLog($"[SEQ] Step {step.Number} 실패: {ExceptionText.Summary(ex)}", LogLevel.Error);
                    State = SequenceState.Error;
                    _mainVM.AlarmVM.RaiseAlarm("SEQ-STEP-FAIL");
                    return;
                }
            }

            if (_cts.IsCancellationRequested)
            {
                State = SequenceState.Aborted;
                AddExecLog("⏹ 시퀀스 중단됨");
                _mainVM.AddLog($"[SEQ] {seq.Name} 중단", LogLevel.Warning);
            }
            else
            {
                State    = SequenceState.Completed;
                Progress = 100;
                AddExecLog($"✅ [{seq.Name}] 완료");
                _mainVM.AddLog($"[SEQ] {seq.Name} 완료", LogLevel.Success);
            }

            }
            finally
            {
                alignScope?.Dispose();
                _mainVM.SetSequenceRunning(false);

                // ── 운전 기록 끝 ── 실패로 return 한 길도 여기를 지난다. 번호를 지우기 전에 남긴다.
                string outcome = State switch
                {
                    SequenceState.Completed => "완료",
                    SequenceState.Aborted   => "중단",
                    SequenceState.Error     => "실패",
                    _                       => State.ToString(),
                };
                _mainVM.AddLog(
                    $"[RUN] ■ {runId} 시퀀스 '{seq.Name}' {outcome} · 총 {(DateTime.Now - runStart).TotalSeconds:F1}s",
                    State == SequenceState.Completed ? LogLevel.Info : LogLevel.Warning);
                RunContext.End(runId);
            }
        }

        private void TogglePause()
        {
            if (State == SequenceState.Running)
            {
                _pauseGate.Reset();
                State = SequenceState.Paused;
                _mainVM.SetSequenceRunning(false);   // 일시정지 → 화면 전환 허용
                AddExecLog("⏸ 일시정지 — 현재 단계 완료 후 정지됩니다");
            }
            else if (State == SequenceState.Paused)
            {
                _pauseGate.Set();
                State = SequenceState.Running;
                _mainVM.SetSequenceRunning(true);    // 재개 → 화면 전환 차단
                AddExecLog("▶ 재개됨");
            }
        }

        private void Abort()
        {
            _pauseGate.Set();
            _cts?.Cancel();
        }

        private void RebuildActiveSteps()
        {
            ActiveSteps.Clear();
            if (SelectedSequence == null) return;
            var machine = _mainVM.GetController().GetMachine();
            foreach (var def in SelectedSequence.BuildSteps(machine, _motion))
                ActiveSteps.Add(new SequenceStep
                {
                    Number  = def.Number,
                    NameKey = def.Name,
                    Name    = IJPSystem.Platform.HMI.Common.Loc.T(def.Name),
                    Action  = def.Action,
                });
        }

        /// <summary>언어 변경 시 호출 — 진행 중이어도 표시명만 갱신</summary>
        public void RefreshStepNames()
        {
            foreach (var s in ActiveSteps)
                s.Name = IJPSystem.Platform.HMI.Common.Loc.T(s.NameKey);

            // Sequences (선택 리스트)의 Name/Description 도 키 기반이면 재번역
            foreach (var def in Sequences)
            {
                def.Name        = IJPSystem.Platform.HMI.Common.Loc.T(def.NameKey);
                def.Description = IJPSystem.Platform.HMI.Common.Loc.T(def.DescriptionKey);
            }
        }

        private void UpdateProgress(int done, int total)
        {
            Progress     = total == 0 ? 0 : (double)done / total * 100;
            ProgressText = $"{done} / {total}  ({(int)Progress}%)";
        }

        private void AddExecLog(string message)
        {
            string entry = $"[{DateTime.Now:HH:mm:ss}]  {message}";
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                ExecutionLogs.Insert(0, entry);
                if (ExecutionLogs.Count > 50) ExecutionLogs.RemoveAt(ExecutionLogs.Count - 1);
            });
        }

        private void RefreshCommands()
        {
            _startCmd.RaiseCanExecuteChanged();
            _pauseResumeCmd.RaiseCanExecuteChanged();
            _abortCmd.RaiseCanExecuteChanged();
        }
    }
}
