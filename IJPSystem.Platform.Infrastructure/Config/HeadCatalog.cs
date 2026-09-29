using System;
using System.Collections.Generic;
using System.Linq;

namespace IJPSystem.Platform.Infrastructure.Config
{
    /// <summary>
    /// 아는 프린트 헤드의 목록과 <b>그 헤드의 기본 사양</b>.
    ///
    /// <para><b>왜 필요한가</b>: 지금까지 배치를 고르는 기준은 <c>칩 수 &gt; 1</c> 이었다.
    /// 헤드가 엡손 둘뿐일 때는 그것으로 갈렸지만, <b>셋째가 붙는 순간 이분법이 깨진다</b> —
    /// 칩이 없으면서 열이 여덟인 헤드를 "S800" 으로 볼 수는 없다. 그래서 헤드를 <b>이름으로</b>
    /// 고르고, 배치·기본값·보이는 칸을 그 이름에 매단다(2026-09-29).</para>
    ///
    /// <para><b>레시피가 이름을 들고 있다</b>. 장비 설정이 아니라 레시피다 — 장비 하나로 헤드를
    /// 갈아 쓰고, [적용] 을 누르는 순간이 곧 헤드 교체이기 때문이다.</para>
    ///
    /// <para><b>모르는 이름은 막지 않는다</b>: 이름이 비었거나 목록에 없으면 <b>지금까지 하던 대로</b>
    /// 칩 수로 판단한다. 옛 레시피에는 이 칸이 없고, 그것들이 그대로 돌아야 한다.</para>
    /// </summary>
    public static class HeadCatalog
    {
        /// <summary>노즐이 어떤 모양으로 놓였는가 — 배치 모델을 고르는 기준.</summary>
        public enum Geometry
        {
            /// <summary>열이 고르게 반복되는 헤드(S800). <see cref="Print.NozzleLayout"/>.</summary>
            Plain,

            /// <summary>칩이 겹치며 이어 붙은 헤드(S3200). <see cref="Print.ChipHeadLayout"/>.</summary>
            ChippedOverlap,
        }

        /// <summary>헤드 하나의 사양. 레시피에 값이 없을 때 채워 넣을 <b>기본값</b>이기도 하다.</summary>
        public sealed record Entry(
            string   Name,
            Geometry Shape,
            int      NozzleCount,
            int      Rows,
            int      NozzlesPerRow,
            double   InRowPitchUm,
            int      ChipCount,
            double   HeadWidthMm)
        {
            /// <summary>칩 관련 칸(칩 수·겹침·칩 간격)이 이 헤드에 뜻이 있는가.</summary>
            public bool UsesChips => Shape == Geometry.ChippedOverlap;
        }

        // ── 아는 헤드 ─────────────────────────────────────────────────────────
        // 새 헤드를 붙일 때 <b>여기에 한 줄</b>이 출발점이다. 배치가 아래 둘로 표현되지 않으면
        // Geometry 에 값을 더하고 INozzleLayout 구현을 하나 만든다 — 그 자리가 이미 열려 있다.

        public const string EpsonS800  = "EPSON_S800";
        public const string EpsonS3200 = "EPSON_S3200";

        private static readonly Entry[] _all =
        {
            // S800 — 2열 × 400, 한 열 안 84.7µm(300npi). 두 열이 반 피치 엇갈려 600npi.
            new(EpsonS800,  Geometry.Plain, 800, 2, 400, 84.7, 1, 33.88),

            // S3200 — 4칩 × 2열 × 400. 겹침 60노즐이라 폭은 3,200 × 피치가 아니라 120.184mm.
            // 한 열 안 간격은 실효 42.3333 의 두 배다.
            new(EpsonS3200, Geometry.ChippedOverlap, 3200, 2, 400,
                Print.ChipHeadLayout.S3200EffectivePitchUm * 2, 4, 120.184),
        };

        /// <summary>아는 헤드 이름 — 레시피 화면의 목록에 그대로 쓴다.</summary>
        public static IReadOnlyList<string> Names => _all.Select(e => e.Name).ToArray();

        /// <summary>아는 헤드 전부.</summary>
        public static IReadOnlyList<Entry> All => _all;

        /// <summary>이름으로 찾는다(대소문자 무시). 모르는 이름이면 null.</summary>
        public static Entry? Find(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            string key = Normalize(name);
            return _all.FirstOrDefault(e => Normalize(e.Name) == key);
        }

        /// <summary>
        /// 배치 모델을 정한다. <b>이름을 모르면 칩 수로</b> — 옛 레시피(이 칸이 없는 것)가
        /// 지금까지와 똑같이 돌아야 한다.
        /// </summary>
        public static Geometry ShapeOf(string? name, int chipCount)
            => Find(name)?.Shape
               ?? (chipCount > 1 ? Geometry.ChippedOverlap : Geometry.Plain);

        /// <summary>
        /// 두 이름이 같은 헤드를 가리키는가. 목록에 없는 이름끼리도 비교할 수 있어야 한다 —
        /// 레시피의 헤드 종류와 PCC cfg 의 <c>HeadType</c> 을 맞춰 보는 데 쓴다.
        /// 한쪽이라도 비면 <c>false</c>(모르는 것은 "같다"가 아니다).
        /// </summary>
        public static bool SameHead(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return Normalize(a) == Normalize(b);
        }

        /// <summary>
        /// 이름 맞추기 — <c>EPSON-S3200</c> · <c>epson s3200</c> · <c>EPSON_S3200</c> 을 같게 본다.
        ///
        /// <para>현장에서 손으로 적는 칸이라 구분자가 섞인다. 여기서 흡수하지 않으면 하이픈 하나로
        /// "모르는 헤드" 가 되어 조용히 칩 수 판단으로 떨어진다 — 그게 가장 찾기 어려운 종류다.</para>
        /// </summary>
        private static string Normalize(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
            return sb.ToString();
        }
    }
}
