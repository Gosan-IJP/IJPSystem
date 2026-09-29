using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Infrastructure.Diagnostics;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 주기 상태 기록(<see cref="StateRecorder"/>)의 <b>용량을 정하는 규칙</b>을 고정한다.
    ///
    /// <para>여기서 지키려는 것은 기능이 아니라 <b>안 쌓이는 것</b>이다. 불감대가 깨지면 하루
    /// 20MB 가 되고, 365일이면 7GB 다 — 총량 상한에 걸려 정작 필요한 옛 로그가 먼저 지워진다.</para>
    ///
    /// <para>타이머를 돌리지 않는다. 시험이 시간에 기대면 느린 PC 에서 이유 없이 깨진다 —
    /// 대신 판정 함수를 직접 부른다.</para>
    /// </summary>
    // 기록 줄에 RunContext(정적)의 운전 번호가 들어간다 — RunLoggingTests 와 병렬로 돌면
    // 남의 번호가 섞여 들어와 간헐적으로 깨진다. 같은 컬렉션으로 묶어 막는다.
    [Collection("RunContext")]
    public class StateRecorderTests : IDisposable
    {
        private readonly List<string> _made = new();

        public void Dispose()
        {
            StateRecorder.Stop();
            foreach (var f in _made) { try { File.Delete(f); } catch { } }
        }

        private static StateRecorder.Channel Ch(string name, Func<double?> read, double deadband)
            => new(name, read, deadband);

        // 변화가 불감대 안이면 줄을 쓰지 않는다
        [Fact]
        public void WithinDeadband_WritesNothing()
        {
            double v = 10.0;
            var recorder = new StateRecorder.Probe(new[] { Ch("x", () => v, 0.01) });

            Assert.True(recorder.ShouldWrite(DateTime.Now));    // 첫 줄은 언제나 쓴다(기준선)
            recorder.Commit(DateTime.Now);

            v = 10.005;                                          // 불감대(0.01) 안
            Assert.False(recorder.ShouldWrite(DateTime.Now));
        }

        // 불감대를 넘으면 줄을 쓴다
        [Fact]
        public void BeyondDeadband_Writes()
        {
            double v = 10.0;
            var recorder = new StateRecorder.Probe(new[] { Ch("x", () => v, 0.01) });
            recorder.ShouldWrite(DateTime.Now);
            recorder.Commit(DateTime.Now);

            v = 10.02;
            Assert.True(recorder.ShouldWrite(DateTime.Now));
        }

        // 조금씩 흐르는 값도 결국 기록된다
        [Fact]
        public void SlowDrift_EventuallyWrites()
        {
            // ★이것이 이 기록의 존재 이유다 — 추종오차가 몇 주에 걸쳐 커지는 모양.
            //   매 주기마다 기준을 갱신하면(쓰지 않은 값으로도) 0.005 씩 영원히 불감대 안이라
            //   끝내 한 줄도 안 남는다. 기준은 <b>마지막으로 쓴 값</b>이어야 한다.
            double v = 0.0;
            var recorder = new StateRecorder.Probe(new[] { Ch("err", () => v, 0.01) });
            recorder.ShouldWrite(DateTime.Now);
            recorder.Commit(DateTime.Now);

            bool wrote = false;
            for (int i = 0; i < 10; i++)
            {
                v += 0.005;                                      // 한 번에는 불감대 안
                if (recorder.ShouldWrite(DateTime.Now)) { wrote = true; break; }
            }
            Assert.True(wrote, "느린 드리프트가 끝내 기록되지 않았다 — 기준 갱신이 잘못됐다");
        }

        // 값이 안 변해도 하트비트 주기마다 한 줄은 남긴다
        [Fact]
        public void NoChange_StillWritesHeartbeat()
        {
            var recorder = new StateRecorder.Probe(new[] { Ch("x", () => 1.0, 0.01) });
            var t0 = DateTime.Now;
            recorder.ShouldWrite(t0);
            recorder.Commit(t0);

            // 하트비트 직전에는 안 쓴다 — 그래야 밤새 줄이 안 쌓인다.
            Assert.False(recorder.ShouldWrite(t0 + StateRecorder.HeartbeatInterval - TimeSpan.FromSeconds(1)));

            // 지나면 한 줄 — "기록기가 살아 있다" 를 말해야 한다.
            Assert.True(recorder.ShouldWrite(t0 + StateRecorder.HeartbeatInterval));
        }

        // 읽히다 끊긴 것은 변화로 본다
        [Fact]
        public void ValueBecomingUnreadable_IsAChange()
        {
            double? v = 5.0;
            var recorder = new StateRecorder.Probe(new[] { Ch("x", () => v, 1000.0) });  // 불감대를 크게
            recorder.ShouldWrite(DateTime.Now);
            recorder.Commit(DateTime.Now);

            v = null;                                            // 드라이버가 끊겼다
            Assert.True(recorder.ShouldWrite(DateTime.Now), "값이 사라진 것도 사건이다");
        }

        // 못 읽은 칸은 0이 아니라 빈칸이다
        [Fact]
        public void UnreadableValue_IsBlankNotZero()
        {
            var recorder = new StateRecorder.Probe(new[]
            {
                Ch("a", () => (double?)null, 0.01),
                Ch("b", () => 2.5, 0.01),
            });
            recorder.ShouldWrite(DateTime.Now);

            string line = recorder.FormatLine(new DateTime(2026, 9, 25, 13, 5, 0), "");

            // 0 으로 적으면 "축이 원점에 서 있었다" 로 읽힌다 — 못 읽은 것과는 전혀 다른 말이다.
            Assert.Equal("13:05:00.000,,,,2.500", line.TrimEnd('\r', '\n'));
        }

        // 읽다가 예외가 나도 나머지 채널은 기록된다
        [Fact]
        public void ThrowingChannel_DoesNotStopOthers()
        {
            var recorder = new StateRecorder.Probe(new[]
            {
                Ch("boom", () => throw new InvalidOperationException("드라이버 끊김"), 0.01),
                Ch("ok",   () => 7.0, 0.01),
            });

            recorder.ShouldWrite(DateTime.Now);
            string line = recorder.FormatLine(new DateTime(2026, 9, 25, 13, 5, 0), "");

            Assert.EndsWith(",,7.000", line.TrimEnd('\r', '\n'));
        }

        // 머리글이 채널 이름과 순서대로 나온다
        [Fact]
        public void Header_MatchesChannels()
        {
            var recorder = new StateRecorder.Probe(new[]
            {
                Ch("X.pos", () => 0.0, 0.01),
                Ch("X.err", () => 0.0, 0.01),
            });

            Assert.Equal("time,run,note,X.pos,X.err", recorder.Header().TrimEnd('\r', '\n'));
        }
    }
}
