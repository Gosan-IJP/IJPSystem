using System;
using System.Collections.Generic;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 칩 헤드(S3200)를 <b>RIP 이 실제로 그렇게 다루는지</b> 검증.
    ///
    /// <para><see cref="ChipHeadLayoutTests"/> 가 배치(좌표)를 보는 반면 여기는 패턴이 나오는
    /// 길을 본다. 2026-09-24 까지 배치는 칩을 알고 있었지만 RIP 은 <c>PlainLayout</c> 고정이어서,
    /// 칩 수를 4 로 넣어도 패턴은 칩을 모르는 2열 3,200개로 나갔다 — 화면(8줄)과 인쇄가 갈렸다.</para>
    ///
    /// <para><b>절반은 S800 이 그대로인지 보는 시험이다.</b> 지금 돌고 있는 장비가 S800 이라,
    /// 칩 지원을 넣다가 S800 이 조용히 달라지는 것이 가장 위험하다.</para>
    /// </summary>
    public class ChipHeadRipTests
    {
        private static ChipHeadLayout S3200() => ChipHeadLayout.S3200();

        /// <summary>
        /// 실효 피치 42.3333…µm — <b>도면 상수를 그대로</b> 쓴다.
        ///
        /// <para>소수 몇 자리로 잘라 쓰면(42.3333) 스태거 16,256µm 이 384스텝으로 딱 나누어지지 않고
        /// 384.0003 이 되어 선행 스텝이 385 로 올림된다. 시험이 실제 계산과 한 스텝 어긋나는데
        /// 원인은 헤드가 아니라 시험의 리터럴이다.</para>
        /// </summary>
        private const double Pitch = ChipHeadLayout.S3200EffectivePitchUm;

        /// <summary>칩4 A열이 앞서 있는 거리(15.24mm + 1.016mm)를 스텝으로 옮긴 값 = 384스텝.</summary>
        private const int StaggerSteps = 384;

        // S800 = 2열 × 400, 한 열 안 84.7µm, 열끼리 반 피치 엇갈림
        private static NozzleLayout S800()
            => new NozzleLayout(rows: 2, nozzlesPerRow: 400, inRowPitchUm: 84.7, rowOffsetUm: 84.7 / 2);

        /// <summary>가로로 꽉 찬 회색 이미지 — 어느 노즐이든 자기 X 에서 잉크를 만난다.</summary>
        private static byte[,] Solid(int h, int w, byte v = 255)
        {
            var g = new byte[h, w];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) g[y, x] = v;
            return g;
        }

        private static IEnumerable<int> AllOf(INozzleLayout layout)
            => Enumerable.Range(1, layout.TotalNozzles);

        // ── 겹침 처리 ─────────────────────────────────────────────────────────

        // 겹치는 쌍은 360개다 (경계 3 × 열 2 × 60)
        [Fact]
        public void OverlapPairs_Are360()
        {
            Assert.Equal(360, S3200().OverlapPairs().Count);
        }

        // 기본값이면 컬럼이 인쇄 격자 칸 수(2840)와 같아진다
        [Fact]
        public void DropLater_MakesOneColumnPerPrintSlot()
        {
            var h = S3200();
            var pattern = PrintPatternBuilder.Build(
                Solid(4, 4000), umPerPixelX: Pitch, umPerPixelY: Pitch,
                h, AllOf(h), new RipSettings { ScanStepUm = Pitch }, out var ignored);

            Assert.Empty(ignored);
            // 3,200 노즐 중 겹친 360 을 빼면 2,840 — 도면의 격자 칸 수와 같다.
            Assert.Equal(h.SlotCount, pattern.Nozzles);
            Assert.Equal(2840, pattern.Nozzles);
            Assert.Equal(360, pattern.SeamDroppedNozzles.Count);

            // 한 칸에 컬럼이 하나뿐이어야 잉크가 두 배로 들어가지 않는다.
            Assert.Equal(pattern.Nozzles, pattern.Columns.Select(c => c.Slot).Distinct().Count());
        }

        // 겹침을 그냥 두면 같은 칸에 컬럼이 둘이다
        [Fact]
        public void Both_LeavesDoubledSlots()
        {
            var h = S3200();
            var pattern = PrintPatternBuilder.Build(
                Solid(4, 4000), Pitch, Pitch, h, AllOf(h),
                new RipSettings { ScanStepUm = Pitch, ChipSeam = ChipSeamMode.Both },
                out _);

            Assert.Equal(3200, pattern.Nozzles);
            Assert.Empty(pattern.SeamDroppedNozzles);
            // 360 개가 남의 칸에 겹쳐 있다 — 이 상태로 찍으면 그 띠만 잉크가 두 배다.
            Assert.Equal(2840, pattern.Columns.Select(c => c.Slot).Distinct().Count());
        }

        // 앞칩을 안 고르면 뒷칩 노즐을 빼지 않는다
        [Fact]
        public void DropLater_KeepsLaterNozzle_WhenEarlierNotSelected()
        {
            var h = S3200();
            // 칩3 만 고른다(ChipRowBlock: 칩3 = 1601~2400).
            var onlyChip3 = Enumerable.Range(1601, 800).ToList();

            var kept = PrintPatternBuilder.DropOverlapDuplicates(h, h.SortByX(onlyChip3, out _),
                                                                 out var dropped);

            // 고른 것이 전부 남아야 한다 — 짝이 없는 겹침은 겹침이 아니다.
            Assert.Empty(dropped);
            Assert.Equal(800, kept.Count);
        }

        // 섞기를 고르면 겹친 칸의 가중치 합이 1이다
        [Fact]
        public void Blend_SumsToOneAcrossChipSeam()
        {
            var h = S3200();
            var columns = h.SortByX(AllOf(h), out _);
            var w = PrintPatternBuilder.SeamWeights(columns, blend: true);

            // 겹친 칸(같은 Slot 에 컬럼 둘)마다 두 가중치를 더하면 1 이어야 한다.
            var bySlot = new Dictionary<int, double>();
            var count  = new Dictionary<int, int>();
            for (int i = 0; i < columns.Count; i++)
            {
                int slot = columns[i].Slot;
                bySlot[slot] = bySlot.TryGetValue(slot, out double s) ? s + w[i] : w[i];
                count[slot]  = count.TryGetValue(slot, out int n) ? n + 1 : 1;
            }

            var doubled = count.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToList();
            Assert.Equal(360, doubled.Count);                       // 겹친 칸 수 = 겹침 쌍 수
            foreach (int slot in doubled)
                Assert.Equal(1.0, bySlot[slot], precision: 6);
        }

        // ── 스캔방향 스태거 ───────────────────────────────────────────────────

        // 가장 앞선 노즐은 칩4 A열이고 16 256µm 앞서 있다
        [Fact]
        public void MaxScanOffset_IsChip4RowA()
        {
            var h = S3200();
            var columns = h.SortByX(AllOf(h), out _);

            // 짝수 칩은 15.24mm 앞서 있고 그 안에서 뒤쪽 열이 1.016mm 더 간다(짝수 칩은 A 가 뒤쪽).
            Assert.Equal(15240 + 1016, PrintPatternBuilder.MaxScanOffsetUm(columns), precision: 3);
            Assert.Equal(StaggerSteps, PrintPatternBuilder.ScanLeadSteps(columns, Pitch));
        }

        // 보상을 켜면 스텝이 선행분만큼 늘어난다
        [Fact]
        public void SoftwareStagger_AddsLeadSteps()
        {
            var h = S3200();
            var img = Solid(100, 4000);                      // 100줄 × 42.3333µm = 4.23mm

            var engine = PrintPatternBuilder.Build(img, Pitch, Pitch, h, AllOf(h),
                new RipSettings { ScanStepUm = Pitch }, out _);
            var soft = PrintPatternBuilder.Build(img, Pitch, Pitch, h, AllOf(h),
                new RipSettings { ScanStepUm = Pitch, ScanStagger = ScanStaggerMode.Software },
                out _);

            Assert.Equal(0, engine.LeadSteps);
            Assert.Equal(StaggerSteps, soft.LeadSteps);
            Assert.Equal(engine.Steps + StaggerSteps, soft.Steps);
        }

        // 보상을 켜면 앞선 노즐이 늦게 쏜다
        [Fact]
        public void SoftwareStagger_FiresLeadingNozzleLater()
        {
            var h = S3200();

            // 이미지 첫 줄만 잉크 — 컬럼마다 "언제 쏘는가" 가 그대로 드러난다.
            var img = new byte[20, 4000];
            for (int x = 0; x < 4000; x++) img[0, x] = 255;

            var p = PrintPatternBuilder.Build(img, Pitch, Pitch, h, AllOf(h),
                new RipSettings { DropLevels = 2, ScanStepUm = Pitch,
                                  ScanStagger = ScanStaggerMode.Software }, out _);

            // 칩1 A열(YUm=0)과 칩4 A열(YUm=16256)이 첫 줄을 쏘는 스텝을 비교한다.
            int FirstFiringStep(Func<NozzlePosition, bool> pick)
            {
                int col = -1;
                for (int c = 0; c < p.Columns.Count; c++) if (pick(p.Columns[c])) { col = c; break; }
                Assert.True(col >= 0, "해당 노즐이 컬럼에 없다");
                for (int s = 0; s < p.Steps; s++) if (p.Levels[s, col] > 0) return s;
                return -1;
            }

            int chip1 = FirstFiringStep(c => c.Chip == 1 && c.Row == 0);
            int chip4 = FirstFiringStep(c => c.Chip == 4 && c.Row == 0);

            // 앞서 있는 칩4 가 <b>먼저</b> 그림을 만난다 — 선행 스텝을 앞에 붙인 덕분에
            // 칩1 은 그만큼 뒤에서 같은 줄을 찍는다(둘이 글라스의 같은 자리에 찍힌다).
            Assert.True(chip4 >= 0 && chip1 >= 0);
            Assert.Equal(StaggerSteps, chip1 - chip4);
        }

        // ── S800 은 그대로다 ──────────────────────────────────────────────────

        // S800 은 겹침도 선행도 없다
        [Fact]
        public void S800_HasNoOverlapAndNoLead()
        {
            var h = S800();
            Assert.Empty(h.OverlapPairs());

            var pattern = PrintPatternBuilder.Build(
                Solid(20, 1000), 42.35, 42.35, h, AllOf(h),
                new RipSettings { ScanStepUm = 42.35 }, out var ignored);

            Assert.Empty(ignored);
            Assert.Equal(800, pattern.Nozzles);            // 하나도 안 빠진다
            Assert.Empty(pattern.SeamDroppedNozzles);
            Assert.Equal(0, pattern.LeadSteps);
        }

        // S800 은 정책을 무엇으로 두어도 결과가 같다
        [Theory]
        [InlineData(ChipSeamMode.DropLater,  ScanStaggerMode.EngineCompensates)]
        [InlineData(ChipSeamMode.Blend,      ScanStaggerMode.EngineCompensates)]
        [InlineData(ChipSeamMode.Both,       ScanStaggerMode.EngineCompensates)]
        [InlineData(ChipSeamMode.DropLater,  ScanStaggerMode.Software)]
        public void S800_IsUnaffectedByChipPolicies(ChipSeamMode seam, ScanStaggerMode stagger)
        {
            var h   = S800();
            var img = Solid(20, 1000, 200);

            var baseline = PrintPatternBuilder.Build(img, 42.35, 42.35, h, AllOf(h),
                new RipSettings { ScanStepUm = 42.35 }, out _);
            var other = PrintPatternBuilder.Build(img, 42.35, 42.35, h, AllOf(h),
                new RipSettings { ScanStepUm = 42.35, ChipSeam = seam, ScanStagger = stagger },
                out _);

            Assert.Equal(baseline.Steps,   other.Steps);
            Assert.Equal(baseline.Nozzles, other.Nozzles);
            for (int s = 0; s < baseline.Steps; s++)
                for (int c = 0; c < baseline.Nozzles; c++)
                    Assert.Equal(baseline.Levels[s, c], other.Levels[s, c]);
        }

        // 한 열만 골라도 S800 이 종전처럼 홀수 400개를 집는다
        [Fact]
        public void S800_RowSelection_StillPicksOddNumbers()
        {
            var h = S800();
            var rowA = h.All().Where(p => p.Row == 0).Select(p => p.Number).ToList();

            Assert.Equal(400, rowA.Count);
            Assert.All(rowA, n => Assert.True(n % 2 == 1, $"{n} 번이 홀수가 아니다"));

            var pattern = PrintPatternBuilder.Build(Solid(10, 1000), 84.7, 42.35, h, rowA,
                new RipSettings { ScanStepUm = 42.35 }, out _);
            Assert.Equal(400, pattern.Nozzles);
            Assert.Empty(pattern.SeamDroppedNozzles);
        }
    }
}
