using System;
using System.Collections.Generic;
using System.Linq;

namespace IJPSystem.Platform.Infrastructure.Print
{
    /// <summary>
    /// 노즐 번호를 <b>칩 단위 / 열 단위</b> 덩어리로 나눈다 — 노즐 선택 화면의 빠른 선택 버튼과
    /// 선택 막대가 쓴다.
    ///
    /// <para>
    /// 순수 계산만 둔다(WPF 없음). 화면에 두면 헤드 설정을 띄우지 않고는 시험할 수 없는데,
    /// 여기서 한 칸만 어긋나도 "칩3 을 껐는데 칩2 가 꺼지는" 식으로 조용히 틀린다.
    /// </para>
    ///
    /// <para><b>번호를 계산하지 않는다</b> — 배치(<see cref="NozzleLayout"/>·<see cref="ChipHeadLayout"/>)가
    /// 내놓은 위치를 그대로 묶는다. 예전에는 "한 열을 끝까지 센다"고 <b>가정</b>해 번호를 잘랐는데,
    /// S800 은 열을 번갈아 세므로(홀수=A열, 짝수=B열) [A열] 버튼이 1~400 을 집었다. 그러면 실제로는
    /// A·B 가 섞인 헤드 왼쪽 절반이 잡혀, 노즐 간격이 84.7µm 가 아니라 42.35µm 인 POS.dat 이
    /// 조용히 나온다(2026-09-18). 배치를 보는 곳이 하나면 화면과 인쇄가 어긋날 수 없다.</para>
    /// </summary>
    public static class NozzleGroups
    {
        /// <summary>노즐 덩어리 하나 — 버튼 하나에 대응한다.</summary>
        public readonly struct Group
        {
            public Group(string label, IReadOnlyList<int> nozzles)
            {
                Label = label; Nozzles = nozzles; Hint = Describe(nozzles);
            }

            public string Label { get; }
            public IReadOnlyList<int> Nozzles { get; }

            /// <summary>
            /// 이 버튼이 <b>실제로</b> 집는 번호 — "1, 3, 5 … 799 (400개)".
            /// 이름만으로는 A열이 1~400 인지 홀수인지 알 수 없어, 고른 뒤에야 틀린 걸 안다.
            /// </summary>
            public string Hint { get; }

            private static string Describe(IReadOnlyList<int> ns)
            {
                if (ns == null || ns.Count == 0) return "없음";
                if (ns.Count <= 4) return string.Join(", ", ns) + $" ({ns.Count}개)";
                return $"{ns[0]}, {ns[1]}, {ns[2]} … {ns[ns.Count - 1]} ({ns.Count}개)";
            }
        }

        /// <summary>
        /// 칩별 덩어리. 칩이 1개면 <b>빈 목록</b> — 칩이 없는 헤드에서 "칩1" 버튼 하나만 뜨면
        /// [전체] 와 같은 뜻이라 화면만 어지럽다.
        /// </summary>
        public static IReadOnlyList<Group> ByChip(IEnumerable<NozzlePosition> positions,
                                                  int firstNozzle, int lastNozzle)
        {
            var chips = GroupBy(positions, firstNozzle, lastNozzle, p => p.Chip);
            return chips.Count <= 1
                ? Array.Empty<Group>()
                : chips.Select(g => new Group($"칩{g.Key}", g.Nozzles)).ToList();
        }

        /// <summary>
        /// 열별 덩어리. <b>한 열은 헤드 전폭에 걸쳐 있다</b> — S800 의 A열은 홀수 400개가
        /// 84.7µm 간격으로 33.8mm 를 덮고, S3200 의 A열은 칩1·2·3·4 에 400개씩 흩어진 1,600개다.
        /// </summary>
        public static IReadOnlyList<Group> ByRow(IEnumerable<NozzlePosition> positions,
                                                 int firstNozzle, int lastNozzle)
            => GroupBy(positions, firstNozzle, lastNozzle, p => p.Row)
               .Select(g => new Group($"{RowName(g.Key)}열", g.Nozzles))
               .ToList();

        /// <summary>
        /// 선택 막대가 그릴 <b>줄</b> — 칩 하나의 열 하나가 한 줄이고, 줄 안은 X 순이다.
        /// S800 = 2줄(A·B), S3200 = 8줄(칩4 × 열2).
        ///
        /// <para>막대가 번호를 스스로 계산하지 않고 이걸 받아 그려야, 화면에 칠해진 자리와
        /// [A열] 버튼과 POS.dat 이 같은 노즐을 가리킨다.</para>
        /// </summary>
        public static IReadOnlyList<IReadOnlyList<int>> Lines(IEnumerable<NozzlePosition> positions,
                                                              int firstNozzle, int lastNozzle)
            => InRange(positions, firstNozzle, lastNozzle)
               .GroupBy(p => (p.Chip, p.Row))
               .OrderBy(g => g.Key.Chip).ThenBy(g => g.Key.Row)
               .Select(g => (IReadOnlyList<int>)Sorted(g))
               .ToList();

        /// <summary>열 이름 — 도면 표기(Row A / Row B)를 따른다. 열이 26개를 넘으면 숫자로.</summary>
        public static string RowName(int rowIndex)
            => rowIndex is >= 0 and < 26 ? ((char)('A' + rowIndex)).ToString() : (rowIndex + 1).ToString();

        /// <summary>
        /// 키 하나로 묶고 키 순으로 세운다. 덩어리 안은 항상 X 순 — 버튼이 잡는 첫·끝 번호가
        /// 막대에서 보이는 왼쪽·오른쪽 끝과 같아야 한다.
        /// </summary>
        private static List<(int Key, IReadOnlyList<int> Nozzles)> GroupBy(
            IEnumerable<NozzlePosition> positions, int firstNozzle, int lastNozzle,
            Func<NozzlePosition, int> key)
            => InRange(positions, firstNozzle, lastNozzle)
               .GroupBy(key)
               .OrderBy(g => g.Key)
               .Select(g => (g.Key, (IReadOnlyList<int>)Sorted(g)))
               .ToList();

        /// <summary>
        /// 범위 안의 번호만 남긴다. 장비 설정이 헤드보다 크게 잡혀 있으면(칩 수 × 열 수 × 열당 &gt;
        /// 총 노즐 수) 없는 번호가 섞이는데, 그대로 두면 선택은 되고 토출 단계에서 조용히 빠진다.
        /// </summary>
        private static IEnumerable<NozzlePosition> InRange(IEnumerable<NozzlePosition> positions,
                                                           int firstNozzle, int lastNozzle)
        {
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            return positions.Where(p => p.Number >= firstNozzle && p.Number <= lastNozzle);
        }

        // 같은 X 면 번호 순으로 — 겹치는 칩 노즐이 있어도 순서가 실행마다 달라지지 않게.
        private static List<int> Sorted(IEnumerable<NozzlePosition> group)
            => group.OrderBy(p => p.XUm).ThenBy(p => p.Number).Select(p => p.Number).ToList();
    }
}
