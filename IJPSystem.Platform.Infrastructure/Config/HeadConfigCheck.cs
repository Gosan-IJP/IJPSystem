namespace IJPSystem.Platform.Infrastructure.Config
{
    /// <summary>
    /// 레시피의 <b>[헤드 종류]</b> 와 PCC 설정(.cfg) 의 <c>HeadType</c> 이 같은 헤드를 가리키는지 본다.
    ///
    /// <para><b>왜 봐야 하나</b>: 이 둘은 서로 다른 것을 몰다가 <b>같은 헤드에서 만난다</b>.
    /// 레시피 쪽은 화면·노즐 선택·RIP(배치·피치·칩 이음새)를 정하고, cfg 쪽은 엔진이 실제로
    /// 무는 헤드를 정한다. 어긋나면 <b>어느 쪽도 오류를 내지 않는다</b> — 엔진은 자기 cfg 대로
    /// 멀쩡히 찍고, 화면은 자기 배치대로 멀쩡히 그린다. 그림만 엉뚱하게 나온다.</para>
    ///
    /// <para>S800 cfg 에 S3200 레시피를 물리면 3,200개 자리에 맞춰 만든 패턴이 800노즐 헤드로
    /// 가고, 반대면 800개만 찍히고 나머지 폭이 빈다. 둘 다 "인쇄는 도는데 결과가 이상하다" 로
    /// 나타나서, 로그에 한 줄 없으면 헤드·잉크·정렬부터 뒤지게 된다.</para>
    ///
    /// <para><b>막지는 않는다</b>. 목록에 없는 헤드를 손으로 적는 길이 열려 있어야 하고(후지 등),
    /// cfg 의 <c>HeadType</c> 이 벤더 표기라 우리 이름과 다를 수도 있다. 그래서 <b>말해 주기만</b>
    /// 한다 — 사람이 보고 판단한다.</para>
    /// </summary>
    public static class HeadConfigCheck
    {
        /// <summary>맞춰 본 결과.</summary>
        public enum Verdict
        {
            /// <summary>같은 헤드다.</summary>
            Ok,

            /// <summary>
            /// 레시피에 헤드 종류가 없다 — 옛 레시피다. 검사하지 않는다(경고를 띄우면
            /// 지금 잘 도는 현장 레시피 전부가 빨갛게 된다).
            /// </summary>
            NotChecked,

            /// <summary>cfg 파일이 없다. 이쪽이 더 급하다 — 헤드가 말없이 가상으로 떨어진다.</summary>
            CfgMissing,

            /// <summary>cfg 는 있는데 <c>HeadType</c> 줄이 없다. 맞는지 알 수 없다.</summary>
            CfgSilent,

            /// <summary>서로 다른 헤드를 가리킨다.</summary>
            Mismatch,
        }

        /// <summary>
        /// 순수 비교 — 파일을 읽지 않는다. 읽는 쪽(화면·스냅샷)이 값을 넘겨 준다.
        /// </summary>
        /// <param name="recipeHeadType">레시피의 [헤드 종류]. 비어 있으면 검사하지 않는다.</param>
        /// <param name="cfgHeadType">cfg 의 <c>HeadType</c> 값.</param>
        /// <param name="cfgExists">cfg 파일이 실제로 있는가.</param>
        public static Verdict Compare(string? recipeHeadType, string? cfgHeadType, bool cfgExists)
        {
            if (string.IsNullOrWhiteSpace(recipeHeadType)) return Verdict.NotChecked;
            if (!cfgExists)                                return Verdict.CfgMissing;
            if (string.IsNullOrWhiteSpace(cfgHeadType))    return Verdict.CfgSilent;

            return HeadCatalog.SameHead(recipeHeadType, cfgHeadType)
                 ? Verdict.Ok
                 : Verdict.Mismatch;
        }
    }
}
