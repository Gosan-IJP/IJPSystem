using System.Collections.Generic;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// S3200(400×2열×4칩) 물리 배치 검증.
    ///
    /// <para><b>여기 있는 시험은 번호 규약이 바뀌어도 그대로 성립한다</b> — 전부 물리 주소
    /// (칩·열·칩 안 번호)로만 확인하기 때문이다. 번호 규약은 아직 미확정이고, 확정되면
    /// <see cref="ChipHeadLayout.Numbering"/> 기본값만 바꾸면 된다.</para>
    ///
    /// <para>기준은 헤드 도면의 세 숫자다: <c>120.184mm (2839/600inch)</c>,
    /// <c>1.016mm (24/600inch)</c>, <c>15.24mm (360/600inch)</c>. 계산이 이 셋과 맞아떨어지면
    /// 피치·겹침·칩 배치가 모두 맞은 것이다.</para>
    /// </summary>
    public class ChipHeadLayoutTests
    {
        private static ChipHeadLayout S3200(
            ChipHeadLayout.Numbering order = ChipHeadLayout.Numbering.ChipRowBlock)
            => ChipHeadLayout.S3200(order);

        // ── 도면 대조 ─────────────────────────────────────────────────────────

        // 노즐 수는 3200이다
        [Fact]
        public void NozzleCount_Is3200()
        {
            var h = S3200();
            Assert.Equal(3200, h.TotalNozzles);
            Assert.Equal(800,  h.NozzlesPerChip);
        }

        // 인쇄폭이 도면의 120 184mm 와 같다
        [Fact]
        public void PrintWidth_MatchesDrawing120_184mm()
        {
            // 도면: 120.184mm = 2839/600 inch. 이 값이 맞으면 피치·겹침·칩수가 전부 맞은 것이다.
            // (정확값은 2839×25400/600 = 120184.333µm 이고, 도면 표기는 그것을 mm 세 자리로 반올림한 것)
            var h = S3200();
            Assert.Equal(2840, h.SlotCount);              // 격자 칸 = 2839 + 1
            Assert.Equal(120.184, h.PrintWidthUm / 1000.0, precision: 3);
        }

        // 겹침 때문에 격자 칸이 노즐 수보다 적다
        [Fact]
        public void Overlap_MakesFewerCellsThanNozzles()
        {
            // 3200개가 2840칸에 놓인다 — 360개는 앞 칩과 같은 칸에 겹쳐 있다.
            var h = S3200();
            Assert.True(h.SlotCount < h.TotalNozzles);
            Assert.Equal(360, h.TotalNozzles - h.SlotCount);
        }

        // 실효 피치는 600npi 이고 열 안 간격은 그 두 배다
        [Fact]
        public void EffectivePitch600Npi_InRowSpacingDouble()
        {
            var h = S3200();
            Assert.Equal(42.3333, h.EffectivePitchUm, precision: 4);
            Assert.Equal(84.6667, h.InRowPitchUm,     precision: 4);
            Assert.Equal(600.0,   h.EffectiveDpi,     precision: 3);
        }

        // 칩은 60노즐씩 겹치고 340만큼만 나아간다
        [Fact]
        public void Chips_Overlap60_Advance340()
        {
            var h = S3200();
            Assert.Equal(60,  h.OverlapNozzles);
            Assert.Equal(340, h.ChipAdvanceNozzles);
        }

        // ── 크로스스캔 배치 ───────────────────────────────────────────────────

        // 칩1 A1 이 원점이고 B1 이 반 피치 옆이다
        [Fact]
        public void Chip1A1_IsOrigin_B1_IsHalfPitchAway()
        {
            // A 와 B 가 반 피치 어긋나 맞물려야 600npi 가 된다. 같은 자리면 300npi 밖에 안 된다.
            var h = S3200();
            Assert.Equal(0, h.At(1, NozzleRow.A, 1).Slot);
            Assert.Equal(1, h.At(1, NozzleRow.B, 1).Slot);
            Assert.Equal(h.EffectivePitchUm, h.At(1, NozzleRow.B, 1).XUm, precision: 4);
        }

        // 마지막 노즐은 칩4 B400 이고 2839번 칸이다
        [Fact]
        public void LastNozzle_IsChip4B400_Cell2839()
        {
            var h = S3200();
            var last = h.At(4, NozzleRow.B, 400);
            Assert.Equal(2839, last.Slot);
            Assert.Equal(120.184, last.XUm / 1000.0, precision: 3);
        }

        // 도면의 Over Lap 이 실제로 같은 칸에 놓인다
        [Fact]
        public void DrawingOverlap_LandsOnSameCell()
        {
            // 도면 표기: 칩1 A#341~A#400 이 칩2 A#1~A#60 과 겹친다.
            var h = S3200();
            Assert.Equal(h.At(2, NozzleRow.A, 1).Slot,  h.At(1, NozzleRow.A, 341).Slot);
            Assert.Equal(h.At(2, NozzleRow.A, 60).Slot, h.At(1, NozzleRow.A, 400).Slot);
            Assert.Equal(h.At(2, NozzleRow.B, 1).Slot,  h.At(1, NozzleRow.B, 341).Slot);
        }

        // 겹침 쌍은 열당 60개씩 칩 경계마다 나온다
        [Fact]
        public void OverlapPairs_60PerRowAtEachChipBoundary()
        {
            var h = S3200();
            var pairs = h.OverlapPairs();

            Assert.Equal(3 * 2 * 60, pairs.Count);              // 경계 3 × 열 2 × 60
            Assert.All(pairs, p => Assert.Equal(p.Earlier.Slot, p.Later.Slot));
            Assert.All(pairs, p => Assert.Equal(p.Earlier.Chip + 1, p.Later.Chip));
        }

        // 모든 칸이 빠짐없이 채워진다
        [Fact]
        public void AllCells_AreFilled()
        {
            // 한 칸이라도 비면 그 줄에 인쇄가 안 된다 — 흰 줄로 나타난다.
            var h = S3200();
            var slots = h.AllByAddress().Select(p => p.Slot).ToHashSet();

            Assert.Equal(h.SlotCount, slots.Count);
            Assert.Equal(0, slots.Min());
            Assert.Equal(h.SlotCount - 1, slots.Max());
        }

        // ── 스캔 방향(발사 시점) ──────────────────────────────────────────────

        // 짝수 칩은 스캔방향으로 15 24mm 앞서 있다
        [Fact]
        public void EvenChips_Lead15_24mmInScan()
        {
            // 이 값을 무시하고 동시에 쏘면 칩마다 15mm 어긋난 그림이 나온다.
            var h = S3200();
            Assert.Equal(0,     h.At(1, NozzleRow.A, 1).YUm, precision: 3);
            Assert.Equal(15240, h.At(2, NozzleRow.B, 1).YUm, precision: 3);
            Assert.Equal(0,     h.At(3, NozzleRow.A, 1).YUm, precision: 3);
            Assert.Equal(15240, h.At(4, NozzleRow.B, 1).YUm, precision: 3);
        }

        // 칩 안 두 열은 1 016mm 떨어져 있고 짝수 칩은 앞뒤가 뒤집힌다
        [Fact]
        public void ChipRows_1_016mmApart_EvenChipsSwapped()
        {
            // 도면: 칩1·3 은 A 가 앞(왼쪽), 칩2·4 는 B 가 앞. 뒤집힘을 빠뜨리면
            // 짝수 칩의 두 열이 1.016mm 씩 반대로 어긋난다.
            var h = S3200();

            Assert.Equal(0,    h.At(1, NozzleRow.A, 1).YUm, precision: 3);
            Assert.Equal(1016, h.At(1, NozzleRow.B, 1).YUm, precision: 3);

            Assert.Equal(15240,        h.At(2, NozzleRow.B, 1).YUm, precision: 3);
            Assert.Equal(15240 + 1016, h.At(2, NozzleRow.A, 1).YUm, precision: 3);
        }

        // ── 번호 규약 (미확정 — 갈아 끼울 수 있다는 것만 확인) ────────────────

        // 어떤 번호 규약이든 1대1 대응이 된다
        [Theory]
        [InlineData(ChipHeadLayout.Numbering.ChipRowBlock)]
        [InlineData(ChipHeadLayout.Numbering.ChipInterleaved)]
        [InlineData(ChipHeadLayout.Numbering.ByPosition)]
        public void AnyNumbering_IsOneToOne(ChipHeadLayout.Numbering order)
        {
            // 규약이 무엇이든 번호 하나에 노즐 하나여야 한다. 겹치거나 비면 패턴이 조용히 어긋난다.
            var h = S3200(order);
            var numbers = h.AllByAddress().Select(p => p.Number).ToList();

            Assert.Equal(h.TotalNozzles, numbers.Count);
            Assert.Equal(h.TotalNozzles, numbers.Distinct().Count());
            Assert.Equal(1, numbers.Min());
            Assert.Equal(h.TotalNozzles, numbers.Max());
        }

        // 번호에서 주소로 돌아와도 같은 노즐이다
        [Theory]
        [InlineData(ChipHeadLayout.Numbering.ChipRowBlock)]
        [InlineData(ChipHeadLayout.Numbering.ChipInterleaved)]
        [InlineData(ChipHeadLayout.Numbering.ByPosition)]
        public void NumberToAddress_RoundTrips(ChipHeadLayout.Numbering order)
        {
            var h = S3200(order);
            foreach (var p in h.AllByAddress())
            {
                var back = h.PositionOf(p.Number);
                Assert.NotNull(back);
                Assert.Equal(p.Chip, back!.Value.Chip);
                Assert.Equal(p.Row,  back.Value.Row);
                Assert.Equal(p.Slot, back.Value.Slot);
            }
        }

        // ChipRowBlock 은 칩1 A 400개 다음에 칩1 B 가 온다
        [Fact]
        public void ChipRowBlock_Chip1AThenChip1B()
        {
            var h = S3200(ChipHeadLayout.Numbering.ChipRowBlock);
            Assert.Equal(1,   h.At(1, NozzleRow.A, 1).Number);
            Assert.Equal(400, h.At(1, NozzleRow.A, 400).Number);
            Assert.Equal(401, h.At(1, NozzleRow.B, 1).Number);
            Assert.Equal(801, h.At(2, NozzleRow.A, 1).Number);
        }

        // ChipInterleaved 는 번호가 1 늘면 한 칸 옆이다
        [Fact]
        public void ChipInterleaved_NextNumberIsNextCell()
        {
            var h = S3200(ChipHeadLayout.Numbering.ChipInterleaved);
            Assert.Equal(1, h.At(1, NozzleRow.A, 1).Number);
            Assert.Equal(2, h.At(1, NozzleRow.B, 1).Number);
            Assert.Equal(3, h.At(1, NozzleRow.A, 2).Number);
        }

        // ── 정렬 ──────────────────────────────────────────────────────────────

        // 위치순 정렬은 칸 순서를 따르고 범위밖은 돌려준다
        [Fact]
        public void SortByPosition_FollowsCells_ReturnsOutOfRange()
        {
            var h = S3200();
            var sorted = h.SortByX(new[] { 900, 1, 5000, 401, 1, -3 }, out var ignored);

            Assert.Equal(new[] { 5000, -3 }, ignored);          // 중복(1)은 조용히 넘긴다
            Assert.Equal(3, sorted.Count);
            for (int i = 1; i < sorted.Count; i++)
                Assert.True(sorted[i - 1].Slot <= sorted[i].Slot);
        }

        // ── 설정 검사 ─────────────────────────────────────────────────────────

        // 겹침이 열 전체면 거부한다
        [Fact]
        public void OverlapWholeRow_Throws()
        {
            // 400 겹치면 다음 칩이 앞으로 못 나아가 폭이 늘지 않는다 — 조용히 두면 원인 찾기 어렵다.
            Assert.Throws<System.ArgumentOutOfRangeException>(() =>
                new ChipHeadLayout(4, 400, 400, 42.3333, 1016, 15240));
        }

        // 겹침이 없으면 칩이 그대로 이어 붙는다
        [Fact]
        public void NoOverlap_ChipsAbut()
        {
            // 겹침 0 이면 칸 수 = 노즐 수. 일반 헤드로도 쓸 수 있다는 확인.
            var h = new ChipHeadLayout(4, 400, 0, 42.3333, 1016, 15240);
            Assert.Equal(h.TotalNozzles, h.SlotCount);
            Assert.Empty(h.OverlapPairs());
        }

        // ── 장비 설정 연결 ────────────────────────────────────────────────────

        // 번호 규약 문자열을 읽는다
        [Theory]
        [InlineData("",                ChipHeadLayout.Numbering.ChipRowBlock)]   // 미설정 = 기본
        [InlineData("ChipRowBlock",    ChipHeadLayout.Numbering.ChipRowBlock)]
        [InlineData("chipinterleaved", ChipHeadLayout.Numbering.ChipInterleaved)] // 대소문자 무관
        [InlineData("ByPosition",      ChipHeadLayout.Numbering.ByPosition)]
        public void ParsesNumberingString(string value, ChipHeadLayout.Numbering expected)
            => Assert.Equal(expected, IJPSystem.Platform.Infrastructure.Config.HeadSpec.ParseNumbering(value));

        // 오타난 번호 규약은 기본값으로 넘기지 않고 막는다
        [Fact]
        public void MisspelledNumbering_ThrowsInsteadOfDefault()
        {
            // 조용히 기본값으로 가면 패턴이 통째로 재배치되는데 화면에는 아무 표시가 없다.
            Assert.Throws<System.ArgumentException>(
                () => IJPSystem.Platform.Infrastructure.Config.HeadSpec.ParseNumbering("ChipRowBlok"));
        }
    }
}
