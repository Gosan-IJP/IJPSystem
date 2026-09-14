using IJPSystem.Platform.Domain.Models.Motion;
using System.Collections.Generic;

namespace IJPSystem.Platform.Application.Motion
{
    /// <summary>
    /// <b>적용된(APPLY)</b> 레시피의 좌표·속도. 자동 운전은 편집 중인 값이 아니라 이것만 본다.
    ///
    /// <para>편집 중인 레시피는 저장해도 여기 반영되지 않는다 — 적용해야 시퀀스에 들어간다.
    /// HMI 에서는 RecipeViewModel 이 스냅샷을 들고 이 인터페이스를 구현한다.</para>
    /// </summary>
    public interface IActiveRecipeSource
    {
        /// <summary>포인트의 사용 축 좌표(축 이름 → 값). 포인트가 없으면 null.</summary>
        IReadOnlyDictionary<string, double>? GetActivePoint(string pointName);

        /// <summary>축의 모션 프로파일. 레시피에 그 축이 없으면 null(축 설정값을 쓴다).</summary>
        MotionDetailConfig? GetActiveMotionConfig(string axisNo);
    }
}
