using System;
using IJPSystem.Platform.Common.Utilities;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 상세 로그(DEBUG)의 <b>시한</b>을 고정한다.
    ///
    /// <para>이 기능의 위험은 켜는 것이 아니라 <b>켜 둔 채 잊는 것</b>이다 — 폴링 계통 하나만
    /// 켜도 시간당 수 MB 라, 하루면 총량 상한에 걸려 정작 필요한 옛 로그가 먼저 지워진다.
    /// 그래서 "무한히 켤 수 없다" 가 기능의 일부다.</para>
    /// </summary>
    [Collection("VerboseLog")]      // 전역 상태를 만지므로 다른 시험과 겹치지 않게
    public class VerboseLogTests : IDisposable
    {
        public VerboseLogTests()  => LoggerService.DisableVerbose();
        public void Dispose()     => LoggerService.DisableVerbose();

        // 기본값은 꺼짐이다
        [Fact]
        public void Default_IsOff()
        {
            Assert.False(LoggerService.IsVerbose);
            Assert.Null(LoggerService.VerboseUntil);
        }

        // 켜면 켜지고 끄면 꺼진다
        [Fact]
        public void Enable_TurnsOn_Disable_TurnsOff()
        {
            LoggerService.EnableVerbose(TimeSpan.FromMinutes(30));
            Assert.True(LoggerService.IsVerbose);
            Assert.NotNull(LoggerService.VerboseUntil);

            LoggerService.DisableVerbose();
            Assert.False(LoggerService.IsVerbose);
        }

        // 아무리 길게 달라고 해도 상한에서 잘린다
        [Fact]
        public void LongWindow_IsClampedToMax()
        {
            var until = LoggerService.EnableVerbose(TimeSpan.FromDays(7));

            // ★이 시험이 이 기능의 핵심이다 — 하루를 요청해도 두 시간이어야 한다.
            Assert.True(until <= DateTime.Now + LoggerService.MaxVerboseWindow + TimeSpan.FromSeconds(5),
                        $"상한({LoggerService.MaxVerboseWindow.TotalHours}시간)을 넘겨 켜졌다 — {until:yyyy-MM-dd HH:mm}");
        }

        // 시한이 지나면 스스로 꺼진다
        [Fact]
        public void PastWindow_TurnsItselfOff()
        {
            LoggerService.EnableVerbose(TimeSpan.Zero);          // 이미 지난 시한
            Assert.False(LoggerService.IsVerbose);
            Assert.Null(LoggerService.VerboseUntil);
        }

        /// <summary>
        /// 화면 버튼은 <see cref="LoggerService.VerboseUntil"/> 로 글자를, <see cref="LoggerService.IsVerbose"/>
        /// 로 색을 정한다. 둘이 어긋나면 "주황색인데 글자는 상세 로그" 같은 상태가 생긴다.
        /// </summary>
        // 두 속성이 같은 답을 한다
        [Fact]
        public void VerboseUntil_AgreesWithIsVerbose()
        {
            Assert.Equal(LoggerService.IsVerbose, LoggerService.VerboseUntil.HasValue);

            LoggerService.EnableVerbose(TimeSpan.FromMinutes(1));
            Assert.Equal(LoggerService.IsVerbose, LoggerService.VerboseUntil.HasValue);

            LoggerService.DisableVerbose();
            Assert.Equal(LoggerService.IsVerbose, LoggerService.VerboseUntil.HasValue);
        }

        /// <summary>
        /// 만료 판정은 타이머가 아니라 <b>물어볼 때마다 시계를 보는</b> 방식이고, 만료를 처음 본
        /// 호출이 OFF 줄을 남긴다. 그 부수효과 때문에 두 번째부터 답이 달라지면 안 된다 —
        /// 화면 갱신(20초)과 폴링이 각자 물어보기 때문이다.
        /// </summary>
        // 만료 뒤 여러 번 물어도 답이 같다
        [Fact]
        public void RepeatedChecksAfterExpiry_StayOff()
        {
            LoggerService.EnableVerbose(TimeSpan.Zero);

            for (int i = 0; i < 5; i++)
            {
                Assert.False(LoggerService.IsVerbose);
                Assert.Null(LoggerService.VerboseUntil);
            }
        }

        // 꺼져 있으면 메시지를 만들지도 않는다
        [Fact]
        public void WhenOff_MessageIsNotBuilt()
        {
            // 폴링 경로에서 부르는 함수라, 꺼져 있을 때 문자열 조립 비용이 남으면 안 된다.
            int built = 0;
            LoggerService.WriteVerbose(() => { built++; return "x"; });
            Assert.Equal(0, built);

            LoggerService.EnableVerbose(TimeSpan.FromMinutes(1));
            LoggerService.WriteVerbose(() => { built++; return "x"; });
            Assert.Equal(1, built);
        }

        // 메시지를 만들다 예외가 나도 부르는 쪽이 멈추지 않는다
        [Fact]
        public void ThrowingMessage_DoesNotEscape()
        {
            LoggerService.EnableVerbose(TimeSpan.FromMinutes(1));
            LoggerService.WriteVerbose(() => throw new InvalidOperationException("상태를 못 읽음"));
        }
    }
}
