using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Common.Utilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace IJPSystem.Platform.Infrastructure.Diagnostics
{
    /// <summary>
    /// 장비 상태를 <b>주기적으로</b> CSV 한 줄씩 남긴다 — 축 위치·추종오차 같은 연속값.
    ///
    /// <para><b>왜 필요한가</b>: 지금 로그는 <b>사고가 난 순간에만</b> 상태를 찍는다. 그래서
    /// "언제부터 서서히 나빠졌나" 를 못 본다 — 추종오차가 2주에 걸쳐 커졌는지는 고장 난 뒤의
    /// 한 줄로는 알 수 없다. 출하 후에는 그 2주가 이미 지나 있다.</para>
    ///
    /// <para><b>왜 CSV 이고 왜 파일을 따로 두나</b>: 이 줄들이 본 로그에 섞이면 사람이 읽을 수 없다
    /// (하루 수천 줄). 별도 파일이면 표 계산기로 바로 그려 볼 수 있고, 보존도 따로 조일 수 있다.
    /// 로그 정리(<c>LogRetentionService</c>)가 로그 루트의 <c>*.csv</c> 를 이미 대상으로 삼으므로
    /// 총량 상한 관리에는 저절로 들어간다.</para>
    ///
    /// <para><b>용량을 막는 두 가지</b> — 둘 다 없으면 하루 20MB 가 되고 365일이면 7GB 다.
    /// <list type="number">
    ///   <item><b>주기를 길게</b>(기본 10초). 초당 기록은 쓸 수 없다.</item>
    ///   <item><b>변화가 있을 때만</b>. 채널마다 불감대를 두고, 전부 불감대 안이면 쓰지 않는다 —
    ///         장비가 서 있는 밤에는 줄이 거의 안 쌓인다.</item>
    /// </list>
    /// 다만 아무것도 안 쓰면 "기록기가 죽은 것" 과 구별이 안 되므로,
    /// <see cref="HeartbeatInterval"/> 마다 한 줄은 반드시 남긴다.</para>
    ///
    /// <para>판정은 <see cref="Probe"/> 가 하고 이 클래스는 타이머와 파일만 맡는다 —
    /// 용량을 정하는 규칙이라 타이머 없이 시험할 수 있어야 한다.</para>
    /// </summary>
    public static class StateRecorder
    {
        /// <summary>재고 쓰는 주기.</summary>
        public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(10);

        /// <summary>변화가 없어도 이만큼 지나면 한 줄 남긴다 — 기록기가 살아 있다는 표시.</summary>
        public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);

        /// <summary>
        /// 기록할 값 하나.
        /// </summary>
        /// <param name="Name">CSV 머리글에 쓸 이름. 쉼표를 넣지 말 것.</param>
        /// <param name="Read">지금 값. 읽을 수 없으면 null — 그 칸은 비워 둔다(0 으로 적으면 거짓말이 된다).</param>
        /// <param name="Deadband">
        /// 이보다 작게 움직인 것은 "변화 없음" 으로 본다. 0 이면 아주 작은 변화도 기록한다
        /// (불감대 0 인 채널이 하나라도 있으면 매 주기 기록되므로 신중히 둘 것).
        /// </param>
        /// <param name="Format">숫자 표기. 기본은 소수 셋째 자리.</param>
        public sealed record Channel(string Name, Func<double?> Read, double Deadband, string Format = "F3");

        /// <summary>
        /// <b>쓸까 말까</b>를 정하고 줄을 만든다. 파일도 타이머도 모른다 — 그래야 시험할 수 있다.
        /// </summary>
        public sealed class Probe
        {
            private readonly Channel[] _channels;
            private double?[] _lastWritten;
            private double?[] _current;
            private DateTime _lastLineAt = DateTime.MinValue;

            public Probe(IEnumerable<Channel> channels)
            {
                _channels    = (channels ?? throw new ArgumentNullException(nameof(channels))).ToArray();
                _lastWritten = new double?[_channels.Length];
                _current     = new double?[_channels.Length];
            }

            public int ChannelCount => _channels.Length;

            /// <summary>CSV 머리글.</summary>
            public string Header()
            {
                var sb = new StringBuilder("time,run,note");
                foreach (var c in _channels) sb.Append(',').Append(c.Name);
                return sb.ToString();
            }

            /// <summary>
            /// 채널을 읽어 두고 <b>이번 줄을 쓸지</b> 답한다.
            /// 값 하나를 못 읽어도 나머지는 읽는다 — 드라이버가 끊긴 것도 기록거리다.
            /// </summary>
            public bool ShouldWrite(DateTime now)
            {
                var values = new double?[_channels.Length];
                for (int i = 0; i < _channels.Length; i++)
                {
                    try { values[i] = _channels[i].Read(); }
                    catch { values[i] = null; }
                }
                _current = values;

                return HasChanged(values) || now - _lastLineAt >= HeartbeatInterval;
            }

            /// <summary>변화가 있어서 쓰는 줄인가(아니면 하트비트인가).</summary>
            public bool ChangedSinceLastLine => HasChanged(_current);

            /// <summary>방금 읽은 값으로 CSV 한 줄을 만든다.</summary>
            public string FormatLine(DateTime now, string note)
            {
                var sb = new StringBuilder();
                sb.Append(now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
                  .Append(',').Append(RunContext.CurrentId ?? "")
                  .Append(',').Append(note);

                for (int i = 0; i < _current.Length; i++)
                {
                    sb.Append(',');
                    // 못 읽은 칸은 <b>비운다</b>. 0 으로 적으면 "축이 원점에 서 있었다" 로 읽힌다.
                    if (_current[i] is double v)
                        sb.Append(v.ToString(_channels[i].Format, CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }

            /// <summary>
            /// 이 줄을 썼다고 표시한다.
            ///
            /// <para><b>쓴 값만</b> 기준이 된다. 매 주기 기준을 갱신하면 불감대 안의 변화가 조금씩
            /// 쌓여 큰 값이 되어도 끝내 기록되지 않는다 — 느린 드리프트가 바로 그 모양이고,
            /// 이 기록을 만든 이유가 그것이다.</para>
            /// </summary>
            public void Commit(DateTime now)
            {
                _lastWritten = _current;
                _lastLineAt  = now;
            }

            private bool HasChanged(double?[] now)
            {
                for (int i = 0; i < now.Length; i++)
                {
                    double? a = _lastWritten[i], b = now[i];

                    if (a is null && b is null) continue;
                    if (a is null || b is null) return true;      // 읽히다 끊겼거나 그 반대 — 사건이다
                    if (Math.Abs(a.Value - b.Value) > _channels[i].Deadband) return true;
                }
                return false;
            }
        }

        private static readonly object _sync = new();
        private static Timer? _timer;
        private static Probe? _probe;
        private static string _currentDate = "";
        private static string? _currentPath;

        /// <summary>돌고 있는가.</summary>
        public static bool IsRunning { get { lock (_sync) return _timer != null; } }

        /// <summary>기록 중인 파일 경로. 아직 한 줄도 안 썼으면 null.</summary>
        public static string? CurrentPath { get { lock (_sync) return _currentPath; } }

        /// <summary>그 날짜의 파일 경로 — <c>C:\Logs\State-yyyy-MM-dd.csv</c>.</summary>
        public static string PathFor(DateTime day) =>
            Path.Combine(AppConstants.LogFolder, $"State-{day:yyyy-MM-dd}.csv");

        /// <summary>기록을 시작한다. 두 번 불러도 하나만 돈다(채널은 첫 호출 것을 쓴다).</summary>
        public static void Start(IEnumerable<Channel> channels, TimeSpan? period = null)
        {
            if (channels == null) throw new ArgumentNullException(nameof(channels));

            var probe = new Probe(channels);
            if (probe.ChannelCount == 0) return;

            var p = period ?? DefaultPeriod;

            lock (_sync)
            {
                if (_timer != null) return;
                _probe = probe;
                _timer = new Timer(_ => Tick(), null, p, p);
            }

            LoggerService.WriteToFile("INFO",
                $"[STATE] 상태 기록 시작 — {p.TotalSeconds:F0}초 주기 · 채널 {probe.ChannelCount}개 · " +
                $"변화 있을 때만(무변화 {HeartbeatInterval.TotalMinutes:F0}분마다 1줄) · {PathFor(DateTime.Now)}");
        }

        /// <summary>기록을 멈춘다.</summary>
        public static void Stop()
        {
            Timer? t;
            lock (_sync) { t = _timer; _timer = null; _probe = null; }

            if (t == null) return;
            t.Dispose();
            LoggerService.WriteToFile("INFO", "[STATE] 상태 기록 중지");
        }

        /// <summary>한 주기. <b>예외를 밖으로 내보내지 않는다</b> — 기록기가 죽어 장비가 멈추면 안 된다.</summary>
        private static void Tick()
        {
            try
            {
                lock (_sync)
                {
                    var probe = _probe;
                    if (probe == null) return;

                    var now = DateTime.Now;
                    if (!probe.ShouldWrite(now)) return;

                    WriteLine(now, probe);
                    probe.Commit(now);
                }
            }
            catch (Exception ex)
            {
                LoggerService.WriteToFile("WARN", $"[STATE] 기록 실패 — {ExceptionText.Summary(ex)}");
            }
        }

        private static void WriteLine(DateTime now, Probe probe)
        {
            string today = now.ToString("yyyy-MM-dd");
            string path  = PathFor(now);

            if (!Directory.Exists(AppConstants.LogFolder))
                Directory.CreateDirectory(AppConstants.LogFolder);

            // 날이 바뀌면 새 파일이고, 새 파일에는 머리글이 필요하다.
            bool needHeader = _currentDate != today || !File.Exists(path);
            _currentDate = today;
            _currentPath = path;

            var sb = new StringBuilder();
            if (needHeader) sb.AppendLine(probe.Header());
            sb.AppendLine(probe.FormatLine(now, probe.ChangedSinceLastLine ? "" : "hb"));

            File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
        }
    }
}
