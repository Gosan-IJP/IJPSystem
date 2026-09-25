using System;
using System.Collections.Generic;
using System.Linq;

namespace IJPSystem.Platform.Infrastructure.Print
{
    /// <summary>RIP 결과 — PCC 로 내려보낼 발사 지도.</summary>
    public sealed class PrintPattern
    {
        /// <summary>[스텝, 컬럼] 방울 단계. 가로 한 줄 = 그 순간 각 노즐이 쏠 크기, 세로 = 진행 순서.</summary>
        public byte[,] Levels { get; init; } = new byte[0, 0];

        /// <summary>컬럼이 어느 노즐인지 — <see cref="Levels"/> 의 열 순서와 1:1.</summary>
        public IReadOnlyList<NozzlePosition> Columns { get; init; } = Array.Empty<NozzlePosition>();

        /// <summary>스캔 방향 한 스텝의 이동량 [µm]. 엔코더 한 칸에 해당한다.</summary>
        public double ScanStepUm { get; init; }

        /// <summary>
        /// 겹침 때문에 <b>이 패턴에서 빼 놓은</b> 노즐 번호(S3200 칩 경계). 고장이 아니라 선택이다 —
        /// 같은 칸에 노즐이 둘이라 한쪽만 쏘게 한 것이고, 화면이 이것을 말해 줘야 사용자가
        /// "고른 3,200개 중 2,840개만 쓴다"는 것을 안다.
        /// </summary>
        public IReadOnlyList<int> SeamDroppedNozzles { get; init; } = Array.Empty<int>();

        /// <summary>
        /// 앞서 있는 노즐을 기다려 주기 위해 <b>앞에 덧붙인 스텝 수</b>. 0 이면 보상하지 않았다.
        /// 스캔은 그만큼 일찍 시작해야 하고, 주행 거리도 그만큼 길어진다.
        /// </summary>
        public int LeadSteps { get; init; }

        public int Steps   => Levels.GetLength(0);
        public int Nozzles => Levels.GetLength(1);
    }

    /// <summary>
    /// 칩이 겹치는 구간(S3200 칩 경계 60노즐)을 어떻게 다룰 것인가.
    ///
    /// <para>그냥 두면 <b>그 띠만 잉크가 두 배</b>다 — 같은 인쇄 격자 칸에 노즐이 둘이고,
    /// 둘 다 자기 X 의 픽셀을 읽어 쏘기 때문이다.</para>
    /// </summary>
    public enum ChipSeamMode
    {
        /// <summary>
        /// 뒷칩의 겹친 노즐을 <b>이 패턴에서 뺀다</b>(기본). 컬럼 하나가 인쇄 격자 한 칸이 되어
        /// S3200 은 3,200 노즐 → 2,840 컬럼 = 120.18mm 가 된다.
        ///
        /// <para>브링업에 이것을 기본으로 두는 이유: 결과가 결정적이고, 찍힌 것만 보고
        /// 맞았는지 알 수 있다. 섞기는 농도로 판정해야 해서 틀려도 티가 늦게 난다.</para>
        /// </summary>
        DropLater,

        /// <summary>
        /// 둘 다 두고 <b>가중치로 나눈다</b> — 앞칩이 1→0, 뒷칩이 0→1 로 넘어가 합이 1 이 된다.
        /// 칩 경계의 미세한 위치 오차가 한 줄로 드러나지 않는 대신, 하프톤에 의존한다.
        /// </summary>
        Blend,

        /// <summary>
        /// 아무것도 하지 않는다 — 겹친 노즐이 둘 다 쏜다. <b>확인용</b>이다(칩 경계가 실제로
        /// 어디인지 잉크 두 배인 띠로 보인다). 양산에 쓰면 그 띠가 그대로 남는다.
        /// </summary>
        Both,
    }

    /// <summary>
    /// 칩이 스캔 방향으로 어긋나 있는 것(S3200: 짝수 칩 15.24mm, 칩 안 A–B 1.016mm)을
    /// <b>누가 보상하는가</b>.
    /// </summary>
    public enum ScanStaggerMode
    {
        /// <summary>
        /// PCC 엔진이 한다(기본). 우리는 순수한 <b>인쇄 격자 이미지</b>를 내려보내고, 엔진의
        /// 번역기가 <c>HeadType = EPSON_S3200</c> 의 도면을 알고 노즐·발사 시점을 배정한다.
        ///
        /// <para>기본으로 두는 이유: 우리가 쓰는 길이 <c>PCMD_IMAGE</c> 계열(번역기 경로)이고,
        /// S3200 샘플 cfg 에 <c>Yinterlace</c>·<c>AsicStitch*</c> 같은 <b>칩 배치를 아는 설정</b>이
        /// 들어 있다. 양쪽이 다 보상하면 어긋남이 두 배가 된다.</para>
        ///
        /// <para>★확인법: 가로 한 줄만 있는 패턴을 찍어 본다. 칩 경계에서 15.24mm 씩 끊겨
        /// 계단으로 나오면 엔진이 보상하지 않는 것이므로 <see cref="Software"/> 로 바꾼다.</para>
        /// </summary>
        EngineCompensates,

        /// <summary>
        /// 우리가 한다 — 앞서 있는 노즐은 그만큼 <b>늦게</b> 쏘도록 컬럼마다 스텝을 밀어 뽑는다.
        /// 패턴 앞에 <c>LeadSteps</c> 만큼 스텝이 붙고 주행 거리가 16.3mm 늘어난다.
        /// </summary>
        Software,
    }

    /// <summary>RIP 입력 파라미터.</summary>
    public sealed class RipSettings
    {
        /// <summary>방울 단계 수(2 이상). 헤드가 낼 수 있는 크기 단계.</summary>
        public int DropLevels { get; init; } = 2;

        /// <summary>스캔 방향 한 스텝 이동량 [µm]. 보통 크로스스캔 실효 간격과 같게 둬 정사각 격자를 만든다.</summary>
        public double ScanStepUm { get; init; }

        /// <summary>이미지 좌상단이 놓일 크로스스캔 위치 [µm]. 노즐 X 와 같은 기준.</summary>
        public double OriginXUm { get; init; }

        /// <summary>
        /// 헤드 이음새 섞기 사용 여부. (LabVIEW "Amount of Overlap" / 오버랩 디더링)
        ///
        /// <para>
        /// 겹치는 <b>폭</b>은 따로 주지 않는다 — 노즐 X 좌표에서 실제로 겹치는 구간을 그대로
        /// 쓴다. 랩뷰처럼 "겹치는 노즐 수"로 주면 그 값과 실제 배치가 어긋났을 때 이음새가
        /// 이중으로 찍히거나 비는데, 위치에서 구하면 그 불일치 자체가 생기지 않는다.
        /// (겹치는 노즐 수를 바꾸고 싶으면 헤드 간격 <c>HeadPitchUm</c> 을 바꾸면 된다)
        /// </para>
        /// </summary>
        public bool BlendHeadSeams { get; init; } = true;

        /// <summary>
        /// 칩 겹침 처리(S3200 칩 경계). 칩이 없는 헤드(S800)에서는 겹치는 쌍이 없어 <b>아무 영향이 없다</b>.
        /// </summary>
        public ChipSeamMode ChipSeam { get; init; } = ChipSeamMode.DropLater;

        /// <summary>
        /// 칩 스캔방향 어긋남 보상 주체. S800 은 어긋남이 0 이라 어느 쪽이든 결과가 같다.
        /// </summary>
        public ScanStaggerMode ScanStagger { get; init; } = ScanStaggerMode.EngineCompensates;
    }

    /// <summary>
    /// 이미지를 <b>노즐 발사 지도</b>로 바꾼다. (LabVIEW "Print Pattern GEN S800" 대응)
    ///
    /// <para><b>순서</b>: 노즐 위치에서 이미지 샘플링 → 이음새 가중 → 디더링 → 지도.</para>
    ///
    /// <para>
    /// 샘플링을 <b>노즐 위치 기준</b>으로 하는 것이 핵심이다. 이미지를 균일 격자로 리샘플한 뒤
    /// 노즐에 나눠주면, 안 쓰는 노즐이나 헤드 사이 빈틈이 있을 때 그림이 그만큼 밀린다.
    /// 각 노즐이 "자기 X 좌표의 픽셀"을 직접 읽으면 노즐이 빠지든 헤드가 떨어져 있든
    /// 그림은 제자리에 남는다.
    /// </para>
    /// <para>
    /// 디더링은 <b>리샘플한 뒤</b> 해야 한다 — 오차 확산은 실제로 찍히는 격자 위에서 이웃에게
    /// 오차를 넘겨야 의미가 있다. 원본에서 디더링하고 리샘플하면 점 배치가 뭉개져 농도가 틀어진다.
    /// </para>
    /// </summary>
    public static class PrintPatternBuilder
    {
        /// <param name="gray">[y, x] 원본 이미지. 값이 클수록 진하다.</param>
        /// <param name="umPerPixelX">원본 가로 1픽셀의 실제 크기 [µm].</param>
        /// <param name="umPerPixelY">원본 세로 1픽셀의 실제 크기 [µm].</param>
        /// <param name="layout">노즐 배열.</param>
        /// <param name="usedNozzles">쓸 노즐 번호. 나머지 자리는 비운다.</param>
        /// <param name="settings">RIP 파라미터.</param>
        /// <param name="ignoredNozzles">범위를 벗어나 버려진 노즐 번호.</param>
        public static PrintPattern Build(byte[,] gray, double umPerPixelX, double umPerPixelY,
                                         INozzleLayout layout, IEnumerable<int> usedNozzles,
                                         RipSettings settings, out IReadOnlyList<int> ignoredNozzles)
        {
            if (gray     == null) throw new ArgumentNullException(nameof(gray));
            if (layout   == null) throw new ArgumentNullException(nameof(layout));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (umPerPixelX <= 0) throw new ArgumentOutOfRangeException(nameof(umPerPixelX));
            if (umPerPixelY <= 0) throw new ArgumentOutOfRangeException(nameof(umPerPixelY));

            double scanStep = settings.ScanStepUm > 0 ? settings.ScanStepUm : layout.EffectivePitchUm;
            if (scanStep <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "스캔 스텝을 정할 수 없다.");

            // 컬럼은 번호 순이 아니라 X 순 — 지도의 왼쪽이 실제로 왼쪽이어야 한다.
            var columns = layout.SortByX(usedNozzles, out ignoredNozzles);

            // 칩 겹침 — 여기서 정리하지 않으면 그 띠만 잉크가 두 배로 들어간다.
            IReadOnlyList<int> dropped = Array.Empty<int>();
            if (settings.ChipSeam == ChipSeamMode.DropLater)
                columns = DropOverlapDuplicates(layout, columns, out dropped);

            bool stagger = settings.ScanStagger == ScanStaggerMode.Software;
            bool blend   = settings.BlendHeadSeams || settings.ChipSeam == ChipSeamMode.Blend;

            var sampled = SampleToNozzleGrid(gray, umPerPixelX, umPerPixelY, columns,
                                             settings.OriginXUm, scanStep, blend, stagger);

            return new PrintPattern
            {
                Levels     = sampled.Length == 0 ? sampled : Halftone.ErrorDiffuse(sampled, settings.DropLevels),
                Columns    = columns,
                ScanStepUm = scanStep,
                SeamDroppedNozzles = dropped,
                LeadSteps  = stagger ? ScanLeadSteps(columns, scanStep) : 0,
            };
        }

        /// <summary>
        /// 겹친 칸에서 <b>뒷칩 노즐을 뺀다</b> — 컬럼 하나가 인쇄 격자 한 칸이 되게.
        ///
        /// <para>앞칩 노즐이 <b>선택에 들어 있을 때만</b> 뺀다. "칩3만 쓰기" 처럼 한쪽만 고른 경우에
        /// 무조건 뒷칩을 빼면 그 60칸이 아무도 쏘지 않는 빈 줄이 된다 — 고른 대로 쓰는 것이 맞다.</para>
        ///
        /// <para>칩이 없는 헤드는 겹치는 쌍이 없어(<see cref="NozzleLayout.OverlapPairs"/> 가 빈 목록)
        /// 컬럼이 <b>그대로</b> 돌아온다. S800 동작이 바뀌지 않는 근거가 이것이다.</para>
        /// </summary>
        public static IReadOnlyList<NozzlePosition> DropOverlapDuplicates(
            INozzleLayout layout, IReadOnlyList<NozzlePosition> columns, out IReadOnlyList<int> dropped)
        {
            if (layout  == null) throw new ArgumentNullException(nameof(layout));
            if (columns == null) throw new ArgumentNullException(nameof(columns));

            var pairs = layout.OverlapPairs();
            if (pairs.Count == 0) { dropped = Array.Empty<int>(); return columns; }

            var present = new HashSet<int>(columns.Select(c => c.Number));
            var remove  = new HashSet<int>(pairs.Where(p => present.Contains(p.Earlier.Number))
                                                .Select(p => p.Later.Number));

            var kept = new List<NozzlePosition>(columns.Count);
            var gone = new List<int>();
            foreach (var c in columns)
            {
                if (remove.Contains(c.Number)) gone.Add(c.Number);
                else                           kept.Add(c);
            }

            dropped = gone;
            return kept;
        }

        /// <summary>
        /// 가장 앞서 있는 노즐의 스캔방향 거리[µm]. S800 = 0, S3200 = 16,256(칩4 A열).
        /// </summary>
        public static double MaxScanOffsetUm(IReadOnlyList<NozzlePosition> columns)
        {
            if (columns == null) throw new ArgumentNullException(nameof(columns));

            double max = 0;
            foreach (var c in columns) if (c.YUm > max) max = c.YUm;
            return max;
        }

        /// <summary>
        /// 앞에 덧붙여야 하는 스텝 수 — 가장 앞선 노즐이 <b>이미지 밖에서</b> 시작하기 때문이다.
        /// S3200 · 42.33µm 스텝이면 385스텝(16.3mm)이다.
        /// </summary>
        public static int ScanLeadSteps(IReadOnlyList<NozzlePosition> columns, double scanStepUm)
        {
            if (scanStepUm <= 0) throw new ArgumentOutOfRangeException(nameof(scanStepUm));
            return (int)Math.Ceiling(MaxScanOffsetUm(columns) / scanStepUm);
        }

        /// <summary>
        /// 이미지를 <b>노즐 격자</b>로 뽑는다 — 각 노즐이 자기 X 좌표의 픽셀을 읽는다.
        /// 디더링 전 단계라 값은 여전히 0~255 농담이다.
        ///
        /// <para>
        /// 따로 낸 이유: 여기서 나온 격자가 "무엇을 찍으려 하는가" 이고, 디더링은 그걸 헤드가
        /// 낼 수 있는 단계로 낮추는 별개의 일이다. 인쇄가 밀렸을 때 매핑이 문제인지 디더링이
        /// 문제인지 이 단계만 떼어 보면 갈린다.
        /// </para>
        /// </summary>
        /// <param name="compensateScanStagger">
        /// 컬럼마다 <see cref="NozzlePosition.YUm"/> 만큼 스텝을 밀어 뽑는다(S3200 칩 스태거).
        /// 기본은 false — PCC 번역기가 보상한다고 보는 쪽이고, S800 은 YUm 이 0 이라 차이가 없다.
        /// </param>
        public static byte[,] SampleToNozzleGrid(byte[,] gray, double umPerPixelX, double umPerPixelY,
                                                 IReadOnlyList<NozzlePosition> columns,
                                                 double originXUm, double scanStepUm, bool blendSeams,
                                                 bool compensateScanStagger = false)
        {
            if (gray    == null) throw new ArgumentNullException(nameof(gray));
            if (columns == null) throw new ArgumentNullException(nameof(columns));
            if (umPerPixelX <= 0) throw new ArgumentOutOfRangeException(nameof(umPerPixelX));
            if (umPerPixelY <= 0) throw new ArgumentOutOfRangeException(nameof(umPerPixelY));
            if (scanStepUm  <= 0) throw new ArgumentOutOfRangeException(nameof(scanStepUm));

            int srcH = gray.GetLength(0), srcW = gray.GetLength(1);
            int nCol = columns.Count;

            // 앞서 있는 노즐은 이미지가 아직 도착하지 않은 동안 헛돈다 — 그 몫을 <b>앞에</b> 붙인다.
            // (붙이지 않으면 칩4 가 그림의 앞 16mm 를 못 찍고, 스텝 0 부터 찍으라고 하면 음수가 된다)
            double leadUm   = compensateScanStagger ? MaxScanOffsetUm(columns) : 0.0;
            int    leadStep = compensateScanStagger ? ScanLeadSteps(columns, scanStepUm) : 0;

            int steps = nCol == 0 ? 0
                      : Math.Max(0, (int)Math.Ceiling((srcH * umPerPixelY + leadUm) / scanStepUm));

            var grid = new byte[steps, nCol];
            if (steps == 0 || nCol == 0) return grid;

            var seam = SeamWeights(columns, blendSeams);

            // 스텝 중앙에서 뽑는다 — 경계에서 뽑으면 반올림 방향에 따라 한 줄이 통째로 밀린다.
            // 앞선 노즐(yUm 큰 쪽)은 <b>그만큼 아래</b>의 이미지 줄을 본다: 같은 순간 그 노즐 밑을
            // 지나는 재료가 기준 노즐보다 yUm 만큼 나중에 인쇄될 자리이기 때문이다.
            int SampleRow(int s, double yUm) =>
                (int)Math.Floor(((s + 0.5 - leadStep) * scanStepUm + yUm) / umPerPixelY);

            for (int s = 0; s < steps; s++)
            {
                // 보상하지 않으면 모든 컬럼이 같은 줄을 본다 — 한 번만 구해 쓴다(3,200컬럼 × 수천 스텝).
                int syCommon = compensateScanStagger ? 0 : SampleRow(s, 0);
                if (!compensateScanStagger && (syCommon < 0 || syCommon >= srcH)) continue;

                for (int c = 0; c < nCol; c++)
                {
                    int sy = compensateScanStagger ? SampleRow(s, columns[c].YUm) : syCommon;
                    if (sy < 0 || sy >= srcH) continue;      // 아직 안 왔거나 이미 지나갔다

                    double xUm = columns[c].XUm - originXUm;
                    if (xUm < 0) continue;
                    int sx = (int)(xUm / umPerPixelX);
                    if (sx < 0 || sx >= srcW) continue;      // 이미지 밖 노즐은 안 쏜다

                    grid[s, c] = (byte)Math.Clamp((int)Math.Round(gray[sy, sx] * seam[c]), 0, 255);
                }
            }
            return grid;
        }

        /// <summary>
        /// 헤드 이음새 가중치. (LabVIEW "Amount of Overlap" / 오버랩 디더링)
        ///
        /// <para>
        /// 헤드가 여러 개면 이음새에서 두 헤드의 노즐이 <b>같은 자리</b>를 덮는다. 그대로 두면
        /// 그 띠만 잉크가 두 배로 들어가 진한 줄이 생긴다. 겹치는 구간에서 왼쪽 헤드는
        /// 1→0 으로 빠지고 오른쪽 헤드는 0→1 로 들어와, 어느 X 에서든 <b>합이 1</b> 이 되게 한다.
        /// </para>
        /// <para>
        /// 노즐 <b>개수</b>가 아니라 <b>X 좌표</b>로 계산하는 이유: 두 헤드가 실제로 겹치면
        /// X 순 컬럼에서 두 헤드의 노즐이 번갈아 섞여 나온다. 개수로 세면 "헤드가 바뀌는 지점"
        /// 자체를 잡을 수 없고, 겹치는 폭도 배치와 어긋날 수 있다. 위치로 재면 둘 다 사라진다.
        /// </para>
        /// <para>
        /// 헤드가 1개거나 서로 안 겹치면 전부 1 이다.
        /// </para>
        /// </summary>
        public static double[] SeamWeights(IReadOnlyList<NozzlePosition> columns, bool blend)
        {
            var w = new double[columns.Count];
            for (int i = 0; i < w.Length; i++) w[i] = 1.0;
            if (!blend || columns.Count == 0) return w;

            // 조각별 X 범위. 이게 서로 물리면 그 구간이 이음새다.
            //
            // ★"조각" 은 헤드<b>와 칩</b>이다 — S3200 은 헤드 하나 안에서 칩 4개가 겹쳐 붙는다.
            //   헤드로만 묶으면 칩 헤드는 조각이 하나뿐이라 이음새가 없다고 판단하고, 겹치는
            //   60노즐 × 3경계에 잉크가 두 배로 들어간다. 칩이 없는 헤드는 Chip 이 전부 0 이라
            //   묶음이 종전과 같다(= S800 동작 불변).
            var span = columns
                .GroupBy(c => (c.Head, c.Chip))
                .ToDictionary(g => g.Key, g => (Min: g.Min(c => c.XUm), Max: g.Max(c => c.XUm)));

            var pieces = span.Keys.OrderBy(k => span[k].Min).ToList();

            for (int i = 1; i < pieces.Count; i++)
            {
                var left = pieces[i - 1]; var right = pieces[i];
                double from = span[right].Min, to = span[left].Max;
                if (to <= from) continue;                    // 안 겹친다 — 섞을 것이 없다

                double width = to - from;
                for (int c = 0; c < columns.Count; c++)
                {
                    double x = columns[c].XUm;
                    if (x < from || x > to) continue;

                    var piece = (columns[c].Head, columns[c].Chip);
                    if (piece == left)  w[c] = Math.Min(w[c], (to - x) / width);
                    if (piece == right) w[c] = Math.Min(w[c], (x - from) / width);
                }
            }
            return w;
        }
    }
}
