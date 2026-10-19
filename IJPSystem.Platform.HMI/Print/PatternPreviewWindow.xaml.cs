using IJPSystem.Platform.Infrastructure.Print;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IJPSystem.Platform.HMI.Print
{
    /// <summary>
    /// 이미지 → RIP → 발사 지도를 <b>찍기 전에</b> 눈으로 확인하는 창.
    ///
    /// <para>
    /// 노즐 배열 값(열 수·간격·번호 규약)을 화면에서 바꿀 수 있게 둔 이유: 이 값들이 아직
    /// 실물로 확인되지 않았다. 스핏 한 줄을 쏴 보고 여기서 같은 값을 넣어 그림이 맞는지
    /// 대조하면 규약이 확정된다. 확정되면 장비 설정(MachineData.db)으로 옮기고 이 칸은 지운다.
    /// </para>
    /// </summary>
    public partial class PatternPreviewWindow : Window
    {
        private readonly IReadOnlyList<int> _usedNozzles;
        private string? _imagePath;
        private byte[,]? _gray;

        /// <param name="imagePath">미리 불러올 이미지(없으면 창에서 고른다).</param>
        /// <param name="usedNozzles">사용 노즐 번호. 비어 있으면 배열 전체를 쓴다.</param>
        public PatternPreviewWindow(string? imagePath, IReadOnlyList<int>? usedNozzles)
        {
            InitializeComponent();
            _usedNozzles = usedNozzles ?? Array.Empty<int>();

            if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath)) LoadImage(imagePath!);
        }

        /// <summary>
        /// 이미 변환된 패턴을 바로 보여 준다.
        ///
        /// <para>여기가 중요하다 — 창을 열어 놓고 [패턴 만들기]를 누르면 이 화면의 입력값으로
        /// <b>다시</b> RIP 을 한다. 그 값이 변환 때와 다르면, 저장한 것과 다른 그림을 보면서
        /// 맞다고 판단하게 된다. 변환 결과를 그대로 받아 띄우면 그럴 일이 없다.</para>
        /// </summary>
        public PatternPreviewWindow(PrintPattern pattern, INozzleLayout? layout,
                                    IReadOnlyList<int>? ignored, string sourceLabel)
            : this(new[] { pattern }, 1, layout, ignored, sourceLabel) { }

        /// <summary>
        /// 변환 결과를 <b>폭·패스 전부</b> 받아 넘겨 볼 수 있게 띄운다.
        ///
        /// <para>도면이 헤드보다 넓으면 그림이 여러 장이다. 한 장만 띄우면 절반짜리를 보며
        /// "덜 만들어졌다" 고 읽게 된다 — 실제로는 인쇄가 전부 나가는데도 그렇다.</para>
        /// </summary>
        /// <param name="images">스와스 우선 순서 — [s0p0, s0p1, s1p0, …]. 생성 때와 같은 순서여야 한다.</param>
        /// <param name="swathCount">폭 수. 패스 수는 <c>images.Count / swathCount</c> 로 나온다.</param>
        public PatternPreviewWindow(IReadOnlyList<PrintPattern> images, int swathCount,
                                    INozzleLayout? layout, IReadOnlyList<int>? ignored,
                                    string sourceLabel)
        {
            InitializeComponent();
            _usedNozzles = Array.Empty<int>();

            if (images == null || images.Count == 0)
                throw new ArgumentException("보여 줄 패턴이 없습니다.", nameof(images));

            _images  = images;
            _layout  = layout;
            _ignored = ignored ?? Array.Empty<int>();
            _swaths  = Math.Max(1, swathCount);
            // 장 수가 폭으로 나누어떨어지지 않으면 어느 장이 어느 폭인지 알 수 없다 —
            // 그때는 폭을 주장하지 않고 "N 장 중 i 번째" 로만 말한다.
            _passes  = _images.Count % _swaths == 0 ? _images.Count / _swaths : 0;

            var pattern = images[0];

            // 입력칸을 실제로 쓰인 값으로 맞춰 둔다 — 여기서 다시 만들어도 같은 결과가 나오도록.
            //
            // ★칩 헤드(S3200)는 이 칸들로 표현되지 않는다 — 여기 "열/한 열 노즐 수" 는 헤드 전체를
            //   두 열로 보는 S800 모델이고, 칩 헤드는 칩마다 열이 따로다. 억지로 채우면 [패턴 만들기]
            //   가 <b>칩 없는 헤드로</b> 다시 만들어, 변환 결과와 다른 그림을 보며 맞다고 판단하게 된다.
            //   그래서 칩 헤드에서는 칸을 건드리지 않고 아래 요약으로만 보여 준다.
            if (layout is NozzleLayout plain)
            {
                RowsBox.Text       = plain.Rows.ToString(CultureInfo.InvariantCulture);
                PerRowBox.Text     = plain.NozzlesPerRow.ToString(CultureInfo.InvariantCulture);
                InRowPitchBox.Text = plain.InRowPitchUm.ToString("0.###", CultureInfo.InvariantCulture);
                RowOffsetBox.Text  = plain.RowOffsetUm.ToString("0.###", CultureInfo.InvariantCulture);
                OrderBox.SelectedIndex = plain.Order == NozzleLayout.NozzleOrder.RowByRow ? 1 : 0;
                UmPerPxBox.Text    = plain.EffectivePitchUm.ToString("0.###", CultureInfo.InvariantCulture);
            }
            else if (layout != null)
            {
                UmPerPxBox.Text = layout.EffectivePitchUm.ToString("0.###", CultureInfo.InvariantCulture);
            }
            ScanStepBox.Text = pattern.ScanStepUm.ToString("0.###", CultureInfo.InvariantCulture);

            SourceText.Text = sourceLabel;
            ShowImage(0);
        }

        // ── 스와스 넘기기 ────────────────────────────────────────────────
        private readonly IReadOnlyList<PrintPattern> _images = Array.Empty<PrintPattern>();
        private readonly INozzleLayout? _layout;
        private readonly IReadOnlyList<int> _ignored = Array.Empty<int>();
        private int _swaths = 1;
        private int _passes = 1;
        private int _imageIndex;

        private void ShowImage(int index)
        {
            if (_images.Count == 0) return;
            _imageIndex = Math.Clamp(index, 0, _images.Count - 1);

            ShowPattern(_images[_imageIndex], _layout, _ignored);

            // 한 장뿐이면 넘길 것이 없다 — 카드를 아예 띄우지 않는다.
            SwathCard.Visibility = _images.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (_images.Count <= 1) return;

            SwathText.Text = _passes > 0
                ? (_passes == 1
                    ? $"{_imageIndex / _passes + 1} / {_swaths} 폭"
                    : $"{_imageIndex / _passes + 1} / {_swaths} 폭  ·  " +
                      $"{_imageIndex % _passes + 1} / {_passes} 패스")
                : $"{_imageIndex + 1} / {_images.Count} 장";

            SwathHint.Text = _passes > 1
                ? "도면이 헤드보다 넓어 여러 폭으로 나눠 찍고, 폭 안에서 다시 인터레이스 패스를 돕니다."
                : "도면이 헤드보다 넓어 여러 폭으로 나눠 찍습니다. 폭마다 그림이 따로입니다.";

            PrevSwathBtn.IsEnabled = _imageIndex > 0;
            NextSwathBtn.IsEnabled = _imageIndex < _images.Count - 1;
        }

        private void PrevSwath_Click(object sender, RoutedEventArgs e) => ShowImage(_imageIndex - 1);
        private void NextSwath_Click(object sender, RoutedEventArgs e) => ShowImage(_imageIndex + 1);

        /// <summary>
        /// 직전에 이미지를 꺼낸 폴더. 창을 닫아도 남게 <b>static</b> 이다.
        ///
        /// <para>창마다 들고 있으면 미리보기를 닫는 순간 잊어버려, 같은 하위 폴더를 다시 열 때
        /// 매번 들어가야 한다. 앱을 다시 띄우면 비므로 그때는 IMG_TEMP 로 돌아온다.</para>
        /// </summary>
        private static string? _lastImageDir;

        /// <summary>
        /// 대화상자를 어디서 열 것인가.
        ///
        /// <para><b>처음에는 IMG_TEMP 를 연다.</b> 안 정해 두면 윈도우가 자기 기억대로
        /// 마지막에 쓴 하위 폴더(261019_111107 같은 것)를 여는데, 거기에는 그 한 판의 파일만
        /// 있어서 <b>다른 판을 고르려면 매번 한 단계 올라와야</b> 했다. 목록을 보려면 뿌리에서
        /// 시작하는 것이 맞다.</para>
        ///
        /// <para>다만 하위 폴더에서 한 번 꺼냈으면 그다음부터는 거기서 연다 — 같은 판의 이미지를
        /// 연달아 보는 일이 흔하다. 폴더가 지워졌으면 뿌리로 돌아온다.</para>
        /// </summary>
        private static string ImageDialogStartDir()
        {
            if (_lastImageDir is { Length: > 0 } last && Directory.Exists(last)) return last;

            string root = DxfRasterizer.PatternRoot;
            return Directory.Exists(root) ? root : "";
        }

        private void OpenImage_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title            = "인쇄 이미지 선택",
                Filter           = "이미지 파일|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff|모든 파일|*.*",
                InitialDirectory = ImageDialogStartDir(),
            };
            if (dlg.ShowDialog() != true) return;

            _lastImageDir = Path.GetDirectoryName(dlg.FileName);
            LoadImage(dlg.FileName);
        }

        /// <summary>
        /// 이미지를 8비트 회색 배열로. RIP 이 받는 배열은 <b>값이 클수록 잉크가 많은</b> 자리이므로,
        /// 읽으면서 밝기를 뒤집는다 — 도면·패턴 BMP 는 <b>흰 바탕에 검은 잉크</b>다.
        ///
        /// <para>뒤집지 않던 동안에는 바탕이 잉크로, 그림이 빈 곳으로 들어와 <b>흑백이 반대인 지도</b>가
        /// 나왔다(2026-09-12). 인쇄 경로(<c>PrintDataSet.ReadPatternBmp</c>)와 DXF 변환
        /// (<c>DxfRasterizer.LoadGray</c>)은 처음부터 검정을 잉크로 읽고 있었다 — 이 창만 반대였다.</para>
        ///
        /// <para>※ 변환 결과를 그대로 받아 여는 생성자는 이 길을 타지 않는다. 그쪽은 이미 만들어진
        /// 패턴이라 손댈 것이 없다.</para>
        /// </summary>
        private void LoadImage(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption   = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource     = new Uri(path);
                bmp.EndInit();

                var g8 = new FormatConvertedBitmap(bmp, PixelFormats.Gray8, null, 0);
                int w = g8.PixelWidth, h = g8.PixelHeight;
                var px = new byte[w * h];
                g8.CopyPixels(px, w, 0);

                var gray = new byte[h, w];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        gray[y, x] = (byte)(255 - px[y * w + x]);   // 검정 = 잉크

                _gray = gray;
                _imagePath = path;
                SourceText.Text = $"{Path.GetFileName(path)}  ({w}×{h})";
                SummaryText.Text = "이미지를 불러왔습니다. [패턴 만들기]를 누르세요.";
            }
            catch (Exception ex)
            {
                _gray = null;
                SourceText.Text = "(불러오기 실패)";
                SummaryText.Text = $"이미지를 읽지 못했습니다 — {ex.Message}";
            }
        }

        private void Build_Click(object sender, RoutedEventArgs e)
        {
            if (_gray == null)
            {
                SummaryText.Text = "먼저 이미지를 불러오세요.";
                return;
            }

            try
            {
                var layout = new NozzleLayout(
                    rows:          Int(RowsBox.Text, 1),
                    nozzlesPerRow: Int(PerRowBox.Text, 1),
                    inRowPitchUm:  Num(InRowPitchBox.Text, 0.001),
                    rowOffsetUm:   Num(RowOffsetBox.Text, 0),
                    order: OrderBox.SelectedIndex == 1
                        ? NozzleLayout.NozzleOrder.RowByRow
                        : NozzleLayout.NozzleOrder.Interleaved);

                // 사용 노즐을 못 받았으면 전체를 쓴다 — 배열 자체를 확인하려는 목적이므로
                // "선택이 없어서 아무것도 안 나온다"가 되면 창을 연 의미가 없다.
                var used = _usedNozzles.Count > 0
                    ? _usedNozzles
                    : Enumerable.Range(1, layout.TotalNozzles).ToList();

                double umPerPx = Num(UmPerPxBox.Text, 0.001);
                var settings = new RipSettings
                {
                    DropLevels     = Math.Max(2, Int(LevelsBox.Text, 2)),
                    ScanStepUm     = Math.Max(0, Num(ScanStepBox.Text, 0)),
                    BlendHeadSeams = BlendBox.IsChecked == true,
                };

                var pattern = PrintPatternBuilder.Build(_gray, umPerPx, umPerPx, layout, used,
                                                        settings, out var ignored);
                ShowPattern(pattern, layout, ignored);
            }
            catch (Exception ex)
            {
                Preview.Pattern = null;
                SummaryText.Text = $"패턴을 만들지 못했습니다 — {ex.Message}";
            }
        }

        /// <summary>패턴을 그리고 요약을 쓴다. 새로 만든 것이든 변환에서 받아온 것이든 같은 자리다.</summary>
        private void ShowPattern(PrintPattern pattern, INozzleLayout? layout, IReadOnlyList<int> ignored)
        {
            Preview.Pattern = pattern;

            long drops = 0;
            for (int s = 0; s < pattern.Steps; s++)
                for (int c = 0; c < pattern.Nozzles; c++)
                    if (pattern.Levels[s, c] > 0) drops++;

            double widthMm = pattern.Nozzles > 1
                ? (pattern.Columns[^1].XUm - pattern.Columns[0].XUm) / 1000.0 : 0;

            string layoutPart = layout == null ? "" :
                $"노즐 {pattern.Nozzles}개 / 전체 {layout.TotalNozzles}   ·   ";
            string pitchPart = layout == null ? "" :
                $"실효 간격 {layout.EffectivePitchUm:F2}µm ({layout.EffectiveDpi:F0} dpi)   ·   ";

            SummaryText.Text =
                layoutPart +
                $"스텝 {pattern.Steps} × {pattern.ScanStepUm:F1}µm = {pattern.Steps * pattern.ScanStepUm / 1000.0:F1}mm   ·   " +
                $"인쇄 폭 {widthMm:F1}mm   ·   " +
                pitchPart +
                $"방울 {drops:N0}개" +
                (ignored.Count > 0 ? $"   ·   ⚠ 범위 밖 노즐 {ignored.Count}개 무시" : "") +
                (pattern.SeamDroppedNozzles.Count > 0
                    ? $"   ·   칩 겹침 {pattern.SeamDroppedNozzles.Count}개 제외" : "") +
                (pattern.LeadSteps > 0 ? $"   ·   선행 {pattern.LeadSteps}스텝" : "");
        }

        // 입력이 비었거나 이상하면 최소값으로 — 창이 예외로 닫히지 않게 한다.
        private static int Int(string s, int min) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
                ? Math.Max(min, v) : min;

        private static double Num(string s, double min) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? Math.Max(min, v) : min;
    }
}
