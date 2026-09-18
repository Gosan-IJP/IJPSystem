using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace IJPSystem.Platform.HMI.Nozzle
{
    /// <summary>
    /// 노즐을 막대로 그리고, 드래그로 선택/해제하는 요소.
    ///
    /// <para>
    /// <b>왜 필요한가</b>: 콤마 목록(<c>1,2,3,…,100</c>)만으로는 800개 중 무엇을 쓰는지 눈으로
    /// 읽을 수 없다. "437번이 막혀 빼야 한다" 같은 실제 작업도 번호를 타이핑해야만 된다.
    /// </para>
    /// <para>
    /// <b>여러 줄</b>: 헤드 열 수만큼 나눠 그린다. 800개를 한 줄에 넣으면 노즐 하나가 1픽셀도
    /// 안 돼 개별 조작이 불가능하다.
    /// </para>
    /// <para>
    /// <b>한 줄 = 헤드의 한 열</b>. 어느 번호가 어느 줄인지는 <see cref="RowNozzles"/> 로 받는다 —
    /// S800 은 열을 번갈아 세므로 위(A열)가 홀수, 아래(B열)가 짝수다. 막대가 번호를 스스로
    /// 잘라 그리면 화면은 1~400/401~800 인데 인쇄는 홀·짝으로 읽어 [A열] 을 골라도 헤드
    /// 왼쪽 절반만 찍힌다(2026-09-18). 주지 않으면 예전처럼 번호를 줄에 연속으로 채운다.
    /// </para>
    /// <para>
    /// 텍스트는 WPF FormattedText(DirectWrite) — 제어 PC 글꼴 문제와 무관하다.
    /// [[project-control-pc-skia-font]]
    /// </para>
    /// </summary>
    public sealed class NozzleStrip : FrameworkElement
    {
        private const double DefaultBarHeight = 40;
        private const double RulerHeight      = 15;
        private const double RowGap           = 8;
        private const double FontSize         = 10;
        private const double MinTickGap       = 58;

        /// <summary>
        /// 기본 막대 높이일 때 줄 하나가 차지하는 세로 크기(눈금 + 막대 + 아래 간격).
        /// 창이 열리기 전에 높이를 잡아야 하므로 public — 열 수가 늘면 창도 그만큼 커져야 한다.
        /// </summary>
        public const double RowPitchPx = RulerHeight + DefaultBarHeight + RowGap;

        private static readonly Brush Preview  = Frozen(0x38, 0xBD, 0xF8);   // 입력 중 미리보기
        private static readonly Brush RowLabel = Frozen(0x64, 0x74, 0x8B);   // 밝은 배경/어두운 배경 둘 다 읽힘

        private static Brush Frozen(byte r, byte g, byte b)
        { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

        private static Pen FrozenPen(byte r, byte g, byte b, double t)
        { var p = new Pen(Frozen(r, g, b), t); p.Freeze(); return p; }

        /// <param name="layout">
        /// 줄 나눔에 영향을 주는 값인가. 그렇다면 바뀔 때 펼친 번호 표를 버린다 —
        /// 안 버리면 헤드 설정을 고친 뒤에도 옛 줄 배치로 그린다.
        /// </param>
        private static DependencyProperty Reg<T>(string name, T def, bool layout = false) =>
            DependencyProperty.Register(name, typeof(T), typeof(NozzleStrip),
                new FrameworkPropertyMetadata(def,
                    FrameworkPropertyMetadataOptions.AffectsRender |
                    FrameworkPropertyMetadataOptions.AffectsMeasure,
                    layout ? (d, _) => ((NozzleStrip)d)._flat = null : null));

        public static readonly DependencyProperty FirstNozzleProperty = Reg(nameof(FirstNozzle), 1, layout: true);
        public static readonly DependencyProperty TotalNozzlesProperty = Reg(nameof(TotalNozzles), 800, layout: true);
        public static readonly DependencyProperty RowsProperty = Reg(nameof(Rows), 2, layout: true);
        public static readonly DependencyProperty RowNozzlesProperty =
            Reg<IReadOnlyList<IReadOnlyList<int>>?>(nameof(RowNozzles), null, layout: true);
        public static readonly DependencyProperty SelectedProperty = Reg<IReadOnlyCollection<int>?>(nameof(Selected), null);
        public static readonly DependencyProperty PreviewSelectionProperty = Reg<IReadOnlyCollection<int>?>(nameof(PreviewSelection), null);

        // 색은 창마다 다르다 — 노즐 선택 창은 어두운 바탕, DXF 변환 창은 흰 바탕이다.
        // 여기 색을 박아 두면 흰 배경에서 눈금 글씨가 안 보인다.
        public static readonly DependencyProperty OffBrushProperty     = Reg<Brush>(nameof(OffBrush),     Frozen(0x1E, 0x29, 0x3B));
        public static readonly DependencyProperty OnBrushProperty      = Reg<Brush>(nameof(OnBrush),      Frozen(0x22, 0xC5, 0x5E));
        public static readonly DependencyProperty TextBrushProperty    = Reg<Brush>(nameof(TextBrush),    Frozen(0x94, 0xA3, 0xB8));
        public static readonly DependencyProperty OutlineBrushProperty = Reg<Brush>(nameof(OutlineBrush), Frozen(0x47, 0x55, 0x69));
        public static readonly DependencyProperty BarHeightProperty    = Reg(nameof(BarHeight), DefaultBarHeight);
        public static readonly DependencyProperty IsReadOnlyProperty =
            DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(NozzleStrip),
                new PropertyMetadata(false, (d, e) =>
                    ((NozzleStrip)d).Cursor = (bool)e.NewValue ? Cursors.Arrow : Cursors.Hand));

        /// <summary>안 쓰는 노즐 바탕색.</summary>
        public Brush OffBrush     { get => (Brush)GetValue(OffBrushProperty);     set => SetValue(OffBrushProperty, value); }
        /// <summary>쓰는 노즐 색.</summary>
        public Brush OnBrush      { get => (Brush)GetValue(OnBrushProperty);      set => SetValue(OnBrushProperty, value); }
        /// <summary>눈금 숫자 색.</summary>
        public Brush TextBrush    { get => (Brush)GetValue(TextBrushProperty);    set => SetValue(TextBrushProperty, value); }
        /// <summary>막대 테두리·눈금선 색.</summary>
        public Brush OutlineBrush { get => (Brush)GetValue(OutlineBrushProperty); set => SetValue(OutlineBrushProperty, value); }

        /// <summary>막대 하나의 높이. 자리가 좁은 화면(DXF 변환)에서는 줄여 쓴다.</summary>
        public double BarHeight { get => (double)GetValue(BarHeightProperty); set => SetValue(BarHeightProperty, value); }

        /// <summary>표시 전용 — 드래그로 선택을 바꾸지 못하게 한다.</summary>
        public bool IsReadOnly
        {
            get => (bool)GetValue(IsReadOnlyProperty);
            set => SetValue(IsReadOnlyProperty, value);
        }

        public int FirstNozzle
        {
            get => (int)GetValue(FirstNozzleProperty);
            set => SetValue(FirstNozzleProperty, value);
        }

        public int TotalNozzles
        {
            get => (int)GetValue(TotalNozzlesProperty);
            set => SetValue(TotalNozzlesProperty, value);
        }

        /// <summary>
        /// 몇 줄로 나눠 그릴지. <see cref="RowNozzles"/> 를 주면 그 줄 수가 이긴다.
        /// </summary>
        public int Rows
        {
            get => (int)GetValue(RowsProperty);
            set => SetValue(RowsProperty, value);
        }

        /// <summary>
        /// 줄마다 어느 노즐이 어느 순서로 놓이는가 — 헤드의 실제 배치. 줄 안은 X 순이다.
        /// null 이면 번호를 줄에 연속으로 채운다(2열이면 위 1~400, 아래 401~800).
        /// </summary>
        public IReadOnlyList<IReadOnlyList<int>>? RowNozzles
        {
            get => (IReadOnlyList<IReadOnlyList<int>>?)GetValue(RowNozzlesProperty);
            set => SetValue(RowNozzlesProperty, value);
        }

        /// <summary>현재 사용 노즐.</summary>
        public IReadOnlyCollection<int>? Selected
        {
            get => (IReadOnlyCollection<int>?)GetValue(SelectedProperty);
            set => SetValue(SelectedProperty, value);
        }

        /// <summary>입력창에 치는 중인 명령의 결과. 적용 전에 어디가 바뀔지 보여 준다.</summary>
        public IReadOnlyCollection<int>? PreviewSelection
        {
            get => (IReadOnlyCollection<int>?)GetValue(PreviewSelectionProperty);
            set => SetValue(PreviewSelectionProperty, value);
        }

        /// <summary>
        /// 드래그로 구간을 칠했을 때. <c>Add</c> 가 false 면 해제다.
        ///
        /// <para>번호 구간이 아니라 <b>칠해진 노즐 목록</b>을 넘긴다 — 줄이 홀·짝으로 갈린 헤드에서는
        /// "1번부터 21번까지" 와 화면에서 끌어 칠한 자리가 다른 것을 가리킨다.</para>
        /// </summary>
        public event EventHandler<(IReadOnlyList<int> Nozzles, bool Add)>? RangeToggled;

        /// <summary>마우스가 가리키는 노즐 번호(없으면 null).</summary>
        public event EventHandler<int?>? Hovered;

        public NozzleStrip() => Cursor = Cursors.Hand;

        // 드래그 상태 — 시작 시점에 "칠할지 지울지"를 정하고 끝까지 유지한다.
        // 매 셀마다 토글하면 드래그가 지나간 자리가 깜빡이며 뒤집힌다.
        // ★번호가 아니라 <b>그리는 순서</b>로 들고 있다. 줄이 홀·짝이면 번호 순과 다르다.
        private int _dragFrom = -1, _dragTo = -1;
        private bool _dragAdd;

        // ── 펼친 번호 표 ──────────────────────────────────────────────────────
        // 그리기·적중 판정·눈금이 모두 "몇 번째 칸에 몇 번 노즐" 하나만 보게 한다.
        private int[]? _flat;        // 그리는 순서 → 노즐 번호
        private int[]? _rowStart;    // 줄 → _flat 안 시작 위치 (끝에 전체 길이 하나 더)

        private void EnsureFlat()
        {
            if (_flat != null) return;

            var map = RowNozzles;
            if (map is { Count: > 0 })
            {
                var starts = new int[map.Count + 1];
                for (int r = 0; r < map.Count; r++) starts[r + 1] = starts[r] + (map[r]?.Count ?? 0);

                var flat = new int[starts[^1]];
                for (int r = 0; r < map.Count; r++)
                {
                    var line = map[r];
                    for (int k = 0; k < (line?.Count ?? 0); k++) flat[starts[r] + k] = line![k];
                }
                _rowStart = starts;
                _flat = flat;
                return;
            }

            // 배치를 안 주면 예전처럼 번호를 줄에 연속으로 채운다.
            int rows  = Math.Max(1, Rows);
            int total = Math.Max(0, TotalNozzles);
            int per   = (int)Math.Ceiling(Math.Max(1, total) / (double)rows);

            var s = new int[rows + 1];
            for (int r = 0; r < rows; r++) s[r + 1] = Math.Min(total, s[r] + per);

            var f = new int[total];
            for (int i = 0; i < total; i++) f[i] = FirstNozzle + i;
            _rowStart = s;
            _flat = f;
        }

        private int RowCount { get { EnsureFlat(); return Math.Max(1, _rowStart!.Length - 1); } }

        /// <summary>가장 긴 줄의 칸 수 — 모든 줄이 같은 칸 너비를 쓰게 한다(열끼리 자리가 맞아야 한다).</summary>
        private int PerRow
        {
            get
            {
                EnsureFlat();
                int max = 1;
                for (int r = 0; r + 1 < _rowStart!.Length; r++)
                    max = Math.Max(max, _rowStart[r + 1] - _rowStart[r]);
                return max;
            }
        }

        private int RowLen(int r) { EnsureFlat(); return Math.Max(0, _rowStart![r + 1] - _rowStart[r]); }

        /// <summary>그리는 순서 <paramref name="index"/> 의 노즐 번호.</summary>
        private int NozzleOf(int index) { EnsureFlat(); return _flat![index]; }

        private double RowPitch => RulerHeight + BarHeight + RowGap;

        /// <summary>r번째 줄의 막대 사각형.</summary>
        private Rect BarRect(int r) =>
            new(0, r * RowPitch + RulerHeight, Math.Max(1, ActualWidth), BarHeight);

        /// <summary>화면 좌표 → 그리는 순서 위치. 막대 밖이면 null.</summary>
        private int? IndexAt(Point p)
        {
            EnsureFlat();
            if (_flat!.Length == 0 || ActualWidth <= 0) return null;

            // 줄 사이 여백을 눌러도 가까운 줄로 붙인다 — 800개 막대에서 8px 틈을 정확히
            // 피해 누르라고 요구할 수 없다.
            int r = (int)Math.Floor(p.Y / RowPitch);
            r = Math.Clamp(r, 0, RowCount - 1);

            var bar = BarRect(r);
            if (p.X < bar.Left || p.X > bar.Right) return null;

            int len = RowLen(r);
            if (len <= 0) return null;

            int k = (int)((p.X - bar.Left) / bar.Width * PerRow);
            if (k >= len) return null;                  // 그 줄이 덜 찼을 때 오른쪽 빈자리
            k = Math.Clamp(k, 0, len - 1);

            return _rowStart![r] + k;
        }

        protected override void OnRender(DrawingContext dc)
        {
            EnsureFlat();
            if (ActualWidth <= 0 || _flat!.Length == 0) return;

            var sel = AsSet(Selected);
            var pre = AsSet(PreviewSelection);
            int perRow = PerRow;
            var outline = OutlinePen();

            for (int r = 0; r < RowCount; r++)
            {
                int rowFirst = _rowStart![r];
                int rowCount = RowLen(r);
                if (rowCount <= 0) continue;

                var bar = BarRect(r);
                dc.DrawRectangle(OffBrush, null, bar);

                // 셀 하나가 1px 미만이면 칸마다 그리는 것이 무의미하다 → 인접한 같은 상태를 묶어
                // 한 번에 그린다. 400개를 400번 DrawRectangle 하지 않기 위함이기도 하다.
                double per = bar.Width / perRow;
                int i = 0;
                while (i < rowCount)
                {
                    var brush = BrushFor(rowFirst + i, sel, pre);
                    int j = i + 1;
                    while (j < rowCount && ReferenceEquals(BrushFor(rowFirst + j, sel, pre), brush))
                        j++;

                    if (brush != null)
                    {
                        double x0 = bar.Left + i * per;
                        double x1 = bar.Left + j * per;
                        dc.DrawRectangle(brush, null, new Rect(x0, bar.Top, Math.Max(1, x1 - x0), bar.Height));
                    }
                    i = j;
                }

                dc.DrawRectangle(null, outline, bar);
                DrawRuler(dc, bar, rowFirst, rowCount, perRow, outline);
            }
        }

        // 테두리·눈금선 펜은 브러시가 바뀔 때만 새로 만든다 — OnRender 는 드래그 중 매 프레임 돈다.
        private Brush? _penBrush;
        private Pen? _pen;
        private Pen OutlinePen()
        {
            var b = OutlineBrush;
            if (!ReferenceEquals(b, _penBrush) || _pen == null)
            {
                _penBrush = b;
                _pen = new Pen(b, 1.0);
                _pen.Freeze();
            }
            return _pen;
        }

        private static ISet<int>? AsSet(IReadOnlyCollection<int>? c) =>
            c == null ? null : c as ISet<int> ?? new HashSet<int>(c);

        /// <summary>그 칸을 어떤 색으로 칠할지. null 이면 안 칠함(꺼짐 배경 그대로).</summary>
        private Brush? BrushFor(int index, ISet<int>? sel, ISet<int>? pre)
        {
            // 드래그 중에는 결과를 미리 보여 준다. 판정은 <b>칠한 자리</b>(그리는 순서)로 —
            // 번호로 재면 홀·짝으로 갈린 줄에서 끌지 않은 옆 줄까지 칠해진다.
            if (_dragFrom >= 0 &&
                index >= Math.Min(_dragFrom, _dragTo) && index <= Math.Max(_dragFrom, _dragTo))
                return _dragAdd ? OnBrush : null;

            int nozzle = NozzleOf(index);
            if (pre != null) return pre.Contains(nozzle) ? Preview : null;
            return sel != null && sel.Contains(nozzle) ? OnBrush : null;
        }

        private void DrawRuler(DrawingContext dc, Rect bar, int rowFirst, int rowCount, int perRow, Pen tick)
        {
            int divisions = Math.Max(1, (int)(bar.Width / MinTickGap));
            int step = NiceStep(Math.Max(1, perRow / divisions));
            double y = bar.Top - RulerHeight;

            // 줄의 마지막 번호를 오른쪽 끝에 — 이 줄이 어디까지인지 한눈에 보이게.
            // 먼저 그려 자리를 확보한다: 눈금 숫자가 여기까지 밀려오면 "391400" 처럼 붙어 버린다.
            var last = Text(NozzleOf(rowFirst + rowCount - 1).ToString(CultureInfo.InvariantCulture), RowLabel);
            dc.DrawText(last, new Point(Math.Max(0, bar.Right - last.Width), y));
            double tickLimit = bar.Right - last.Width - 6;

            // 줄의 첫 번호는 눈금이 어디서 시작하는지 알려 주므로 항상 적는다.
            for (int k = 0; k < rowCount; k += step)
            {
                int v = NozzleOf(rowFirst + k);
                double x = bar.Left + k / (double)perRow * bar.Width;
                dc.DrawLine(tick, new Point(x, bar.Top - 3), new Point(x, bar.Top));

                var ft = Text(v.ToString(CultureInfo.InvariantCulture), TextBrush);
                if (k > 0 && x + ft.Width > tickLimit) continue;
                dc.DrawText(ft, new Point(Math.Max(0, x), y));
            }
        }

        private FormattedText Text(string s, Brush brush) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Consolas"), FontSize, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        /// <summary>눈금 간격을 1·2·5×10ⁿ 으로 — 137 같은 값이 눈금에 서면 읽히지 않는다.</summary>
        private static int NiceStep(int raw)
        {
            int mag = 1;
            while (mag * 10 <= raw) mag *= 10;
            int norm = raw / mag;
            return (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10) * mag;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (IsReadOnly) return;

            var at = IndexAt(e.GetPosition(this));
            if (at == null) return;

            // 시작점이 이미 선택돼 있으면 이 드래그는 "해제" — 같은 곳을 다시 긁으면 지워지는
            // 것이 손에 맞는다(별도 모드 전환 없이).
            var sel = Selected;
            _dragAdd  = !(sel != null && sel.Contains(NozzleOf(at.Value)));
            _dragFrom = _dragTo = at.Value;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var at = IndexAt(e.GetPosition(this));
            Hovered?.Invoke(this, at == null ? null : NozzleOf(at.Value));

            if (_dragFrom < 0 || at == null || at.Value == _dragTo) return;
            _dragTo = at.Value;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_dragFrom < 0) return;

            int from = Math.Min(_dragFrom, _dragTo), to = Math.Max(_dragFrom, _dragTo);
            bool add = _dragAdd;
            _dragFrom = _dragTo = -1;
            if (IsMouseCaptured) ReleaseMouseCapture();

            // 칠한 칸을 그대로 번호로 옮긴다 — 화면에 초록으로 보인 것과 선택된 것이 같아야 한다.
            var picked = new int[to - from + 1];
            for (int i = 0; i < picked.Length; i++) picked[i] = NozzleOf(from + i);

            RangeToggled?.Invoke(this, (picked, add));
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            Hovered?.Invoke(this, null);
        }

        protected override Size MeasureOverride(Size availableSize)
            => new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width,
                   RowCount * RowPitch - RowGap);
    }
}
