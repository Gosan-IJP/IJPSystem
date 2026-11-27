using System;
using System.Collections.Generic;

namespace IJPSystem.Platform.Infrastructure.Print.Rjet
{
    /// <summary>
    /// 한 장(스와스×패스 하나)을 RJet 이 받는 모양으로 바꿔 놓은 것.
    /// <c>RJETwritePixel</c> 의 인수가 그대로 들어 있다.
    /// </summary>
    /// <param name="Positions">엔코더 카운트 — 인쇄 순서대로 <b>늘어난다</b>.</param>
    /// <param name="Data">노즐당 1바이트. 길이는 <c>PixelCount × NozzleCount</c>.</param>
    /// <param name="NozzleCount">한 픽셀에 들어가는 노즐 수 = 드라이버가 보고한 노즐 수.</param>
    public sealed record RjetPixelBlock(int[] Positions, byte[] Data, int NozzleCount)
    {
        /// <summary>실제로 보낼 픽셀 수 — <b>빈 스텝은 빠져 있다</b>.</summary>
        public int PixelCount => Positions.Length;

        /// <summary>보낼 바이트 수. 드라이버가 압축하므로 내려가는 양은 이보다 적을 수 있다.</summary>
        public int TotalBytes => Data.Length;

        /// <summary>마지막 픽셀의 엔코더 카운트 — 주행 거리를 가늠할 때 쓴다. 비면 0.</summary>
        public int LastPosition => Positions.Length > 0 ? Positions[^1] : 0;

        /// <summary>화면·로그에 남길 한 줄.</summary>
        public string Describe() =>
            $"픽셀 {PixelCount:N0}개 × {NozzleCount}노즐 = {TotalBytes:N0}바이트, " +
            $"엔코더 0~{LastPosition:N0}카운트";
    }

    /// <summary>
    /// 발사 지도를 <b>엔코더 좌표 + 노즐 바이트</b>로 바꾸는 셈. 하드웨어를 모른다 —
    /// 그래서 장비 없이 전부 시험할 수 있다(<c>RjetPixelDataTests</c>).
    ///
    /// <para><b>Meteor 와 무엇이 다른가</b>:
    /// <list type="bullet">
    ///   <item>비트를 모으지 않는다. Meteor 는 MSB-first DWORD 로 포장해야 하지만
    ///         (<c>MeteorImageBuffer.Pack</c>, bpp 1·2·4) RJet 은 <b>노즐당 1바이트</b>를
    ///         그대로 받고 압축은 드라이버가 한다.</item>
    ///   <item>대신 <b>엔코더 좌표를 PC 가 계산한다</b>. Meteor 는 스캔 시작 위치만 주고
    ///         엔진이 발사 시점을 배정하지만, RJet 은 픽셀마다 "몇 카운트에서 쏠지"를
    ///         우리가 적어 보낸다. 이 변환이 틀리면 그림이 스캔 방향으로 늘거나 줄어든다.</item>
    ///   <item><b>찍을 자리만</b> 보낸다. 빈 스텝은 위치 목록에 없다 — 16노즐 헤드는
    ///         한 픽셀이 16바이트뿐이라, 빈 구간이 긴 패턴에서 이 희소성이 크게 줄여 준다.</item>
    /// </list></para>
    /// </summary>
    public static class RjetPixelData
    {
        /// <summary>
        /// 발사 지도 한 장 → 전송 블록.
        /// </summary>
        /// <param name="pattern">RIP 결과 한 장.</param>
        /// <param name="encoderUmPerCount">엔코더 1카운트의 이동량[µm]. 설정에서 온다.</param>
        /// <param name="nozzleCount">
        /// 드라이버가 보고한 노즐 수. 0 이면 패턴 컬럼 수를 그대로 쓴다.
        /// 패턴 컬럼보다 <b>많으면</b> 남는 노즐은 0(미발사)으로 채운다.
        /// </param>
        /// <param name="startCount">이 장의 첫 스텝이 놓일 엔코더 카운트(스와스 시작점).</param>
        /// <param name="reverseNozzleOrder">
        /// 드라이버 노즐 번호가 거꾸로 붙은 헤드(<c>NozzleInverseOrder</c>)면 참.
        /// 뒤집는 기준은 <paramref name="nozzleCount"/> 전체다.
        /// </param>
        public static RjetPixelBlock FromPattern(
            PrintPattern pattern,
            double encoderUmPerCount,
            int nozzleCount = 0,
            int startCount = 0,
            bool reverseNozzleOrder = false)
        {
            if (pattern == null) throw new ArgumentNullException(nameof(pattern));

            if (encoderUmPerCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(encoderUmPerCount),
                    "엔코더 1카운트의 이동량[µm]이 0 이하입니다 — 설정에 넣어야 위치를 계산할 수 있습니다.");

            if (pattern.ScanStepUm <= 0)
                throw new ArgumentException(
                    "패턴의 스캔 스텝이 0 입니다 — 스텝 하나가 몇 µm 인지 모르면 엔코더 좌표를 낼 수 없습니다.",
                    nameof(pattern));

            int steps = pattern.Steps;
            int cols  = pattern.Nozzles;
            if (steps <= 0 || cols <= 0)
                throw new ArgumentException("패턴이 비었습니다.", nameof(pattern));

            int nz = nozzleCount > 0 ? nozzleCount : cols;
            if (nz < cols)
                throw new ArgumentException(
                    $"헤드 노즐 {nz}개가 패턴 컬럼 {cols}개보다 적습니다 — 그림의 일부가 잘려 나갑니다. " +
                    "패턴을 이 헤드 폭으로 다시 뽑아야 합니다(스와스 분할).",
                    nameof(nozzleCount));

            // ★그리드가 엔코더보다 촘촘하면 서로 다른 스텝이 같은 카운트로 뭉친다.
            //   뭉친 쪽은 조용히 사라지므로(덜 찍히는 것이 아니라 틀리게 찍힌다) 여기서 막는다.
            if (pattern.ScanStepUm < encoderUmPerCount)
                throw new ArgumentException(
                    $"스캔 스텝 {pattern.ScanStepUm:F3}µm 가 엔코더 1카운트 {encoderUmPerCount:F3}µm 보다 " +
                    "촘촘합니다 — 두 스텝이 같은 엔코더 위치로 겹쳐 방울이 사라집니다. " +
                    "스캔 스텝을 키우거나 엔코더 분해능을 올려야 합니다.",
                    nameof(pattern));

            double countsPerStep = pattern.ScanStepUm / encoderUmPerCount;

            // ① 찍을 스텝만 고른다.
            var kept = new List<int>(steps);
            for (int s = 0; s < steps; s++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (pattern.Levels[s, c] > 0) { kept.Add(s); break; }
                }
            }

            if (kept.Count == 0)
                throw new ArgumentException("방울이 하나도 없습니다 — 빈 그림입니다.", nameof(pattern));

            // ② 위치와 노즐 바이트.
            long bytes = (long)kept.Count * nz;
            if (bytes > int.MaxValue)
                throw new ArgumentException(
                    $"보낼 바이트가 너무 큽니다({kept.Count:N0}픽셀 × {nz}노즐).", nameof(pattern));

            var positions = new int[kept.Count];
            var data      = new byte[(int)bytes];

            for (int p = 0; p < kept.Count; p++)
            {
                int s = kept[p];
                positions[p] = startCount + (int)Math.Round(s * countsPerStep, MidpointRounding.AwayFromZero);

                int baseIdx = p * nz;
                for (int c = 0; c < cols; c++)
                {
                    byte level = pattern.Levels[s, c];
                    if (level == 0) continue;   // 배열은 이미 0 이다
                    int dst = reverseNozzleOrder ? nz - 1 - c : c;
                    data[baseIdx + dst] = level;
                }
            }

            // ③ 늘어나는지 확인 — 드라이버는 순서대로라고 가정한다. 위의 촘촘함 검사를
            //    통과했으면 깨질 일이 없지만, 깨졌을 때 조용히 넘어가면 원인을 찾기 어렵다.
            for (int p = 1; p < positions.Length; p++)
            {
                if (positions[p] > positions[p - 1]) continue;
                throw new InvalidOperationException(
                    $"엔코더 위치가 {p}번째에서 늘어나지 않습니다({positions[p - 1]} → {positions[p]}) — " +
                    "드라이버는 인쇄 순서대로 늘어나는 좌표를 받습니다.");
            }

            return new RjetPixelBlock(positions, data, nz);
        }

        /// <summary>
        /// 파형 제어점 <c>{t,V, t,V, …}</c> 의 <b>전압만</b> 배율을 건다.
        ///
        /// <para>★<b>시간은 건드리지 않는다.</b> 홀수 자리만 전압이고, 시간까지 같이 늘리면
        /// 파형이 느려져 액적 속도가 아니라 방울 모양이 바뀐다 — 보정하려던 것과 다른 것이
        /// 움직인다. Meteor 의 <c>CPEX_WF_VScaleCoeff</c> 가 하던 일을 여기서 손으로 한다.</para>
        /// </summary>
        /// <param name="controlPoints">길이가 짝수인 <c>{t,V, …}</c> 배열.</param>
        /// <param name="coefficient">배율. <c>HeadVoltageScale.ToCoefficient</c> 가 만든다.</param>
        /// <param name="maxVolt">
        /// 헤드 드라이버 상한[V] — RD16B 는 40, SG1024V·RD256QV 는 100 이다.
        /// 0 이면 조이지 않는다.
        /// </param>
        public static double[] ScaleVoltages(IReadOnlyList<double> controlPoints, double coefficient, double maxVolt = 0)
        {
            if (controlPoints == null) throw new ArgumentNullException(nameof(controlPoints));
            if (controlPoints.Count % 2 != 0)
                throw new ArgumentException(
                    $"제어점 배열 길이가 {controlPoints.Count} 로 홀수입니다 — {{t,V, t,V, …}} 쌍이어야 합니다.",
                    nameof(controlPoints));

            var cp = new double[controlPoints.Count];
            for (int i = 0; i < cp.Length; i++)
            {
                if (i % 2 == 0) { cp[i] = controlPoints[i]; continue; }   // 시간은 그대로

                double v = controlPoints[i] * coefficient;
                if (maxVolt > 0) v = Math.Clamp(v, -maxVolt, maxVolt);
                cp[i] = v;
            }
            return cp;
        }
    }

    /// <summary>
    /// 변환해 둔 장들을 <b>전송기와 명령 객체가 같이 보는</b> 자리.
    ///
    /// <para><b>★왜 이런 것이 필요한가 — RJet 에는 버퍼 번호가 없다.</b> Meteor 는 엔진
    /// 메모리에 장을 올려 두고 번호(<c>bufferId</c>)로 가리킨다. RJet 드라이버의 픽셀
    /// 메모리는 <b>순차 하나</b>라 "3번 장을 찍어라" 가 성립하지 않는다 —
    /// <c>rewindMemory</c> 로 되감고 처음부터 쓰는 것뿐이다.</para>
    ///
    /// <para>그래서 역할을 이렇게 나눈다:
    /// <list type="bullet">
    ///   <item><c>Download</c>(적재) = <b>변환해서 PC 에 들고 있기</b>. 드라이버로는 아직
    ///         아무것도 안 나간다.</item>
    ///   <item><c>SendImage</c>(스와스 직전) = 그 장을 <b>그때 드라이버에 쓰고</b> 인쇄를 건다.</item>
    /// </list>
    /// 이것이 꼼수가 아니라 RJet 의 제약을 따른 것이다 — 토출·인쇄 중에는 드라이버와
    /// 통신할 수 없으니(매뉴얼 21-1) 장을 바꾸는 일은 스와스 <b>사이</b>에만 할 수 있다.</para>
    ///
    /// <para><b>★그래서 READY 의 뜻이 Meteor 와 다르다.</b> Meteor 의 READY 는 "엔진 메모리에
    /// 들어 있다" 이고 RJet 의 READY 는 "PC 안에서 변환이 끝났다" 다. 둘 다 "PCC/드라이버
    /// 안에 있다" 는 뜻이 아니라는 점에서는 같다(<c>PrintReadyState.ReadyToPrint</c> 주석).</para>
    /// </summary>
    public sealed class RjetImageStore
    {
        private IReadOnlyList<RjetPixelBlock> _blocks = Array.Empty<RjetPixelBlock>();

        /// <summary>엔코더 1카운트의 이동량[µm]. 설정에서 넣는다. 0 이면 변환이 거부된다.</summary>
        public double EncoderUmPerCount { get; set; }

        /// <summary>쓸 헤드 드라이버 번호. 헤드가 여러 대면 스와스 계획이 이것을 정한다.</summary>
        public int HeadIndex { get; set; }

        /// <summary>드라이버 노즐 번호가 거꾸로 붙은 헤드인가.</summary>
        public bool ReverseNozzleOrder { get; set; }

        /// <summary>변환해 둔 장들 — 스와스 × 패스, 스와스 우선 순서.</summary>
        public IReadOnlyList<RjetPixelBlock> Blocks => _blocks;

        public void Set(IReadOnlyList<RjetPixelBlock> blocks)
            => _blocks = blocks ?? throw new ArgumentNullException(nameof(blocks));

        public void Clear() => _blocks = Array.Empty<RjetPixelBlock>();

        /// <summary>
        /// 번호로 장을 찾는다. ★번호는 <b>목록 순번</b>이지 드라이버 버퍼 핸들이 아니다 —
        /// <c>IPrintDataDownloader.BufferIds</c> 가 내주는 것과 같은 값이다.
        /// </summary>
        public bool TryGet(uint id, out RjetPixelBlock block)
        {
            if (id < (uint)_blocks.Count) { block = _blocks[(int)id]; return true; }
            block = null!;
            return false;
        }
    }
}
