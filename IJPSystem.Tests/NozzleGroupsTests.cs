using System.Collections.Generic;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 노즐 선택 화면의 칩·열 단위 빠른 선택 검증.
    ///
    /// <para>여기서 한 칸만 어긋나면 "칩3 을 껐는데 칩2 가 꺼지는" 식으로 조용히 틀린다 —
    /// 3,200개짜리 막대에서는 눈으로 못 잡는다.</para>
    /// <para>★버튼은 번호를 계산하지 않고 <b>배치가 내놓은 위치</b>를 묶는다. 그래야 화면에서 고른
    /// [A열] 과 인쇄가 읽는 A열이 같다(2026-09-18).</para>
    /// </summary>
    public class NozzleGroupsTests
    {
        // S3200 = 4칩 × 2열 × 400 = 3,200
        private const int Chips = 4, PerChipRow = 400, First = 1, Last = 3200;

        private static IReadOnlyList<NozzlePosition> S3200(
            ChipHeadLayout.Numbering order = ChipHeadLayout.Numbering.ChipRowBlock)
            => ChipHeadLayout.S3200(order).All().ToList();

        /// <summary>S800 = 2열 × 400, 열을 번갈아 센다(홀수 = A열).</summary>
        private static IReadOnlyList<NozzlePosition> S800()
            => new NozzleLayout(rows: 2, nozzlesPerRow: 400,
                                inRowPitchUm: 84.7, rowOffsetUm: 42.35).All().ToList();

        // 칩 버튼은 칩 수만큼 나오고 800개씩 맡는다
        [Fact]
        public void ChipButtons_OnePerChip_800Each()
        {
            var chips = NozzleGroups.ByChip(S3200(), First, Last);

            Assert.Equal(4, chips.Count);
            Assert.Equal(new[] { "칩1", "칩2", "칩3", "칩4" }, chips.Select(g => g.Label));
            Assert.All(chips, g => Assert.Equal(800, g.Nozzles.Count));
        }

        // 칩 버튼은 서로 겹치지 않고 전체를 덮는다
        [Fact]
        public void ChipButtons_DisjointAndCoverAll()
        {
            // 겹치면 한 칩을 끌 때 옆 칩까지 꺼지고, 비면 그 노즐은 어느 버튼으로도 못 집는다.
            var all = NozzleGroups.ByChip(S3200(), First, Last).SelectMany(g => g.Nozzles).ToList();

            Assert.Equal(3200, all.Count);
            Assert.Equal(3200, all.Distinct().Count());
            Assert.Equal(1,    all.Min());
            Assert.Equal(3200, all.Max());
        }

        // ChipRowBlock 규약에서 칩1은 1~800 칩2는 801~1600 이다
        [Fact]
        public void Chip1Is1To800_Chip2Is801To1600()
        {
            var chips = NozzleGroups.ByChip(S3200(), First, Last);

            Assert.Equal(new[] { 1, 800 },     new[] { chips[0].Nozzles.Min(), chips[0].Nozzles.Max() });
            Assert.Equal(new[] { 801, 1600 },  new[] { chips[1].Nozzles.Min(), chips[1].Nozzles.Max() });
            Assert.Equal(new[] { 2401, 3200 }, new[] { chips[3].Nozzles.Min(), chips[3].Nozzles.Max() });
        }

        // 열 버튼은 칩마다 흩어진 토막을 모두 모은다
        [Fact]
        public void RowButtons_CollectSegmentsAcrossChips()
        {
            // ★ A열은 칩1·2·3·4 에 400개씩 흩어져 있다. 한 토막만 잡으면 그 칩만 켜진다.
            var rows = NozzleGroups.ByRow(S3200(), First, Last);

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] { "A열", "B열" }, rows.Select(g => g.Label));
            Assert.All(rows, g => Assert.Equal(1600, g.Nozzles.Count));

            // A열 = 칩1의 1~400, 칩2의 801~1200, 칩3의 1601~2000, 칩4의 2401~2800
            var a = rows[0].Nozzles;
            Assert.Contains(1,    a);
            Assert.Contains(400,  a);
            Assert.Contains(801,  a);
            Assert.Contains(2800, a);
            Assert.DoesNotContain(401, a);    // 401~800 은 칩1의 B열
        }

        // 열 버튼들도 겹치지 않고 전체를 덮는다
        [Fact]
        public void RowButtons_DisjointAndCoverAll()
        {
            var all = NozzleGroups.ByRow(S3200(), First, Last).SelectMany(g => g.Nozzles).ToList();

            Assert.Equal(3200, all.Count);
            Assert.Equal(3200, all.Distinct().Count());
        }

        // 칩 하나면 칩 버튼을 만들지 않는다
        [Fact]
        public void SingleChip_NoChipButtons()
        {
            // 칩이 없는 헤드(S800)에서 "칩1" 하나만 뜨면 [전체] 와 같은 뜻이라 화면만 어지럽다.
            Assert.Empty(NozzleGroups.ByChip(S800(), 1, 800));
        }

        // ── S800: 열을 번갈아 센다 ────────────────────────────────────────────
        // 예전에는 [A열] 이 1~400 을 집었다. 그러면 실제로는 A·B 가 섞인 헤드 왼쪽 절반이 잡혀
        // POS.dat 의 노즐 간격이 84.7µm 가 아니라 42.35µm 로 나왔다(2026-09-18).

        // A열은 홀수 400개다
        [Fact]
        public void S800_RowAIsOddNumbers()
        {
            var rows = NozzleGroups.ByRow(S800(), 1, 800);

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] { "A열", "B열" }, rows.Select(g => g.Label));
            Assert.Equal(400, rows[0].Nozzles.Count);
            Assert.All(rows[0].Nozzles, n => Assert.Equal(1, n % 2));
            Assert.All(rows[1].Nozzles, n => Assert.Equal(0, n % 2));
            Assert.Equal(new[] { 1, 799 }, new[] { rows[0].Nozzles.First(), rows[0].Nozzles.Last() });
            Assert.Equal(new[] { 2, 800 }, new[] { rows[1].Nozzles.First(), rows[1].Nozzles.Last() });
        }

        // 한 열만 쓰면 노즐 간격이 실효 간격의 두 배가 된다
        [Fact]
        public void S800_RowAloneSpansFullHeadAtInRowPitch()
        {
            // 이것이 이 수정의 목적이다 — A열만 쓰면 84.7µm 간격으로 헤드 전폭을 덮어야 한다.
            var layout = new NozzleLayout(2, 400, 84.7, 42.35);
            var rowA   = NozzleGroups.ByRow(layout.All(), 1, 800)[0].Nozzles;

            var xs = rowA.Select(n => layout.PositionOf(n)!.Value.XUm).ToList();

            Assert.Equal(84.7, xs[1] - xs[0], precision: 4);
            Assert.Equal(399 * 84.7, xs[^1] - xs[0], precision: 3);   // ≈33.8mm = 헤드 전폭
        }

        // 막대 줄은 열 하나씩이고 줄 안은 X 순이다
        [Fact]
        public void S800_LinesAreOneRowEach_InXOrder()
        {
            var lines = NozzleGroups.Lines(S800(), 1, 800);

            Assert.Equal(2, lines.Count);
            Assert.Equal(new[] { 1, 3, 5 }, lines[0].Take(3));
            Assert.Equal(new[] { 2, 4, 6 }, lines[1].Take(3));
        }

        // S3200 막대는 칩×열 = 8줄이다
        [Fact]
        public void S3200_LinesAreChipTimesRow()
        {
            var lines = NozzleGroups.Lines(S3200(), First, Last);

            Assert.Equal(8, lines.Count);
            Assert.All(lines, l => Assert.Equal(400, l.Count));
            Assert.Equal(3200, lines.SelectMany(l => l).Distinct().Count());
        }

        // 버튼은 자기가 집는 번호를 말한다
        [Fact]
        public void Group_HintShowsWhatItPicks()
        {
            // "A열" 이라는 이름만으로는 1~400 인지 홀수인지 알 수 없다 — 고른 뒤에야 틀린 걸 안다.
            var rowA = NozzleGroups.ByRow(S800(), 1, 800)[0];

            Assert.Contains("1, 3, 5", rowA.Hint);
            Assert.Contains("799", rowA.Hint);
            Assert.Contains("400개", rowA.Hint);
        }

        // 설정이 헤드보다 크게 잡혀도 없는 번호를 넣지 않는다
        [Fact]
        public void ConfigLargerThanHead_NoNonexistentNumbers()
        {
            // 배치는 3,200개인데 장비 설정의 총 노즐 수가 3,000 으로 적혀 있는 경우.
            // 그대로 두면 선택은 되고 토출 단계에서 조용히 빠진다.
            var chips = NozzleGroups.ByChip(S3200(), 1, 3000);

            Assert.All(chips, g => Assert.All(g.Nozzles, n => Assert.InRange(n, 1, 3000)));
            Assert.Equal(3000, chips.SelectMany(g => g.Nozzles).Count());
            Assert.DoesNotContain(chips[3].Nozzles, n => n > 3000);
        }

        // 시작 번호가 1이 아니어도 따라간다
        [Fact]
        public void NonOneStartNumber_Followed()
        {
            var layout = new NozzleLayout(2, 100, 84.7, 42.35, firstNozzleNumber: 0);
            var rows   = NozzleGroups.ByRow(layout.All(), 0, 199);

            Assert.Equal(0, rows[0].Nozzles.First());
            Assert.Equal(1, rows[1].Nozzles.First());
        }

        // 열 이름은 도면 표기를 따른다
        [Theory]
        [InlineData(0,  "A")]
        [InlineData(1,  "B")]
        [InlineData(25, "Z")]
        [InlineData(26, "27")]   // 26개를 넘으면 숫자로 — 글자가 겹치면 어느 열인지 못 읽는다
        public void RowNames_FollowDrawing(int index, string expected)
            => Assert.Equal(expected, NozzleGroups.RowName(index));
    }
}
