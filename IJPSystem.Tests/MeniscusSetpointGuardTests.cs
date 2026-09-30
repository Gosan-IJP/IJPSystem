using IJPSystem.Platform.Infrastructure.Devices.Meniscus;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// SV 로 <b>무엇을 내보내도 되는가</b>를 고정한다.
    ///
    /// <para>여기서 지키는 것은 기능이 아니라 <b>사고 방지</b>다. 메니스커스 압력 스케일이 아직
    /// 확정되지 않았다(제조사 매뉴얼은 1Pa/LSB, 11호기 실측 기록은 0.1Pa/LSB). 어느 쪽이 맞든
    /// 장비가 받는 것은 raw 뿐이고, 최악의 해석에서 raw 는 곧 Pa 다 — 화면에 통상값 1,600Pa 를
    /// 넣으면 raw 16000, 즉 16kPa 음압이 걸릴 수 있다. 과도한 음압은 잉크 충전부터 다시 해야 한다.</para>
    ///
    /// <para>장비 없이 시험할 수 있어야 하므로 판정은 통신에서 떼어 두었다
    /// (<see cref="DmdConfig.TryMakeSetpointRaw"/>).</para>
    /// </summary>
    public class MeniscusSetpointGuardTests
    {
        // 현장 값과 같은 조건 — 스케일 0.0001(0.1Pa/LSB), 상한 raw 3000.
        private static DmdConfig Cfg() => new() { PressureScale = 0.0001, MaxSetpointRaw = 3000 };

        // 상한 안쪽은 그대로 나간다
        [Fact]
        public void WithinLimit_PassesThrough()
        {
            Assert.True(Cfg().TryMakeSetpointRaw(0.2, out ushort raw, out string? why));   // 200Pa
            Assert.Equal(2000, raw);
            Assert.Null(why);
        }

        // 통상값이 상한에 걸린다 — 이것이 이 가드의 존재 이유다
        [Fact]
        public void TypicalMeniscus_IsBlockedWhileScaleIsUnresolved()
        {
            // 1,600Pa 는 메니스커스 통상값인데, 지금 스케일로는 raw 16000 이 나간다.
            // 매뉴얼(1Pa/LSB)이 맞으면 그것은 16,000Pa 다.
            Assert.False(Cfg().TryMakeSetpointRaw(1.6, out ushort raw, out string? why));
            Assert.Equal(0, raw);                       // 막혔으면 값을 주지 않는다
            Assert.Contains("16000", why);              // 무엇이 나갈 뻔했는지
            Assert.Contains("3000", why);               // 상한이 얼마인지
        }

        /// <summary>음수를 <c>ushort</c> 로 캐스팅하면 감긴다 — -1,600Pa 가 raw 49936(거의 최대 음압)이 된다.</summary>
        // 음수는 막는다
        [Fact]
        public void NegativeSetpoint_IsBlockedNotWrapped()
        {
            Assert.False(Cfg().TryMakeSetpointRaw(-1.6, out ushort raw, out string? why));
            Assert.Equal(0, raw);
            Assert.Contains("음수", why);
        }

        // 레지스터 범위를 넘으면 막는다(상한이 없어도)
        [Fact]
        public void BeyondRegisterRange_IsBlockedEvenWithoutLimit()
        {
            var cfg = Cfg();
            cfg.MaxSetpointRaw = 0;                     // 상한 해제
            Assert.False(cfg.TryMakeSetpointRaw(10.0, out _, out string? why));   // 10kPa → raw 100000
            Assert.Contains("65535", why);
        }

        // 상한 0 은 "제한하지 않는다" 는 뜻이다
        [Fact]
        public void ZeroLimit_MeansNoLimit()
        {
            var cfg = Cfg();
            cfg.MaxSetpointRaw = 0;
            Assert.True(cfg.TryMakeSetpointRaw(1.6, out ushort raw, out _));
            Assert.Equal(16000, raw);
        }

        // 0 은 보낼 수 있다 — 압력 해제가 막히면 안 된다
        [Fact]
        public void ZeroSetpoint_IsAllowed()
        {
            Assert.True(Cfg().TryMakeSetpointRaw(0.0, out ushort raw, out _));
            Assert.Equal(0, raw);
        }

        // 스케일이 미확정인 동안에는 두 해석을 같이 적는다
        [Fact]
        public void DescribeRaw_ShowsBothReadingsWhileScaleIsUnresolved()
        {
            string s = Cfg().DescribeRaw(1600);
            Assert.Contains("1600", s);      // 매뉴얼 해석 1Pa/LSB
            Assert.Contains("160", s);       // 현재 스케일 해석 0.1Pa/LSB
        }

        /// <summary>확정되면 한 번만 적어야 한다 — 같은 값을 두 번 적으면 읽는 사람이 다시 의심한다.</summary>
        // 스케일이 확정되면 한 해석만 적는다
        [Fact]
        public void DescribeRaw_CollapsesOnceScaleAgrees()
        {
            var cfg = Cfg();
            cfg.PressureScale = 0.001;                  // 매뉴얼대로 1Pa/LSB
            Assert.Equal("raw 1600 = 1600Pa", cfg.DescribeRaw(1600));
        }
    }

    /// <summary>
    /// 자가진단이 내는 <b>판정 한 줄</b>을 고정한다. 현장에서 실제로 읽히는 문장은 이것뿐이고,
    /// 갈래를 잘못 짚으면 지워진 가설을 또 뒤지게 된다(2026-09-21 에 그 오진으로 하루를 썼다).
    /// </summary>
    public class MeniscusVerdictTests
    {
        // 작은 SV 에서 RUN 이 걸리면 원인은 값의 크기 = 스케일이다
        [Fact]
        public void RunEngagesAtSmallSetpoint_PointsAtScale()
        {
            string v = MeniscusStateMachine.Verdict(ran: true, alarm: false, writeVerified: true);
            Assert.Contains("스케일", v);
        }

        // 에러가 섰으면 통신이 아니라 압력을 못 만든 것이다
        [Fact]
        public void DeviceAlarm_PointsAtVacuumSource()
        {
            string v = MeniscusStateMachine.Verdict(ran: false, alarm: true, writeVerified: true);
            Assert.Contains("진공원", v);
            Assert.DoesNotContain("스케일", v);       // 값 얘기로 새면 안 된다
        }

        /// <summary>아무 주소나 받는 장비에서는 FC06 응답이 증거가 못 된다 — 주소부터 다시 봐야 한다.</summary>
        // 쓰기 응답을 못 믿는 장비면 주소를 먼저 의심한다
        [Fact]
        public void WriteNotVerified_PointsAtAddress()
        {
            string v = MeniscusStateMachine.Verdict(ran: false, alarm: false, writeVerified: false);
            Assert.Contains("주소", v);
        }

        // 값도 주소도 아니면 장비 조건이다
        [Fact]
        public void NoRunNoAlarmWithVerifiedWrites_PointsAtDeviceConditions()
        {
            string v = MeniscusStateMachine.Verdict(ran: false, alarm: false, writeVerified: true);
            Assert.Contains("인터록", v);
            // ★매뉴얼상 Modbus 맵은 네 개뿐이다 — "못 찾은 원격 허가 레지스터" 를 또 뒤지지 않도록
            //   판정문이 그 갈래를 명시적으로 닫아야 한다.
            Assert.Contains("네 개뿐", v);
        }
    }
}
