using System;
using System.Linq;
using IJPSystem.Platform.Domain.Models.Printing;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 헤드 전압 보정 셈. 하드웨어가 없어도 여기서 다 잡힌다 —
    /// 배율을 잘못 계산하면 헤드에 과전압이 걸리므로 경계값을 특히 본다.
    /// </summary>
    public class HeadVoltageScaleTests
    {
        // 보정률은 파형배율로 바뀐다
        [Theory]
        [InlineData(  0.0, 1.00)]
        [InlineData( 25.0, 1.25)]
        [InlineData(-25.0, 0.75)]
        [InlineData( 10.0, 1.10)]
        public void Percent_ConvertsToWaveformScale(double percent, double expected)
            => Assert.Equal(expected, HeadVoltageScale.ToCoefficient(percent), 6);

        // 화면 범위 밖은 잘린다
        [Theory]
        [InlineData( 500.0,  25.0)]
        [InlineData(-500.0, -25.0)]
        public void OutOfScreenRange_IsClamped(double percent, double expected)
            => Assert.Equal(expected, HeadVoltageScale.ClampPercent(percent), 6);

        // 배율은 메테오 허용범위를 벗어나지 않는다
        [Fact]
        public void Scale_StaysInMeteorRange()
        {
            // 화면 범위를 나중에 넓혀도 헤드로는 [0.5, 1.5] 밖이 넘어가지 않아야 한다.
            foreach (double p in new[] { -1000.0, -25.0, 0.0, 25.0, 1000.0 })
            {
                double c = HeadVoltageScale.ToCoefficient(p);
                Assert.InRange(c, HeadVoltageScale.MinCoefficient, HeadVoltageScale.MaxCoefficient);
            }
        }

        // 램프는 목표에서 정확히 끝난다
        [Fact]
        public void Ramp_EndsExactlyAtTarget()
        {
            var path = HeadVoltageScale.Ramp(0, 12, 5);
            Assert.Equal(new[] { 5.0, 10.0, 12.0 }, path);
        }

        // 램프는 내려갈 때도 목표를 지나치지 않는다
        [Fact]
        public void RampDown_DoesNotOvershoot()
        {
            var path = HeadVoltageScale.Ramp(10, -10, 6);
            Assert.Equal(-10.0, path[^1], 6);
            Assert.All(path, v => Assert.InRange(v, -10.0, 10.0));
        }

        // 걸음이 0이면 한번에 간다
        [Fact]
        public void ZeroStep_JumpsDirectly()
            => Assert.Equal(new[] { 20.0 }, HeadVoltageScale.Ramp(0, 20, 0));

        // 같은 값이면 한 걸음만 낸다
        [Fact]
        public void SameValue_YieldsSingleStep()
            => Assert.Equal(new[] { 7.0 }, HeadVoltageScale.Ramp(7, 7, 5));

        // 램프 중간값도 범위 안이다
        [Fact]
        public void RampIntermediateValues_InRange()
        {
            // 시작점이 범위 밖이어도 첫 걸음부터 안쪽이어야 한다.
            var path = HeadVoltageScale.Ramp(999, -999, 7);
            Assert.All(path, v => Assert.InRange(v, HeadVoltageScale.MinPercent, HeadVoltageScale.MaxPercent));
        }
    }

    /// <summary>가상 경로 — 값을 기억만 하고 보내지 않는다.</summary>
    public class VirtualHeadVoltageTests
    {
        // 가상은 항상 걸 수 있고 값을 기억한다
        [Fact]
        public void Virtual_AlwaysAppliesAndRemembers()
        {
            var v = new Platform.Infrastructure.Devices.PrintHead.VirtualHeadVoltage();
            Assert.True(v.IsAvailable);
            Assert.Null(v.NotReadyReason);

            v.Apply(12.5);
            Assert.Equal(12.5, v.AppliedPercent, 6);
        }

        // 가상도 범위 밖은 잘린다
        [Fact]
        public void Virtual_ClampsOutOfRange()
        {
            var v = new Platform.Infrastructure.Devices.PrintHead.VirtualHeadVoltage();
            v.Apply(80);
            Assert.Equal(25.0, v.AppliedPercent, 6);
        }
    }

    /// <summary>실물 경로 — 헤드가 없으면 조용히 넘어가지 않고 이유를 말한다.</summary>
    public class MeteorHeadVoltageTests
    {
        // 헤드가 설정되지 않았으면 걸 수 없다
        [Fact]
        public void NoHeadConfigured_CannotApply()
        {
            var hv = new Platform.Infrastructure.Devices.PrintHead.MeteorHeadVoltage(status: null);
            Assert.False(hv.IsAvailable);
            Assert.NotNull(hv.NotReadyReason);
        }

        // 못 걸면 던진다 조용히 넘어가지 않는다
        [Fact]
        public void ApplyFailure_ThrowsInsteadOfSilent()
        {
            var hv = new Platform.Infrastructure.Devices.PrintHead.MeteorHeadVoltage(status: null);
            var ex = Assert.Throws<InvalidOperationException>(() => hv.Apply(10));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            Assert.Equal(0.0, hv.AppliedPercent);   // 실패했으면 걸린 것으로 남지 않는다
        }
    }
}
