using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Domain.Common;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Print;

namespace IJPSystem.Platform.HMI.Nozzle
{
    /// <summary>
    /// 노즐 선택 화면 로직. (LabVIEW "20_Screen_Nozzle Select.vi" 대응)
    ///
    /// <para>
    /// 선택 상태는 <b>여기 있는 집합 하나</b>가 기준이고, 막대 드래그·빠른 버튼·명령어 입력
    /// 셋 다 같은 집합을 고친다. 무엇으로 바꿨든 결과가 즉시 전역(Using Nozzle)에 반영된다 —
    /// "적용을 눌렀는지" 를 기억해야 하는 화면은 실수를 부른다.
    /// </para>
    /// <para>
    /// 명령어 입력만 [적용]이 필요하다. 타이핑 도중의 미완성 문자열이 그대로 적용되면 안 되기 때문.
    /// 대신 치는 동안 막대에 결과를 미리 칠해 준다.
    /// </para>
    /// </summary>
    public sealed class NozzleSelectViewModel : INotifyPropertyChanged
    {
        // 헤드별 노즐 범위 — HeadSpec 하나만 본다. 화면마다 다른 숫자를 들고 있으면
        // 여기서 "적용 완료" 라고 표시된 뒤 토출 단계에서 조용히 빠진다.
        // const 가 아닌 이유: 헤드가 바뀌면 장비 설정에서 값이 바뀐다.
        public static int MinNozzle => HeadSpec.FirstNozzle;
        public static int MaxNozzle => HeadSpec.LastNozzle;

        private readonly SortedSet<int> _selected = new();

        public NozzleSelectViewModel()
        {
            ApplyCommand   = new RelayCommand(_ => ApplyInput());
            SelectAllCommand = new RelayCommand(_ => Replace(AllNozzles(), "전체"));
            // 앞·뒤 절반 — 번호를 반으로 가른다. 열 단위가 아니라 <b>헤드를 가로로 반</b> 자르는 것이라
            // [A열]·[B열] 과 겹치지 않는다. (예전의 [홀수]·[짝수] 는 A열·B열과 같은 것을 집었다.)
            SelectFirstHalfCommand  = new RelayCommand(_ => Replace(FirstHalf(),  FirstHalfLabel));
            SelectSecondHalfCommand = new RelayCommand(_ => Replace(SecondHalf(), SecondHalfLabel));
            InvertCommand  = new RelayCommand(_ => Replace(AllNozzles().Where(n => !_selected.Contains(n)), "반전"));
            ClearCommand   = new RelayCommand(_ => Replace(Array.Empty<int>(), "해제"));

            BuildGroupButtons();

            // 전역에 범위 밖 번호가 들어 있을 수 있다(헤드 사양이 바뀌었거나 옛 레시피).
            // 그대로 받으면 "사용 152 / 128" 같은 표시가 나오고, 토출 단계에서 조용히 빠진다.
            var stored = NozzleControlGlobal.Instance.UsingNozzle.UsingNozzles;
            int dropped = 0;
            foreach (int n in stored)
            {
                if (n >= MinNozzle && n <= MaxNozzle) _selected.Add(n);
                else dropped++;
            }

            RefreshSelection(
                dropped > 0 ? $"저장된 선택 중 범위({MinNozzle}~{MaxNozzle}) 밖 {dropped}개를 뺐습니다 — 사용 {_selected.Count}개"
                : _selected.Count > 0 ? $"현재 사용 노즐 {_selected.Count}개"
                : null);
        }

        public int FirstNozzle  => MinNozzle;
        public int TotalNozzles => MaxNozzle - MinNozzle + 1;

        /// <summary>
        /// 막대를 몇 줄로 나눌지 — <b>칩 수 × 열 수</b>. S800 = 1×2 = 2줄, S3200 = 4×2 = 8줄.
        /// 화면이 헤드 생김새와 같아야 "칩3 A열만 끄기" 같은 조작이 눈으로 된다.
        /// </summary>
        public int Rows => RowNozzles.Count > 0 ? RowNozzles.Count : HeadSpec.SelectionRows;

        /// <summary>
        /// 줄마다 어느 노즐이 어느 순서로 놓이는가 — 헤드의 실제 배치 그대로.
        /// S800 은 위 줄(A열)이 홀수, 아래 줄(B열)이 짝수다.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<int>> RowNozzles { get; private set; }
            = Array.Empty<IReadOnlyList<int>>();

        /// <summary>칩 수. 1 이면 칩 단위 버튼을 감춘다(칩이 없는 헤드에서 의미 없는 줄이 생긴다).</summary>
        public int ChipCount => HeadSpec.ChipCount;

        public bool HasChips => ChipCount > 1;

        /// <summary>
        /// 칩·열 단위 빠른 선택 버튼. 헤드 구조가 바뀌면 버튼도 따라 바뀐다 —
        /// 개수를 코드에 박아 두면 S3200 에서 칩3·칩4 버튼이 없다.
        /// </summary>
        public IReadOnlyList<GroupButton> ChipButtons { get; private set; } = Array.Empty<GroupButton>();
        public IReadOnlyList<GroupButton> RowButtons  { get; private set; } = Array.Empty<GroupButton>();

        /// <summary>빠른 선택 버튼 하나 — 칩 또는 열 한 덩어리를 켜고 끈다.</summary>
        public sealed class GroupButton
        {
            public GroupButton(string label, IReadOnlyList<int> nozzles, string hint,
                               ICommand add, ICommand remove)
            {
                Label = label; Nozzles = nozzles; Hint = hint;
                AddCommand = add; RemoveCommand = remove;
            }

            public string Label { get; }
            public IReadOnlyList<int> Nozzles { get; }

            /// <summary>이 버튼이 실제로 집는 번호. 툴팁에 그대로 띄운다.</summary>
            public string Hint { get; }

            /// <summary>툴팁 한 줄 — 무엇을 집는지 먼저, 조작법은 그 다음.</summary>
            public string ToolTip => $"{Label} = {Hint}\n왼쪽 클릭 = 선택에 더함 / 오른쪽 클릭 = 뺌";
            /// <summary>왼쪽 클릭 = 이 덩어리를 선택에 <b>더한다</b>.</summary>
            public ICommand AddCommand { get; }
            /// <summary>오른쪽 클릭 = <b>뺀다</b>. 한 칩만 빼는 조작이 잦다.</summary>
            public ICommand RemoveCommand { get; }
        }

        /// <summary>
        /// 칩·열 버튼과 막대 줄 배치를 만든다. 셋 다 <b>헤드 배치 하나</b>(<see cref="HeadSpec.AllPositions"/>)
        /// 에서 나오므로, [A열] 버튼이 집는 노즐과 막대 위 줄과 인쇄가 어긋날 수 없다.
        /// </summary>
        private void BuildGroupButtons()
        {
            var positions = HeadSpec.AllPositions().ToList();

            ChipButtons = NozzleGroups.ByChip(positions, MinNozzle, MaxNozzle).Select(ToButton).ToList();
            RowButtons  = NozzleGroups.ByRow (positions, MinNozzle, MaxNozzle).Select(ToButton).ToList();
            RowNozzles  = NozzleGroups.Lines (positions, MinNozzle, MaxNozzle);
        }

        private GroupButton ToButton(NozzleGroups.Group g)
            => new(g.Label, g.Nozzles, g.Hint,
                   new RelayCommand(_ => AddNozzles(g.Nozzles, g.Label)),
                   new RelayCommand(_ => RemoveNozzles(g.Nozzles, g.Label)));

        private void AddNozzles(IReadOnlyList<int> nozzles, string what)
        {
            foreach (int n in nozzles) _selected.Add(n);
            RefreshSelection($"{what} 선택 — 사용 {_selected.Count}개");
        }

        private void RemoveNozzles(IReadOnlyList<int> nozzles, string what)
        {
            foreach (int n in nozzles) _selected.Remove(n);
            RefreshSelection($"{what} 해제 — 사용 {_selected.Count}개");
        }

        // ── 선택 상태 ─────────────────────────────────────────────────────
        private IReadOnlyCollection<int> _selectedView = Array.Empty<int>();
        /// <summary>막대가 그릴 현재 선택.</summary>
        public IReadOnlyCollection<int> Selected
        {
            get => _selectedView;
            private set { _selectedView = value; OnPropertyChanged(); }
        }

        private IReadOnlyCollection<int>? _preview;
        /// <summary>입력 중인 명령의 결과 미리보기. null 이면 미리보기 없음.</summary>
        public IReadOnlyCollection<int>? PreviewSelection
        {
            get => _preview;
            private set { _preview = value; OnPropertyChanged(); }
        }

        /// <summary>선택을 구간으로 접은 표기 — <c>1~100, 150, 200~250</c>.</summary>
        public string UsingNozzleText => _selected.Count == 0
            ? "(선택 없음)"
            : NozzleRangeText.Summarize(_selected);

        public string CountText => $"사용 {_selected.Count} / {TotalNozzles}";

        // ── 입력 ──────────────────────────────────────────────────────────
        private string _inputText = "";
        /// <summary>노즐 지정 입력창 (예: "ADD(1~100); DEL(40~45)").</summary>
        public string InputText
        {
            get => _inputText;
            set
            {
                if (_inputText == value) return;
                _inputText = value;
                OnPropertyChanged();
                UpdatePreview();
            }
        }

        private string _statusText = "막대를 드래그하거나 명령을 입력하세요.";
        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        private string _hoverText = "";
        /// <summary>마우스가 가리키는 노즐 — 800개 막대에서 몇 번인지 알려면 필요하다.</summary>
        public string HoverText
        {
            get => _hoverText;
            private set { _hoverText = value; OnPropertyChanged(); }
        }

        public ICommand ApplyCommand      { get; }
        public ICommand SelectAllCommand  { get; }
        public ICommand SelectFirstHalfCommand  { get; }
        public ICommand SelectSecondHalfCommand { get; }
        public ICommand InvertCommand     { get; }
        public ICommand ClearCommand      { get; }

        // ── 앞·뒤 절반 ────────────────────────────────────────────────────────
        // 라벨에 번호를 그대로 적는다 — "앞 절반" 이라고만 하면 어느 절반인지 또 물어야 한다.

        private int HalfEnd => MinNozzle + TotalNozzles / 2 - 1;

        private IEnumerable<int> FirstHalf()  => AllNozzles().Where(n => n <= HalfEnd);
        private IEnumerable<int> SecondHalf() => AllNozzles().Where(n => n >  HalfEnd);

        public string FirstHalfLabel  => $"{MinNozzle}~{HalfEnd}";
        public string SecondHalfLabel => $"{HalfEnd + 1}~{MaxNozzle}";

        /// <summary>
        /// 절반 버튼이 무엇을 집는지. 열 단위가 아니라 헤드를 <b>가로로</b> 반 자르는 것이라,
        /// A열·B열이 절반씩 섞여 노즐 간격은 실효 간격(A열만 쓸 때의 절반) 그대로다.
        /// </summary>
        public string FirstHalfToolTip  => $"노즐 {FirstHalfLabel} — 헤드 앞 절반 (A·B 열이 섞인다)";
        public string SecondHalfToolTip => $"노즐 {SecondHalfLabel} — 헤드 뒤 절반 (A·B 열이 섞인다)";

        /// <summary>
        /// 막대 드래그 결과 반영. 번호 구간이 아니라 <b>칠해진 노즐 목록</b>을 받는다 —
        /// 줄이 홀·짝으로 갈린 헤드에서 "1~21" 로 받으면 화면에 칠해지지 않은 짝수까지 잡힌다.
        /// </summary>
        public void ToggleRange(IReadOnlyList<int> nozzles, bool add)
        {
            if (nozzles == null || nozzles.Count == 0) return;

            int hit = 0;
            foreach (int n in nozzles)
            {
                if (n < MinNozzle || n > MaxNozzle) continue;
                if (add) _selected.Add(n); else _selected.Remove(n);
                hit++;
            }
            if (hit == 0) return;

            string what = nozzles.Count == 1
                ? $"{nozzles[0]}번"
                : $"{nozzles[0]}~{nozzles[^1]} {hit}개";
            RefreshSelection($"{what} {(add ? "선택" : "해제")} — 사용 {_selected.Count}개");
        }

        public void SetHover(int? nozzle) => HoverText = nozzle == null ? "" : $"노즐 {nozzle}";

        private IEnumerable<int> AllNozzles() => Enumerable.Range(MinNozzle, TotalNozzles);

        private void Replace(IEnumerable<int> nozzles, string what)
        {
            var next = nozzles.ToList();       // _selected 를 읽는 중에 지우면 안 된다(반전)
            _selected.Clear();
            foreach (int n in next) _selected.Add(n);
            RefreshSelection($"{what} — 사용 {_selected.Count}개");
        }

        /// <summary>입력창 명령을 적용. 파싱 결과가 곧 새 선택이다(누적 아님).</summary>
        private void ApplyInput()
        {
            if (string.IsNullOrWhiteSpace(InputText))
            {
                StatusText = "입력이 비어 있습니다.";
                return;
            }

            var nozzles = NozzleParser.Parse(InputText, MinNozzle, MaxNozzle, out var invalid);
            _selected.Clear();
            foreach (int n in nozzles) _selected.Add(n);

            PreviewSelection = null;
            RefreshSelection(invalid.Count == 0
                ? $"적용 완료 — 사용 {_selected.Count}개 (범위 {MinNozzle}~{MaxNozzle})"
                : $"적용({_selected.Count}개). 무시된 토큰: {string.Join(", ", invalid)}");
        }

        /// <summary>타이핑 중 결과를 막대에 미리 칠한다 — [적용] 전에 틀린 걸 알 수 있게.</summary>
        private void UpdatePreview()
        {
            if (string.IsNullOrWhiteSpace(InputText)) { PreviewSelection = null; return; }
            try
            {
                var parsed = NozzleParser.Parse(InputText, MinNozzle, MaxNozzle, out _);
                PreviewSelection = parsed.Count > 0 ? parsed : null;
            }
            catch
            {
                // 치는 도중에는 문법이 깨져 있는 것이 정상이다 — 미리보기만 끄고 조용히 넘어간다.
                PreviewSelection = null;
            }
        }

        /// <summary>
        /// 선택이 바뀌었을 때 화면을 맞춘다.
        ///
        /// <para>
        /// <b>전역은 건드리지 않는다.</b> 예전에는 여기서 바로 전역에 썼는데, 그러면 창을 닫는
        /// 순간이 아니라 막대를 한 번 끄는 순간 이미 반영돼 되돌릴 방법이 없었다.
        /// 전역에 옮기는 것은 [확인]을 눌렀을 때뿐이다(<see cref="Commit"/>).
        /// </para>
        /// </summary>
        private void RefreshSelection(string? status)
        {
            Selected = _selected.ToList();

            OnPropertyChanged(nameof(UsingNozzleText));
            OnPropertyChanged(nameof(CountText));
            if (status != null) StatusText = status;
        }

        /// <summary>지금 선택을 전역에 반영한다 — [확인] 전용.</summary>
        public void Commit()
            => NozzleControlGlobal.Instance.UsingNozzle = new SelectedNozzleInfo(_selected, InputText);

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
