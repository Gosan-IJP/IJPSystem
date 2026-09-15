using System.Linq;
using IJPSystem.Platform.Infrastructure.Devices.DropWatcher;
using IJPSystem.Platform.Infrastructure.Print.Meteor;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 가상 헤드 상태.
    ///
    /// <para>여기서 지키려는 것은 값의 정확함이 아니라 <b>가짜라는 표시가 절대 빠지지 않는 것</b>이다.
    /// 표시가 빠지면 화면만 보고 실물이 붙었다고 믿게 된다.</para>
    /// </summary>
    public class VirtualMeteorStatusTests
    {
        // 언제나 가상이라고 표시한다
        [Fact]
        public void AlwaysReportsVirtual()
        {
            var v = new VirtualMeteorStatusMonitor();

            foreach (string s in v.Scenarios)
            {
                v.Scenario = s;
                Assert.True(v.Poll().IsSimulated, $"[{s}] 에서 표시가 빠졌다");
            }
        }

        // 설명에도 가상이라고 적는다
        [Fact]
        public void DescriptionMentionsVirtual()
        {
            // 상태바 툴팁에 그대로 나가는 문자열이다.
            var v = new VirtualMeteorStatusMonitor();

            Assert.Contains("가상", v.Poll().Detail);
        }

        // 상황 넷을 고를 수 있다
        [Fact]
        public void OffersFourScenarios()
            => Assert.Equal(4, new VirtualMeteorStatusMonitor().Scenarios.Count);

        // 모르는 상황은 정상으로 되돌린다
        [Fact]
        public void UnknownScenario_FallsBackToNormal()
        {
            var v = new VirtualMeteorStatusMonitor { Scenario = "없는상황" };

            Assert.Equal(VirtualMeteorStatusMonitor.Normal, v.Scenario);
        }

        // 카운터가 폴링마다 움직인다
        [Fact]
        public void CountersAdvancePerPoll()
        {
            // 값이 멈춰 있으면 화면이 갱신되는지 여전히 알 수 없다.
            var v = new VirtualMeteorStatusMonitor();

            int first = v.Poll().Pccs[0].EncoderCount;
            int later = v.Poll().Pccs[0].EncoderCount;

            Assert.True(later > first, "인코더가 늘지 않는다");
        }

        // 정상에서는 폴트가 없다
        [Fact]
        public void NormalScenario_HasNoFaults()
        {
            var s = new VirtualMeteorStatusMonitor { Scenario = VirtualMeteorStatusMonitor.Normal }.Poll();

            Assert.True(s.Connected);
            Assert.All(s.Pccs, p => Assert.False(p.HasFault));
            Assert.All(s.Pccs, p => Assert.False(p.DataTransferError));
        }

        // 폴트 상황은 풀어 쓸 수 있는 값을 준다
        [Fact]
        public void FaultScenario_ReturnsDecodableValue()
        {
            // 화면이 숫자를 글로 바꿔 보여 주는 경로까지 확인하려는 것이다.
            var s = new VirtualMeteorStatusMonitor { Scenario = VirtualMeteorStatusMonitor.Fault }.Poll();
            var pcc = Assert.Single(s.Pccs);

            Assert.True(pcc.HasFault);
            Assert.NotEmpty(PccFaultDecoder.Decode(pcc.FaultRegister));
            Assert.Contains(s.Hdcs, h => h.State.Contains("FAULT"));
        }

        // 전송오류 상황은 그 비트만 켠다
        [Fact]
        public void TransferErrorScenario_SetsOnlyThatBit()
        {
            var s = new VirtualMeteorStatusMonitor { Scenario = VirtualMeteorStatusMonitor.TransferError }.Poll();
            var pcc = Assert.Single(s.Pccs);

            Assert.True(pcc.DataTransferError);
            Assert.False(pcc.HasFault);
        }

        // 미부착 상황은 주소가 없다
        [Fact]
        public void NotAttachedScenario_HasNoAddress()
        {
            // DHCP 로 주소를 못 받았을 때 화면이 어떻게 보이는지 확인하는 용도다.
            var s = new VirtualMeteorStatusMonitor { Scenario = VirtualMeteorStatusMonitor.NotAttached }.Poll();

            Assert.False(s.Connected);
            Assert.Equal(0, s.PccsAttached);
            Assert.Empty(s.PccsPresent);
            Assert.Empty(s.Pccs);
            Assert.Empty(s.Hdcs);
        }

        // 헤드 선택을 확인할 만큼 준다
        [Fact]
        public void ProvidesEnoughHeadsForSelection()
        {
            // 헤드가 하나뿐이면 HDC 선택 콤보가 동작하는지 확인할 수 없다.
            var s = new VirtualMeteorStatusMonitor().Poll();

            Assert.True(s.Hdcs.Count >= 2);
            Assert.All(s.Hdcs, h => Assert.Equal(1, h.PccNumber));
        }

        // 실물은 고를 상황이 없다
        [Fact]
        public void RealDevice_HasNoScenarios()
        {
            // 실물 화면에 상황 콤보가 뜨면 값이 조작 가능한 것처럼 보인다.
            using var real = new MeteorStatusMonitor();

            Assert.Empty(real.Scenarios);
        }
    }
}
