using IJPSystem.Platform.Domain.Models.Motion;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 리밋을 화면 좌표로 옮기는 규칙.
    ///
    /// <para>
    /// 리밋의 뜻은 "그 방향으로 더 못 간다"이다. 따라서 <b>(−)리밋이 켜지면 (+)조그로 빠져나올 수
    /// 있어야</b> 한다. 좌표계를 뒤집은 축에서 이 대응이 깨지면, 화면이 탈출 방향을 반대로
    /// 알려주게 되고 작업자는 리밋에 더 처박는다(T축, 2026-08-12).
    /// </para>
    /// </summary>
    public class AxisLimitDisplayTests
    {
        private static AxisDeviceInfo Axis(bool invert, bool swapWiring) => new()
        {
            AxisNo = "T",
            InvertDirection  = invert,
            SwapLimitSensors = swapWiring,
        };

        // 보통 축은 하드웨어 그대로다
        [Fact]
        public void NormalAxis_MatchesHardware()
        {
            Assert.False(Axis(invert: false, swapWiring: false).SwapLimitDisplay);
        }

        // 방향을 뒤집으면 리밋도 따라 뒤집힌다
        [Fact]
        public void ReversedDirection_SwapsLimits()
        {
            // 좌표를 미러링하면 하드웨어 −EL 이 붙은 기구 끝이 화면에서는 (+) 끝이 된다.
            // 이걸 안 뒤집으면 화면의 "(−)리밋"에서 (+)조그가 막힌다 — 탈출 방향이 반대로 보인다.
            Assert.True(Axis(invert: true, swapWiring: false).SwapLimitDisplay);
        }

        // 배선이 반대인 축도 뒤집는다
        [Fact]
        public void ReversedWiring_SwapsLimits()
        {
            Assert.True(Axis(invert: false, swapWiring: true).SwapLimitDisplay);
        }

        // 방향반전과 배선반전이 겹치면 상쇄된다
        [Fact]
        public void ReversedDirectionAndWiring_CancelOut()
        {
            // 두 번 뒤집으면 제자리다. 예전에는 이 조합을 손으로 맞추게 해 뒀는데,
            // 사람이 "방향 뒤집었으니 리밋도 켜자"고 넣으면 오히려 틀리는 구조였다.
            Assert.False(Axis(invert: true, swapWiring: true).SwapLimitDisplay);
        }
    }
}
