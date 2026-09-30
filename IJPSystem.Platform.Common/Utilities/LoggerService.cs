using IJPSystem.Platform.Common.Constants;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace IJPSystem.Platform.Common.Utilities
{
    /// <summary>
    /// 로그를 물리적 파일(.txt)로 기록하는 서비스.
    ///
    /// 파일은 날짜별(<c>yyyy-MM-dd.txt</c>)이며, 한 파일이 <see cref="MaxFileBytes"/> 를 넘으면
    /// <c>yyyy-MM-dd_1.txt</c>, <c>_2</c> … 로 이어 쓴다(무한히 커지는 단일 파일 방지).
    /// 오래된 파일 삭제는 <see cref="LogRetentionService"/> 가 기동 시 1회 수행한다.
    /// </summary>
    public static class LoggerService
    {
        private static readonly string LogDirectory = AppConstants.LogFolder;

        /// <summary>한 로그 파일의 상한. 넘으면 다음 파트로 넘어간다.</summary>
        public const long MaxFileBytes = 50L * 1024 * 1024;   // 50MB

        // 여러 스레드(시퀀스/폴링/UI)가 동시에 기록한다. 예전엔 잠금이 없어 동시 쓰기 시
        // IOException 이 catch 로 삼켜지며 로그가 조용히 유실될 수 있었다.
        private static readonly object _sync = new();
        private static string? _currentPath;
        private static string  _currentDate = "";
        private static long    _currentSize;

        // ── 상세 로그(DEBUG) ──────────────────────────────────────────────────
        //
        // 재현 안 되는 문제에 "이번엔 상세로 켜고 한 번 더 돌려 주세요" 가 가능해야 한다.
        // 다만 <b>켜 둔 채 잊는 것</b>이 진짜 위험이다 — 폴링 계통을 하나만 켜도 시간당 수 MB 라,
        // 하루면 총량 상한에 걸려 <b>정작 필요한 옛 로그가 먼저 지워진다</b>.
        // 그래서 켤 때 <b>반드시 시한을 받고</b>, 지나면 스스로 INFO 로 돌아온다.

        /// <summary>한 번에 켜 둘 수 있는 최대 시간. 이보다 길게 달라고 해도 여기서 자른다.</summary>
        public static readonly TimeSpan MaxVerboseWindow = TimeSpan.FromHours(2);

        private static DateTime _verboseUntil = DateTime.MinValue;

        // 시한이 지나 스스로 꺼진 것을 <b>한 번만</b> 적기 위한 표시.
        // 안 적으면 로그를 읽는 사람이 "여기서 상세가 뚝 끊겼는데 사람이 끈 건가, 시간이 된 건가"
        // 를 가릴 수 없다 — 켠 기록만 있고 끈 기록이 없는 로그가 된다.
        private static bool _verboseOnRecorded;

        /// <summary>지금 DEBUG 줄을 파일에 쓰는가.</summary>
        /// <remarks>
        /// ★읽기만 하는 속성이 아니다 — <b>시한 만료를 처음 발견한 호출</b>이 OFF 한 줄을 남긴다.
        /// 끄는 타이머를 따로 두지 않기 때문에(앱이 멈춰 있어도 시각만 지나면 꺼져야 한다),
        /// "꺼졌다" 를 알아챌 수 있는 자리가 여기뿐이다. 파일 쓰기는 락 밖에서 한 번만 한다.
        /// </remarks>
        public static bool IsVerbose
        {
            get
            {
                bool justExpired;
                lock (_sync)
                {
                    if (DateTime.Now < _verboseUntil) return true;
                    justExpired = _verboseOnRecorded;
                    _verboseOnRecorded = false;
                }
                if (justExpired)
                    WriteToFile("INFO", "[LOG] 상세 로그 OFF — 시한이 지나 스스로 꺼졌습니다.");
                return false;
            }
        }

        /// <summary>상세 로그가 꺼지는 시각. 꺼져 있으면 null.</summary>
        public static DateTime? VerboseUntil
        {
            get
            {
                // IsVerbose 를 거쳐야 만료 기록이 남는다 — 화면만 열어 둬도 OFF 줄이 찍히게.
                if (!IsVerbose) return null;
                lock (_sync) return _verboseUntil;
            }
        }

        /// <summary>
        /// 상세 로그를 <paramref name="window"/> 동안 켠다. 시한은 <see cref="MaxVerboseWindow"/> 로 잘린다.
        /// 켜고 끄는 사실 자체를 남긴다 — 나중에 로그를 읽는 사람이 "왜 이 구간만 촘촘한가" 를 안다.
        /// </summary>
        public static DateTime EnableVerbose(TimeSpan window, string? who = null)
        {
            if (window > MaxVerboseWindow) window = MaxVerboseWindow;
            if (window < TimeSpan.Zero)    window = TimeSpan.Zero;

            DateTime until;
            lock (_sync)
            {
                _verboseUntil = DateTime.Now + window;
                until = _verboseUntil;
                _verboseOnRecorded = window > TimeSpan.Zero;   // 이 켜짐에 대응하는 OFF 를 한 번 적는다
            }

            WriteToFile("INFO", $"[LOG] 상세 로그 ON — {until:HH:mm:ss} 까지 " +
                                $"({window.TotalMinutes:F0}분){(who == null ? "" : $" · {who}")}. " +
                                "시한이 지나면 스스로 꺼집니다.");
            return until;
        }

        /// <summary>상세 로그를 지금 끈다.</summary>
        public static void DisableVerbose(string? who = null)
        {
            bool wasOn;
            lock (_sync)
            {
                wasOn = DateTime.Now < _verboseUntil;
                _verboseUntil = DateTime.MinValue;
                _verboseOnRecorded = false;   // 사람이 껐다 — 만료 줄까지 두 번 적지 않는다
            }

            if (wasOn) WriteToFile("INFO", $"[LOG] 상세 로그 OFF{(who == null ? "" : $" · {who}")}");
        }

        /// <summary>
        /// 상세 로그가 켜져 있을 때만 남긴다. <b>메시지를 지연 생성</b>한다 —
        /// 꺼져 있을 때 문자열을 만들면 폴링 경로에서 그 비용만 남는다.
        /// </summary>
        public static void WriteVerbose(Func<string> message)
        {
            if (!IsVerbose) return;

            try { WriteToFile("DEBUG", message()); }
            catch { /* 메시지를 만들다 난 예외로 폴링이 멈추면 안 된다 */ }
        }

        public static void WriteToFile(string level, string message)
        {
            try
            {
                lock (_sync)
                {
                    if (!Directory.Exists(LogDirectory))
                        Directory.CreateDirectory(LogDirectory);

                    string today = DateTime.Now.ToString("yyyy-MM-dd");
                    if (_currentPath == null || _currentDate != today)
                    {
                        _currentDate = today;
                        _currentPath = ResolveLatestPart(today);
                        _currentSize = File.Exists(_currentPath) ? new FileInfo(_currentPath).Length : 0;
                    }

                    // 운전 중이면 줄 끝에 운전 번호를 붙인다 — 드라이버처럼 이 함수를 직접 부르는
                    // 곳까지 한 번에 묶이도록 여기서 붙인다(RunContext 설명 참고).
                    string logLine = $"[{DateTime.Now.ToTimeStampMs()}] [{level}] {message}{RunContext.Suffix}" + Environment.NewLine;
                    long bytes = Encoding.UTF8.GetByteCount(logLine);

                    if (_currentSize + bytes > MaxFileBytes)
                    {
                        _currentPath = NextPart(today);
                        _currentSize = 0;
                    }

                    File.AppendAllText(_currentPath!, logLine);
                    _currentSize += bytes;
                }
            }
            catch { /* 파일 기록 실패 시 무시 — 로깅이 기능을 막으면 안 된다 */ }
        }

        /// <summary>
        /// 예외를 스택까지 파일에만 남긴다. 화면·DB 에는 부르는 쪽이 <see cref="ExceptionText.Summary"/> 한 줄을 쓴다.
        /// </summary>
        /// <param name="context">어디서 났나 — 예: <c>"[SEQ] AutoPrint step 7 Step_Print_Scan 실패"</c>.</param>
        /// <remarks>
        /// <b>같은 예외는 한 번만 쓴다.</b> 단계에서 난 예외는 SequenceStepLogger 가 쓰고 다시 던지는데,
        /// 받는 쪽(자동 인쇄 루프)도 단계 밖 예외를 놓치지 않으려고 이 함수를 부른다 — 표시를
        /// 예외 객체에 달아 두 번째부터는 건너뛴다. 스택이 두 번 찍히면 로그가 길어져 오히려 안 읽힌다.
        /// </remarks>
        public static void WriteException(string context, Exception ex)
        {
            try
            {
                if (ex.Data.Contains(LoggedMark)) return;
                ex.Data[LoggedMark] = true;
            }
            catch { /* Data 를 못 쓰는 예외 — 중복될 수는 있어도 기록은 남긴다 */ }

            WriteToFile("ERROR", $"{context} — {ExceptionText.Detail(ex)}");
        }

        private const string LoggedMark = "IJP.ExceptionLogged";

        private static string PartPath(string date, int index) =>
            Path.Combine(LogDirectory, index == 0 ? $"{date}.txt" : $"{date}_{index}.txt");

        /// <summary>그 날짜의 마지막 파트(이어쓸 파일)를 찾는다. 재기동 시 처음부터 덮어쓰지 않기 위함.</summary>
        private static string ResolveLatestPart(string date)
        {
            int last = 0;
            for (int i = 1; i < 10_000; i++)
            {
                if (!File.Exists(PartPath(date, i))) break;
                last = i;
            }
            return PartPath(date, last);
        }

        private static string NextPart(string date)
        {
            int i = 1;
            while (File.Exists(PartPath(date, i))) i++;
            return PartPath(date, i);
        }
    }
}
