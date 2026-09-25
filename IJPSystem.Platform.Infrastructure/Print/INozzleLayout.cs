using System.Collections.Generic;

namespace IJPSystem.Platform.Infrastructure.Print
{
    /// <summary>
    /// 노즐 배치가 <b>RIP 에 내놓아야 하는 것</b>. 헤드 종류를 모른 채 패턴을 만들 수 있게 한다.
    ///
    /// <para><b>왜 필요한가</b>: 칩 헤드 모델(<see cref="ChipHeadLayout"/>)은 2026-08-13 에 들어왔지만
    /// RIP 경로는 <c>HeadSpec.PlainLayout</c> 을 구상 타입으로 받고 있었다. 그래서 칩 수를 4 로 넣으면
    /// 노즐 선택 화면은 8줄 칩 배치로 보이는데 패턴은 2열 3,200개(폭 135mm, 겹침 무시)로 나갔다 —
    /// 화면과 인쇄가 갈리는, 2026-09-18 과 같은 부류의 어긋남이다. 배치를 인터페이스로 받으면
    /// 그 갈림이 생길 자리가 없어진다.</para>
    ///
    /// <para>여기 없는 값(열 수·한 열 노즐 수 같은 것)은 <b>헤드 종류에 따라 뜻이 달라진다</b> —
    /// S800 의 "열"은 헤드 전체의 열이고 S3200 의 "열"은 칩 안의 열이다. 뜻이 갈리는 값은
    /// 공통으로 두지 않고, 필요한 쪽이 구상 타입을 알고 쓰게 한다.</para>
    /// </summary>
    public interface INozzleLayout
    {
        /// <summary>전체 노즐 수. S800 = 800, S3200 = 3,200.</summary>
        int TotalNozzles { get; }

        /// <summary>크로스스캔 실효 간격[µm] — 인쇄 해상도를 정하는 값. 두 헤드 모두 42.33(600npi).</summary>
        double EffectivePitchUm { get; }

        /// <summary>크로스스캔 해상도[dpi].</summary>
        double EffectiveDpi { get; }

        /// <summary>노즐 번호의 물리 위치. 범위를 벗어나면 null.</summary>
        NozzlePosition? PositionOf(int nozzleNumber);

        /// <summary>모든 노즐을 번호 순으로.</summary>
        IEnumerable<NozzlePosition> All();

        /// <summary>사용 노즐을 크로스스캔 위치 순으로. 범위 밖·중복은 <paramref name="ignored"/> 로.</summary>
        IReadOnlyList<NozzlePosition> SortByX(IEnumerable<int> nozzleNumbers, out IReadOnlyList<int> ignored);

        /// <summary>
        /// 같은 인쇄 격자 칸을 쓰는 노즐 쌍 — 칩이 겹쳐 붙은 헤드에만 있다(S3200 = 360쌍).
        /// <b>둘 다 쏘면 그 줄만 잉크가 두 배</b>가 되므로 RIP 이 한쪽을 골라야 한다.
        /// </summary>
        IReadOnlyList<(NozzlePosition Earlier, NozzlePosition Later)> OverlapPairs();
    }
}
