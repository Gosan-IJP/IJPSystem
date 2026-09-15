using System.Diagnostics;
using IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;

// LogReport — 앱 로그(txt)를 HTML 리포트 한 장으로. 분석 코드는 HMI 의 [리포트] 버튼과 같은 것을 링크한다
// (IJPSystem.Platform.Infrastructure/Diagnostics/LogReport).
//
//   LogReport C:\Logs                        폴더의 가장 최근 날짜 1일
//   LogReport C:\Logs --days 7               최근 7일
//   LogReport D:\받은로그\2026-09-14.txt      파일 지정(여러 개 가능)
//   LogReport D:\받은\IJPSystem_10_로그.zip   [로그 압축] 파일
//   LogReport ... -o report.html --no-open   저장 위치 지정 · 브라우저로 열지 않기
//   (저장 위치를 생략하면 첫 입력 옆, 만든 뒤 브라우저로 연다)

// 한글 요약이 CP949 콘솔·Git Bash 양쪽에서 읽히도록.
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length == 0 || args.Contains("-h") || args.Contains("--help"))
{
    Console.WriteLine("""
        LogReport <폴더|파일|zip>... [--days N] [-o 출력.html] [--no-open]
                                     [--alarm-db AlarmHistory.db] [--alarm-days 30]

          폴더·zip 은 yyyy-MM-dd*.txt 중 최근 N일(기본 1일)을 읽습니다.
          출력을 생략하면 첫 입력 옆에 LogReport_<날짜>.html 로 쓰고 브라우저로 엽니다.
          알람 통계: zip 은 안의 AlarmHistory.db 를 자동으로 씁니다. 폴더·파일은 --alarm-db 로 지정하거나,
          입력 폴더에 AlarmHistory.db 가 있으면 그것을 씁니다.
        """);
    return 0;
}

var opt = new LogReportOptions();
string? output = null;
bool open = true;     // 만들고 안 열면 어디 생겼는지 찾아야 한다 — 기본으로 연다
var inputs = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--days" when i + 1 < args.Length: opt.Days = Math.Max(1, int.Parse(args[++i])); break;
        case "-o" or "--out" when i + 1 < args.Length: output = args[++i]; break;
        case "--open": open = true; break;
        case "--no-open": open = false; break;
        case "--alarm-db" when i + 1 < args.Length: opt.AlarmHistoryDb = args[++i]; break;
        case "--alarm-days" when i + 1 < args.Length: opt.AlarmDays = Math.Max(1, int.Parse(args[++i])); break;
        default: inputs.Add(args[i]); break;
    }
}

List<LogSource> sources;
try { sources = LogReportBuilder.Collect(inputs, opt); }   // zip 이면 안의 AlarmHistory.db 를 여기서 채운다
catch (FileNotFoundException ex) { Console.WriteLine($"없음: {ex.FileName}"); return 1; }

// 받은 로그를 압축 풀어 한 폴더에 두는 일이 많다 — 거기(또는 옆 config 폴더)에 알람 DB 가 있으면 쓴다.
opt.AlarmHistoryDb ??= inputs
    .Select(p => Directory.Exists(p) ? Path.GetFullPath(p) : Path.GetDirectoryName(Path.GetFullPath(p)))
    .Where(d => d != null)
    .SelectMany(d => new[] { Path.Combine(d!, "AlarmHistory.db"), Path.Combine(d!, "config", "AlarmHistory.db"),
                             Path.Combine(d!, "..", "config", "AlarmHistory.db") })
    .FirstOrDefault(File.Exists);
if (sources.Count == 0) { Console.WriteLine("읽을 로그 파일이 없습니다 (yyyy-MM-dd.txt)."); return 1; }

// 기본 저장 위치는 첫 입력 옆. .bat 에 끌어다 놓으면 현재 폴더가 엉뚱한 곳(System32 등)일 수 있다.
string first = Path.GetFullPath(inputs[0]);
string baseDir = Directory.Exists(first) ? first : Path.GetDirectoryName(first)!;
output ??= Path.Combine(baseDir, LogReportBuilder.DefaultFileName(sources));

var result = LogReportBuilder.Generate(sources, output, opt);

Console.WriteLine($"로그 {result.FileCount}개 · {result.LineCount:N0}줄 → {result.OutputPath}");
foreach (var f in result.Findings.Where(x => x.Severity is "bad" or "warn"))
    Console.WriteLine($"  [{(f.Severity == "bad" ? "!!" : "! ")}] {f.Title}");

if (open) Process.Start(new ProcessStartInfo(result.OutputPath) { UseShellExecute = true });
return 0;
