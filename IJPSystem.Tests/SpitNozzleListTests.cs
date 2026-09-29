using System.Linq;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 스핏의 <c>DisabledNozzles</c> 길이 한도가 <b>제자리에 있는지</b>.
    ///
    /// <para>노즐 선택은 <b>여집합</b>으로 보낸다 — 쓰지 않을 노즐을 전부 나열한다. 그래서
    /// <b>적게 고를수록 문자열이 길어진다</b>. S800 에서는 길어야 3KB 남짓이라 문제가 없었지만
    /// S3200 은 노즐 몇 개만 고르면 3,192개를 나열해 15KB 가 된다.</para>
    ///
    /// <para>문자열이 조용히 잘리면 잘린 뒤의 노즐은 목록에 없으니 <b>그대로 켜진다</b> —
    /// 몇 개만 쏘려 했는데 전 노즐이 나간다. 화면은 고른 개수를 그대로 말한다.</para>
    ///
    /// <para>여기서 재는 것은 SDK 동작이 아니라 <b>상수의 위치</b>다: 지금까지 실제로 돌던
    /// 경우는 통과시키고, 위험한 경우는 막는 자리에 있는가.</para>
    /// </summary>
    public class SpitNozzleListTests
    {
        /// <summary>production 과 같은 포맷(쉼표 구분). 길이만 보려는 것이다.</summary>
        private static int LengthOf(int firstNozzle, int totalNozzles, int usedCount)
        {
            var disabled = Enumerable.Range(firstNozzle, totalNozzles).Skip(usedCount);
            return string.Join(",", disabled).Length;
        }

        // S800 전 노즐을 끄는 경우 — 지금까지 실제로 돌던 최악이다. 막으면 안 된다.
        [Fact]
        public void S800_WorstCase_IsAllowed()
        {
            int len = LengthOf(1, 800, usedCount: 0);

            Assert.True(len < MeteorSpit.MaxDisabledNozzleChars,
                $"S800 전 노즐({len}자)이 한도 {MeteorSpit.MaxDisabledNozzleChars}자에 걸린다 — " +
                "지금까지 돌던 경우를 막으면 안 된다.");
        }

        // S3200 에서 몇 개만 고르는 경우 — 여기가 위험하다. 반드시 걸려야 한다.
        [Fact]
        public void S3200_SparseSelection_IsBlocked()
        {
            int len = LengthOf(1, 3200, usedCount: 8);

            Assert.True(len > MeteorSpit.MaxDisabledNozzleChars,
                $"S3200 에서 8개만 고르면 {len}자인데 한도 {MeteorSpit.MaxDisabledNozzleChars}자를 " +
                "넘지 않는다 — 조용히 잘릴 위험을 그냥 통과시킨다.");
        }

        // S3200 전 노즐 — 여집합이 비므로 가장 안전하다. 실장 첫 시험을 여기서 시작한다.
        [Fact]
        public void S3200_AllNozzles_ProducesEmptyList()
        {
            Assert.Equal(0, LengthOf(1, 3200, usedCount: 3200));
        }
    }
}
