using System.Linq;
using IJPSystem.Platform.Domain.Models.Motion;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 모터 속도·가감속 상한. 자리수를 하나 더 친 값(200 → 2000)이 그대로 드라이브로 나가던 자리라,
    /// "어디까지 통과시키는가"를 여기서 고정한다. 값을 깎지 않고 막는 것도 규칙이다 —
    /// 친 값과 실제 값이 다르면 그 뒤의 판단이 전부 틀어진다.
    /// </summary>
    public class SpeedLimitTests
    {
        private static AxisDeviceInfo Axis(SpeedLimitConfig? limit = null, double move = 100,
                                           double jog = 50, double print = 200, double accel = 1000)
            => new()
            {
                AxisNo = "X",
                Name = "X",
                SpeedLimit = limit,
                MotionConfig = new MotionDetailConfig
                {
                    Move     = new Profile { Velocity = move,  Acceleration = accel, Deceleration = accel },
                    Jog      = new Profile { Velocity = jog,   Acceleration = accel, Deceleration = accel },
                    Printing = new Profile { Velocity = print, Acceleration = accel, Deceleration = accel },
                },
            };

        // 설정이 없는 축에 쓰는 기본 상한. 예전에는 레시피 저장 검사에 박혀 있던 값을 그대로
        // 옮겨 느슨했고(조그 5000 · 인쇄 5000 · 가감속 50000), 2026-09-21 에 실제 장비가 쓰는
        // 범위로 조였다. MotorConfig.json 에 SpeedLimit 을 안 넣은 현장은 이 숫자에 걸리므로,
        // 값이 바뀌면 조용히 넘어가지 말고 여기서 드러나야 한다.
        [Fact]
        public void NoConfig_UsesFallbackLimits()
        {
            var axis = Axis(move: 2000, jog: 1000, print: 500, accel: 2000);
            Assert.Empty(SpeedLimitCheck.Find(new[] { axis }));

            axis.MotionConfig.Move.Velocity = 2000.1;
            Assert.Single(SpeedLimitCheck.Find(new[] { axis }));
        }

        // 축별 설정이 있으면 그 값이 기본값을 이긴다
        [Fact]
        public void AxisConfig_OverridesFallback()
        {
            var axis = Axis(new SpeedLimitConfig { MaxVelocity = 150 }, move: 200);
            var bad = SpeedLimitCheck.Find(new[] { axis });

            var v = Assert.Single(bad, b => b.Kind == MotionProfileKind.Move);
            Assert.Equal(150, v.Max);
            Assert.Equal(200, v.Value);
            Assert.Equal("속도", v.Field);
        }

        // 조그·인쇄 속도는 따로 잡을 수 있고, 없으면 MaxVelocity 를 따른다
        [Theory]
        [InlineData(MotionProfileKind.Jog,      80.0,  80.0)]
        [InlineData(MotionProfileKind.Printing, 300.0, 300.0)]
        [InlineData(MotionProfileKind.Move,     0.0,   150.0)]   // 따로 안 잡으면 MaxVelocity
        public void JogAndPrintLimits_FallBackToMaxVelocity(MotionProfileKind kind, double special, double expected)
        {
            var limit = new SpeedLimitConfig { MaxVelocity = 150 };
            if (kind == MotionProfileKind.Jog)      limit.MaxJogVelocity   = special;
            if (kind == MotionProfileKind.Printing) limit.MaxPrintVelocity = special;

            Assert.Equal(expected, limit.MaxVelocityOf(kind));
        }

        // 가감속에도 상한이 있다 — 예전에는 Move·조그 가감속이 검사에서 통째로 빠져 있었다
        [Fact]
        public void AccelAndDecel_AreChecked()
        {
            var axis = Axis(new SpeedLimitConfig { MaxAcceleration = 500 }, accel: 900);
            var bad = SpeedLimitCheck.Find(new[] { axis });

            Assert.Equal(6, bad.Count);                                  // 세 프로파일 × (가속도·감속도)
            Assert.All(bad, b => Assert.Contains("속도", b.Field));
            Assert.Contains(bad, b => b.Kind == MotionProfileKind.Move && b.Field == "가속도");
            Assert.Contains(bad, b => b.Kind == MotionProfileKind.Jog  && b.Field == "감속도");
        }

        // 미설정(0)은 막지 않는다 — MotionProfileGuard 가 안전 최소값으로 채운다. 음수는 방향이 뒤집힌다
        [Theory]
        [InlineData(0.0, false)]
        [InlineData(-1.0, true)]
        public void ZeroIsAllowed_NegativeIsNot(double velocity, bool violation)
        {
            var axis = Axis(move: velocity);
            Assert.Equal(violation, SpeedLimitCheck.Find(new[] { axis })
                                                   .Any(b => b.Kind == MotionProfileKind.Move && b.Field == "속도"));
        }

        // 명령 직전 검사 — 조그 배율을 곱한 뒤의 속도를 그대로 넘겨 받는다
        [Fact]
        public void SingleProfileCheck_UsesGivenProfile()
        {
            var axis = Axis(new SpeedLimitConfig { MaxJogVelocity = 100 });
            var scaled = new Profile { Velocity = 120, Acceleration = 10, Deceleration = 10 };

            var bad = SpeedLimitCheck.Find(axis, MotionProfileKind.Jog, scaled);
            Assert.Single(bad);
            Assert.Equal(120, bad[0].Value);
            Assert.Empty(SpeedLimitCheck.Find(axis, MotionProfileKind.Jog,
                                              new Profile { Velocity = 100, Acceleration = 10, Deceleration = 10 }));
        }

        // 안내문은 어느 축의 무슨 값인지 말하고, 길면 건수로 접는다
        [Fact]
        public void Message_NamesAxisAndFolds()
        {
            var axis = Axis(new SpeedLimitConfig { MaxVelocity = 10, MaxAcceleration = 10 }, move: 99);
            var bad = SpeedLimitCheck.Find(new[] { axis });

            string ko = SpeedLimitCheck.Message(bad, english: false, maxLines: 2);
            Assert.Contains("X · 이동 속도 = 99", ko);
            Assert.Contains($"외 {bad.Count - 2}건", ko);
            Assert.Contains("MotorConfig.json", ko);

            string en = SpeedLimitCheck.Message(bad, english: true, maxLines: 2);
            Assert.Contains("Move velocity = 99", en);
            Assert.Contains("allowed 0~10", en);
        }
    }
}
