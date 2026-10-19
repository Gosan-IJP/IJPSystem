using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using IJPSystem.Platform.Application.Printing;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Print;

namespace IJPSystem.Platform.HMI.Print
{
    /// <summary>
    /// 실제 DXF 래스터라이저 — <see cref="DxfRasterizerStub"/> 를 대체한다.
    /// DXF 벡터를 인쇄 DPI 로 래스터화(닫힌 도형 채움)해 BMP/PNG 를 만들고 미리보기를 제공한다.
    /// 변환 코어는 HW 무관한 <see cref="DxfToBitmap"/>(Platform.Application) 이고,
    /// 여기서는 WPF 미리보기(BitmapSource) 생성과 파일 배치만 담당한다.
    ///
    /// 변환은 두 단계다:
    ///   ① DXF → 채움 비트맵 (무엇을 찍을 것인가)
    ///   ② 비트맵 → 노즐 격자 → 하프톤 → 토출 패턴 (어느 노즐이 언제 무엇을 쏘는가)
    /// ②는 <see cref="PrintPatternBuilder"/> 가 하고 결과는 <see cref="PrintPatternFile"/> 로 남긴다.
    ///
    /// ※ 패턴을 PCC 로 보내는 단계는 아직 없다 — 헤드 연결이 필요하다. 지금은 파일까지다.
    /// </summary>
    public sealed class DxfRasterizer : IDxfRasterizer
    {
        private string? _dxfPath;

        /// <summary>
        /// 인쇄 산출물이 쌓이는 자리. 변환은 <c>AW_IMG_Data</c>(그림)와
        /// <c>IMG_TEMP\&lt;시각&gt;</c>(패턴·인쇄 데이터)에 남긴다.
        ///
        /// <para>인쇄 화면이 "가장 최근 저장물"을 찾을 때도 같은 자리를 본다 — 두 화면이
        /// 서로 다른 폴더를 보면 방금 저장한 것이 안 보인다.</para>
        /// </summary>
        public static string DefaultOutputRoot { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                         "GS_Inkjet");

        /// <summary>인쇄 데이터(패턴 폴더)가 쌓이는 자리.</summary>
        public static string PatternRoot => Path.Combine(DefaultOutputRoot, "IMG_TEMP");

        public string OutputRoot { get; set; } = DefaultOutputRoot;

        /// <summary>닫힌 도형 내부를 채울지. (사용자 선택: 채움)</summary>
        public bool Fill { get; set; } = true;

        /// <summary>DXF 도면 단위 → mm. 도면이 mm 면 1.0.</summary>
        public double UnitToMm { get; set; } = 1.0;

        public IReadOnlyList<string> LoadDxf(string dxfPath)
        {
            if (!File.Exists(dxfPath))
                throw new FileNotFoundException("DXF 파일이 없습니다.", dxfPath);

            // ★열리는지 먼저 본다. 예전에는 못 읽어도 기본 레이어("0")를 채워 넣어 로드가 성공한 것처럼
            //   보였고, 변환을 눌러야 그때서야 실패했다(2026-09-18 circle.dxf).
            if (DxfToBitmap.CheckReadable(dxfPath) is string why)
                throw new InvalidOperationException(why);

            _dxfPath = dxfPath;

            var layers = DxfToBitmap.GetLayers(dxfPath);
            // 파일은 열렸는데 레이어 이름이 없는 경우(모두 기본 레이어)만 기본 레이어명을 넣는다.
            return layers.Count > 0 ? layers : new[] { "0" };
        }

        public RasterizeResult Convert(IReadOnlyList<string> selectedLayers,
            ConvertParameters param, IProgress<double>? progress = null)
        {
            if (_dxfPath == null) throw new InvalidOperationException("DXF 를 먼저 Load 하세요.");
            progress?.Report(0.1);

            string bmpDir = Path.Combine(OutputRoot, "AW_IMG_Data");
            string stamp  = DateTime.Now.ToString("yyMMdd_HHmmss");
            string outPng = Path.Combine(bmpDir, $"BMP_{stamp}.png");

            var opt = new DxfRasterOptions
            {
                Dpi         = Math.Max(1, (int)Math.Round(param.DropPerInchX)),
                DpiY        = Math.Max(1, (int)Math.Round(param.DropPerInchY)),
                UnitToMm    = UnitToMm,
                Fill        = Fill,
                LayerFilter = selectedLayers is { Count: > 0 }
                    ? new HashSet<string>(selectedLayers, StringComparer.OrdinalIgnoreCase)
                    : null,
            };

            progress?.Report(0.4);
            var r = DxfToBitmap.Convert(_dxfPath, outPng, opt);
            progress?.Report(0.7);

            if (!r.Success)
                throw new InvalidOperationException($"DXF 변환 실패: {r.Message}");

            // 채움 비트맵은 "무엇을 찍을 것인가" 일 뿐이다. 실제로 인쇄하려면 그것을 노즐 격자로
            // 옮기고(어느 노즐이 어느 X 를 맡는가) 헤드가 낼 수 있는 방울 단계로 낮춰야 한다.
            var pattern = BuildPattern(r.OutputPath!, param, stamp, out string? patternPath, out int steps);
            progress?.Report(0.95);

            var result = new RasterizeResult
            {
                // 인쇄 라인 수 = 패턴 스텝 수(엔코더 한 칸에 한 줄). 패턴을 못 만들었으면
                // 세로 픽셀 수로 대신한다 — 0 을 내보내면 "변환됐는데 0줄"로 보인다.
                LineCount     = steps > 0 ? steps : r.HeightPx,
                RealXLengthMm = r.WidthMm,
                RealYLengthMm = r.HeightMm,
                BmpPath       = r.OutputPath,
                PatternPath   = patternPath,
                PreviewImage  = LoadPreview(r.OutputPath),
            };
            progress?.Report(1.0);
            _lastPattern = pattern;
            return result;
        }

        /// <summary>
        /// 이미 이미지가 있을 때의 변환 — DXF 단계를 건너뛰고 토출 패턴만 만든다.
        ///
        /// <para>
        /// DXF 는 "무엇을 찍을 것인가"를 그림으로 만드는 ①단계에만 쓰인다. BMP 를 열었거나
        /// Edit Panel 로 직접 그렸다면 ①은 이미 끝나 있으므로 ②(노즐 격자 → 하프톤)부터 하면 된다.
        /// 원본에서도 빈 레이어에 그려 저장하는 것이 정상 흐름이었다(기본 파일명 "Empty BMP_…").
        /// </para>
        /// </summary>
        public RasterizeResult ConvertImage(string imagePath, ConvertParameters param,
                                            IProgress<double>? progress = null)
        {
            if (!File.Exists(imagePath))
                throw new FileNotFoundException("이미지 파일이 없습니다.", imagePath);

            progress?.Report(0.2);
            var src = LoadPreview(imagePath)
                ?? throw new InvalidOperationException("이미지를 읽지 못했습니다: " + Path.GetFileName(imagePath));

            int wpx = src.PixelWidth, hpx = src.PixelHeight;
            string stamp = DateTime.Now.ToString("yyMMdd_HHmmss");

            progress?.Report(0.4);
            var pattern = BuildPattern(imagePath, param, stamp, out string? patternPath, out int steps);
            progress?.Report(0.95);

            // 이미지에는 치수가 없다 — 화소 수와 DPI 로 되짚는다. DXF 처럼 도면 단위가
            // 있는 게 아니라서, DPI 를 잘못 두면 여기서 바로 크기가 틀어진다.
            var result = new RasterizeResult
            {
                LineCount     = steps > 0 ? steps : hpx,
                RealXLengthMm = wpx * 25.4 / Math.Max(1e-6, param.DropPerInchX),
                RealYLengthMm = hpx * 25.4 / Math.Max(1e-6, param.DropPerInchY),
                BmpPath       = imagePath,
                PatternPath   = patternPath,
                PreviewImage  = src,
            };
            progress?.Report(1.0);
            _lastPattern = pattern;
            return result;
        }

        /// <summary>마지막 변환의 토출 패턴(1패스). 미리보기·전송이 다시 만들지 않고 이걸 쓴다.</summary>
        public PrintPattern? LastPattern => _lastPattern;
        private PrintPattern? _lastPattern;

        // Save 가 만들 인쇄 데이터(.dat)에 들어갈 값들 — 변환 시점의 것을 그대로 들고 있어야 한다.
        // 저장할 때 화면 값을 다시 읽으면, 변환 뒤에 DPI 를 만진 경우 패턴과 파라미터가 어긋난다.
        private ConvertParameters? _lastParam;
        private INozzleLayout?     _lastLayout;
        private double             _lastScanStepUm;

        /// <summary>마지막 변환에 쓰인 노즐 배열. 미리보기가 같은 값으로 보여 줘야 한다.</summary>
        public INozzleLayout? LastLayout => _lastLayout;

        /// <summary>마지막 변환의 모든 패스. Interval 이 1 이면 한 개다.</summary>
        public IReadOnlyList<PrintPattern> LastPasses { get; private set; } = Array.Empty<PrintPattern>();

        /// <summary>변환에서 헤드 범위 밖이라 버려진 노즐 번호. 비어 있지 않으면 번호 기준을 의심할 것.</summary>
        public IReadOnlyList<int> LastIgnoredNozzles { get; private set; } = Array.Empty<int>();

        /// <summary>
        /// 채움 비트맵 → 노즐 격자 → 하프톤 → 패턴 파일.
        ///
        /// <para>
        /// 실패해도 변환 전체를 깨지 않는다 — 비트맵은 이미 나왔고 화면에서 확인할 수 있다.
        /// 노즐 미선택처럼 흔한 상황에서 "DXF 변환 실패"가 뜨면 원인을 엉뚱한 데서 찾게 된다.
        /// </para>
        /// </summary>
        private PrintPattern? BuildPattern(string imagePath, ConvertParameters param,
                                           string stamp, out string? patternPath, out int steps)
        {
            patternPath = null;
            steps = 0;
            LastIgnoredNozzles = Array.Empty<int>();
            LastPasses         = Array.Empty<PrintPattern>();

            var used = param.UsingNozzles;
            if (used == null || used.Count == 0)
            {
                PatternMessage = "사용 노즐이 지정되지 않아 토출 패턴을 만들지 않았습니다 — Nozzle Select 로 지정하세요.";
                return null;
            }

            try
            {
                var gray = LoadGray(imagePath);
                if (gray == null) { PatternMessage = "변환 결과 이미지를 다시 읽지 못했습니다."; return null; }

                var layout = HeadLayout();

                // Interval Change — 방울을 놓는 간격을 이 수로 나눈다. 1 = 노즐 간격 그대로, 2 = ½.
                int div = Math.Max(1, param.Interval);
                double baseStep   = param.ScanStepUm > 0 ? param.ScanStepUm : layout.EffectivePitchUm;
                double scanStep   = baseStep / div;                     // 스캔 방향은 엔코더만 잘게 쓰면 된다
                double passOffset = div > 1 ? layout.EffectivePitchUm / div : 0;

                var settings = new RipSettings
                {
                    DropLevels     = Math.Max(2, param.DropLevels),
                    ScanStepUm     = scanStep,
                    OriginXUm      = 0,
                    BlendHeadSeams = param.BlendHeadSeams,

                    // 칩 헤드 정책은 장비 설정에서 온다 — 실장에서 한 줄 찍어 보고 정하는 값이라
                    // 여기 박아 두면 확인 한 번에 다시 빌드해야 한다. 칩 없는 헤드는 영향 없음.
                    ChipSeam    = HeadSpec.ChipSeam,
                    ScanStagger = HeadSpec.ScanStagger,
                };

                double umPxX = 25400.0 / Math.Max(1e-6, param.DropPerInchX);
                double umPxY = 25400.0 / Math.Max(1e-6, param.DropPerInchY);

                // ★한 장씩 만드는 함수 — 두 축이 <b>같은 장치</b>를 쓴다.
                //   OriginXUm 을 밀면 노즐이 이미지의 다른 자리를 읽는다(`xUm = 노즐X − OriginXUm`).
                //     인터레이스: 피치의 1/div 씩 밀어 가로를 촘촘하게
                //     스와스    : 헤드 한 폭씩 밀어 옆자리를 덮게
                //   (OriginXUm 은 "이미지 원점" 이라 헤드가 오른쪽으로 가는 것과 부호가 반대다)
                IReadOnlyList<int> ignored = Array.Empty<int>();
                PrintPattern BuildAt(double originXUm)
                {
                    var s = new RipSettings
                    {
                        DropLevels     = settings.DropLevels,
                        ScanStepUm     = settings.ScanStepUm,
                        OriginXUm      = originXUm,
                        BlendHeadSeams = settings.BlendHeadSeams,
                    };
                    return PrintPatternBuilder.Build(gray, umPxX, umPxY, layout, used, s, out ignored);
                }

                // 스와스 수를 알려면 헤드 폭이 필요하고, 헤드 폭은 컬럼 X 범위다 — 원점을 밀어도
                // 변하지 않으므로 첫 장을 만들어 재면 된다.
                var pattern = BuildAt(0);

                // 스와스 — 지금 세지 않으면 영영 셀 수 없다.
                //
                // 노즐이 덮는 X 범위보다 그림이 넓으면 넘친 쪽은 <b>어떤 노즐도 읽지 않는다</b>
                // (PrintPatternBuilder 의 `sx >= srcW` 는 반대 경우고, 이쪽은 애초에 노즐이 없다).
                // 게다가 저장되는 WidthMm 은 노즐 X 범위라, 파일을 나중에 열어 봐야 원본이
                // 얼마나 넓었는지 알 수 없다 — 재료가 여기에만 있다.
                double srcWidthMm = gray.GetLength(1) * umPxX / 1000.0;
                double headSpanMm = ColumnSpanMm(pattern);
                int    swaths     = headSpanMm > 0
                    ? Math.Max(1, (int)Math.Ceiling(srcWidthMm / headSpanMm - 1e-6))
                    : 1;
                double headSpanUm = headSpanMm * 1000.0;

                // 스와스 우선 순서로 담는다 — [스와스0 패스0, 스와스0 패스1, 스와스1 패스0, …].
                // 인쇄가 이 순서 그대로 버퍼를 만들고 꺼내 쓴다.
                var images = new List<PrintPattern>(swaths * div);
                for (int sw = 0; sw < swaths; sw++)
                    for (int k = 0; k < div; k++)
                        images.Add(sw == 0 && k == 0
                            ? pattern
                            : BuildAt(-(sw * headSpanUm + k * passOffset)));

                LastIgnoredNozzles = ignored;
                LastPasses = images;
                steps = pattern.Steps;

                _lastParam      = param;
                _lastLayout     = layout;
                _lastScanStepUm = scanStep;

                string folder = Path.Combine(OutputRoot, "IMG_TEMP", stamp);
                PrintPatternFile.Save(folder, images, new PrintPatternFile.PatternMeta
                {
                    DropLevels     = settings.DropLevels,
                    SourceImage    = imagePath,
                    SourceDpiX     = param.DropPerInchX,
                    SourceDpiY     = param.DropPerInchY,
                    CreatedAt      = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    IgnoredNozzles = ignored,
                    PassOffsetXUm  = passOffset,
                    SwathCount     = swaths,
                    SwathPitchUm   = swaths > 1 ? headSpanUm : 0,
                    SourceWidthMm  = srcWidthMm,
                });
                patternPath = folder;

                LastPrintInfo = new PatternPrintInfo(
                    LengthMm:      pattern.Steps * scanStep / 1000.0,
                    SourceWidthMm: srcWidthMm,
                    HeadSpanMm:    headSpanMm,
                    SwathCount:    swaths);

                string body = $"토출 패턴 {pattern.Steps}스텝 × {pattern.Nozzles}노즐";
                if (div > 1) body += $" · 간격 1/{div} ({div}패스, 패스간 {passOffset:0.##}µm)";
                body += $" · 폭 {srcWidthMm:0.#}mm / 헤드 {headSpanMm:0.#}mm";
                body += swaths > 1
                    ? $" · 스와스 {swaths}회 (그림 {images.Count}장, 폭간 {headSpanMm:0.#}mm)"
                    : " · 스와스 1회";
                if (ignored.Count > 0)
                    body += $" (헤드 범위 밖 {ignored.Count}개 제외: {string.Join(",", ignored)})";

                // 겹침·선행 스텝은 <b>고장이 아니라 선택</b>이다 — 말해 주지 않으면 "고른 3,200개 중
                // 2,840개만 쏘는" 것이나 주행이 16mm 길어진 것을 사용자가 알 길이 없다.
                if (pattern.SeamDroppedNozzles.Count > 0)
                    body += $" · 칩 겹침 {pattern.SeamDroppedNozzles.Count}개 제외({HeadSpec.ChipSeam})";
                if (pattern.LeadSteps > 0)
                    body += $" · 칩 스태거 보상 선행 {pattern.LeadSteps}스텝" +
                            $"({pattern.LeadSteps * scanStep / 1000.0:0.#}mm)";

                PatternMessage = body;
                return pattern;
            }
            catch (Exception ex)
            {
                PatternMessage = "토출 패턴 생성 실패: " + ex.Message;
                return null;
            }
        }

        /// <summary>마지막 패턴 생성 결과 설명(성공/실패/제외 노즐). 화면 상태줄에 그대로 쓴다.</summary>
        public string? PatternMessage { get; private set; }

        /// <summary>
        /// 방금 만든 패턴이 <b>어떻게 인쇄되는가</b> — 화면의 인쇄 정보 칸이 이 값을 쓴다.
        ///
        /// <para>여기서 보여 주지 않으면 확인할 자리가 없다. 저장되는 <c>WidthMm</c> 은 노즐
        /// X 범위라 원본이 얼마나 넓었는지 되찾을 수 없고, 주행 거리는 인쇄를 걸어 봐야 안다.
        /// 만든 <b>그 자리에서</b> 보여야 티칭을 다시 잡을지 패턴을 줄일지 판단할 수 있다.</para>
        /// </summary>
        public PatternPrintInfo? LastPrintInfo { get; private set; }

        /// <summary>패턴 하나가 인쇄될 모양 — 길이·폭·스와스. 위치(시작·종료)는 티칭이 더해야 나온다.</summary>
        public sealed record PatternPrintInfo(
            double LengthMm,        // 스캔 방향 주행 거리 = 스텝 수 × 스캔 스텝
            double SourceWidthMm,   // 원본 그림의 가로
            double HeadSpanMm,      // 한 스와스로 덮는 가로 = 쓰는 노즐의 X 범위
            int    SwathCount);     // 다 덮는 데 필요한 스와스 수

        /// <summary>
        /// 컬럼이 덮는 X 폭 [mm] — 첫 노즐과 끝 노즐 사이. 곧 <b>한 스와스로 찍을 수 있는 폭</b>이다.
        ///
        /// <para>노즐 <b>개수</b>가 아니라 X 좌표로 재는 이유: 사용자가 노즐 일부만 고를 수 있고,
        /// 여러 헤드가 겹치면 개수와 폭이 비례하지 않는다.</para>
        /// </summary>
        private static double ColumnSpanMm(PrintPattern pattern)
        {
            if (pattern == null || pattern.Columns.Count == 0) return 0;

            double min = double.MaxValue, max = double.MinValue;
            foreach (var c in pattern.Columns)
            {
                if (c.XUm < min) min = c.XUm;
                if (c.XUm > max) max = c.XUm;
            }
            return (max - min) / 1000.0;
        }

        /// <summary>
        /// 헤드 노즐 배열. 수량·열 수는 <see cref="HeadSpec"/>(레시피의 노즐 정보)에서 오고,
        /// 간격은 장비 설정의 노즐 피치를 쓴다 — 화면마다 다른 숫자를 들고 있으면 안 된다.
        /// </summary>
        /// <summary>
        /// 노즐 배치. 노즐 선택 화면과 <b>같은 것</b>을 쓴다 — 여기서 따로 만들면 화면에서 고른
        /// [A열] 과 POS.dat 에 적히는 노즐이 갈린다(2026-09-18).
        ///
        /// <para>★<see cref="HeadSpec.Layout"/> 이라 칩 수가 1 보다 크면 <b>칩 배치</b>가 온다.
        /// 예전에는 여기가 <c>PlainLayout</c> 고정이어서, 칩 수를 4 로 넣어도 패턴만 2열 3,200개로
        /// 나갔다(화면은 8줄 칩 배치).</para>
        /// </summary>
        private static INozzleLayout HeadLayout() => HeadSpec.Layout;

        /// <summary>
        /// PNG/BMP → [y, x] 농담 배열. <b>값이 클수록 진하다</b>(잉크량 기준).
        /// 도면은 흰 바탕에 검은 잉크라 밝기를 뒤집는다.
        /// </summary>
        private static byte[,]? LoadGray(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

            var src = LoadPreview(path);
            if (src == null) return null;

            var gray8 = new FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Gray8, null, 0);
            int w = gray8.PixelWidth, h = gray8.PixelHeight;
            if (w <= 0 || h <= 0) return null;

            int stride = w;
            var buf = new byte[stride * h];
            gray8.CopyPixels(buf, stride, 0);

            var g = new byte[h, w];
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++) g[y, x] = (byte)(255 - buf[row + x]);   // 어두울수록 진하다
            }
            return g;
        }

        /// <summary>
        /// 빈 캔버스를 <b>실제 파일로</b> 만든다. (Create Empty Layer)
        ///
        /// <para>
        /// 예전에는 경로만 정해 놓고 파일을 안 만들었다. 그러면 Edit Panel 로 그림을 그려도
        /// 래스터라이저가 읽을 것이 없어 변환도 저장도 못 한다 — 빈 레이어 흐름이 통째로 막혔다.
        /// 흰 이미지를 실제로 써 두면 그 뒤는 BMP 를 연 것과 똑같이 흘러간다.
        /// </para>
        /// </summary>
        public RasterizeResult CreateEmptyLayer(ConvertParameters param, double widthMm, double lengthMm)
        {
            string stamp = DateTime.Now.ToString("yyMMdd_HHmmss");
            string dir   = Path.Combine(OutputRoot, "AW_IMG_Data");
            Directory.CreateDirectory(dir);
            string path  = Path.Combine(dir, $"Empty_{stamp}.bmp");

            int w = (int)Math.Round(widthMm  * Math.Max(1e-6, param.DropPerInchX) / 25.4);
            int h = (int)Math.Round(lengthMm * Math.Max(1e-6, param.DropPerInchY) / 25.4);
            w = Math.Max(1, w);
            h = Math.Max(1, h);

            WriteWhiteBmp(path, w, h);

            return new RasterizeResult
            {
                RealXLengthMm = widthMm,
                RealYLengthMm = lengthMm,
                BmpPath       = path,
                PatternPath   = null,     // 아직 아무것도 안 그렸다 — 변환해야 패턴이 생긴다
                PreviewImage  = LoadPreview(path),
            };
        }

        /// <summary>흰 8비트 BMP 한 장. 빈 캔버스라 화소가 전부 255 다.</summary>
        private static void WriteWhiteBmp(string path, int w, int h)
        {
            var bmp = new System.Windows.Media.Imaging.WriteableBitmap(
                w, h, 96, 96, System.Windows.Media.PixelFormats.Gray8, null);
            var row = new byte[w];
            for (int x = 0; x < w; x++) row[x] = 255;
            for (int y = 0; y < h; y++)
                bmp.WritePixels(new System.Windows.Int32Rect(0, y, w, 1), row, w, 0);
            bmp.Freeze();

            var enc = new System.Windows.Media.Imaging.BmpBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        public RasterizeResult OpenBmp(string bmpPath)
        {
            if (!File.Exists(bmpPath))
                throw new FileNotFoundException("BMP 파일이 없습니다.", bmpPath);
            return new RasterizeResult { BmpPath = bmpPath, PreviewImage = LoadPreview(bmpPath) };
        }

        /// <summary>
        /// 인쇄 데이터를 굳힌다. (LabVIEW 저장 버튼 대응)
        ///
        /// <para>
        /// 변환은 이미 <c>pattern.json</c> + <c>pattern.bin</c> 을 남겼다. 저장이 따로 있는 이유는
        /// 원본이 그랬듯 <b>인쇄기가 읽을 형태</b>로 한 벌 더 내보내기 때문이다 —
        /// 패턴 비트맵(눈으로 확인) + POS.dat(노즐 위치) + Print_Para.dat(인쇄 파라미터).
        /// </para>
        /// <para>
        /// 원본은 이 셋을 <c>AW_IMG_Data</c> 에 흩어 놓았지만 여기서는 패턴 폴더 안에 같이 둔다.
        /// 한 번의 변환에서 나온 것들이 한 폴더에 모여 있어야 나중에 무엇으로 찍었는지 되짚을 수 있다.
        /// </para>
        /// </summary>
        public SavedPrintData Save(RasterizeResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));

            var pattern = _lastPattern;
            if (pattern == null || _lastParam == null || _lastLayout == null)
                throw new InvalidOperationException(
                    "저장할 토출 패턴이 없습니다 — Convert 를 먼저 실행하세요. " +
                    "(BMP 만 연 경우에도 패턴은 만들어지지 않습니다)");

            string folder = result.PatternPath
                ?? throw new InvalidOperationException("패턴 폴더 경로가 없습니다.");

            var layout = _lastLayout;
            int dropLevels = Math.Max(2, _lastParam.DropLevels);

            // 인쇄물 크기는 이미지가 아니라 패턴에서 구한다 — 실제로 찍히는 것은 노즐이 닿는
            // 범위와 스텝 수이지, 원본 도면의 크기가 아니다.
            double widthMm  = ColumnSpanMm(pattern);
            double heightMm = pattern.Steps * _lastScanStepUm / 1000.0;

            var para = new PrintDataSet.PrintPara
            {
                DpiX          = _lastParam.DropPerInchX,
                DpiY          = _lastParam.DropPerInchY,
                WidthPx       = pattern.Nozzles,
                HeightPx      = pattern.Steps,
                WidthMm       = widthMm,
                HeightMm      = heightMm,
                // 칩 헤드(S3200)는 <b>헤드 하나</b>다 — 칩은 그 안의 구조이고, 이 파일의 "헤드" 는
                // 물리적으로 따로 달린 헤드를 말한다. 칩을 헤드로 적으면 읽는 쪽이 4개가 달린
                // 장비로 오해한다.
                HeadCount     = layout is NozzleLayout pl ? pl.HeadCount : 1,
                NozzlePerHead = layout is NozzleLayout pl2 ? pl2.Rows * pl2.NozzlesPerRow
                                                           : layout.TotalNozzles,
                BitsPerPixel  = dropLevels <= 2 ? 1 : 8,
                HeadPack      = 0,
                Overlap       = _lastParam.BlendHeadSeams ? 1 : 0,
                SubPixelX     = Math.Max(1, _lastParam.Interval),
                SubPixelY     = Math.Max(1, _lastParam.Interval),
            };

            string baseName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(baseName)) baseName = "Pattern";

            var (bmp, pos, parp) = PrintDataSet.Save(folder, baseName, pattern, para, dropLevels);
            SaveSwathBitmaps(folder, baseName, para, dropLevels);
            return new SavedPrintData(folder, bmp, pos, parp, pattern.Steps, pattern.Nozzles);
        }

        /// <summary>
        /// 스와스(·패스)마다 그림을 한 장씩 더 내보낸다.
        ///
        /// <para>★<b>인쇄는 원래부터 전부 나간다</b> — <c>pattern.s1.bin</c>·<c>s2.bin</c> 을
        /// 모두 읽어 버퍼를 스와스 수만큼 올린다. 모자랐던 것은 <b>눈으로 보는 그림</b>이다.
        /// 지금껏 <c>{이름}.bmp</c> 한 장(첫 폭)뿐이라, 2폭짜리를 열면 절반만 보여
        /// "덜 만들어졌다" 로 읽혔다.</para>
        ///
        /// <para>그리고 그림이 실제 인쇄 소스가 되는 길이 하나 있다 — <c>pattern.bin</c> 이 없는
        /// 옛 폴더다(<c>PrintJob.LoadFolder</c> 의 비트맵 갈래). 그쪽으로 들어가면 첫 폭만
        /// 찍히고, 덜 찍힌 것은 눈에 띄지 않는다.</para>
        ///
        /// <para>이름은 패턴 파일과 같은 규약을 쓴다(<c>pattern.s1.p1.bin</c> ↔
        /// <c>{이름}.s1.p1.bmp</c>). <c>{이름}.bmp</c> 는 첫 장 그대로 남긴다 — 옛 폴더를 읽는
        /// 쪽이 그 이름을 찾기 때문이다.</para>
        /// </summary>
        private void SaveSwathBitmaps(string folder, string baseName,
                                      PrintDataSet.PrintPara para, int dropLevels)
        {
            var images = LastPasses;
            if (images == null || images.Count <= 1) return;

            int swaths = Math.Max(1, LastPrintInfo?.SwathCount ?? 1);
            // 장 수가 스와스로 나누어떨어지지 않으면 어느 장이 어느 폭인지 알 수 없다 —
            // 그때는 이름을 붙이지 않는다(틀린 이름이 붙은 그림이 없는 것보다 나쁘다).
            if (images.Count % swaths != 0) return;
            int passes = images.Count / swaths;

            for (int s = 0; s < swaths; s++)
                for (int p = 0; p < passes; p++)
                {
                    string name = passes <= 1
                        ? $"{baseName}.s{s + 1}.bmp"
                        : $"{baseName}.s{s + 1}.p{p + 1}.bmp";
                    PrintDataSet.WritePatternBmp(Path.Combine(folder, name),
                                                 images[s * passes + p], dropLevels,
                                                 para.DpiX, para.DpiY);
                }
        }

        // 미리보기는 저장 파일 그대로다 — 흰 바탕(비인쇄) + 검은 잉크(인쇄).
        // 색을 바꿔 보여주면 "화면에서 본 것"과 "파일에 든 것"이 달라져, 인쇄가 뒤집혔을 때
        // 화면을 믿을 수 없게 된다. 범례 쪽을 파일에 맞췄다.

        // 파일 잠금을 피하려고 전부 읽어 Freeze — 변환 직후 재변환/삭제가 막히지 않게 한다.
        private static BitmapSource? LoadPreview(string? path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption   = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource     = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }
    }
}
