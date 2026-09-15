using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;

public sealed class LogReportOptions
{
    /// <summary>폴더·zip 에서 읽을 최근 날짜 수. 파일을 직접 준 것은 날짜와 상관없이 다 읽는다.</summary>
    public int Days { get; set; } = 1;

    /// <summary>
    /// 읽을 로그 총량 상한[byte]. 0 이면 제한 없음.
    /// HMI 는 x86 이라 걸어 둔다 — 로그 50MB 는 문자열로 올리면 두 배 넘게 먹는다.
    /// 넘치면 오래된 날부터 뺀다(최근 것이 분석 대상이다).
    /// </summary>
    public long MaxBytes { get; set; }

    /// <summary>헤드 종류별 튜닝 cfg 의 기본 파형 번호. 여기 없는 헤드는 파형 번호를 판정하지 않는다.</summary>
    public Dictionary<string, int> ExpectedWaveformIdx { get; set; } =
        new(StringComparer.OrdinalIgnoreCase) { ["EPSON_S800"] = 13 };   // ETM_BUT_T1 (10·11호기 튜닝본)

    /// <summary>리포트 머리에 붙일 장비 이름(예: "10호기").</summary>
    public string? MachineLabel { get; set; }

    /// <summary>
    /// 알람 이력 DB(AlarmHistory.db) 경로. null 이면 알람 통계를 넣지 않는다.
    /// zip 입력은 안의 <c>config/AlarmHistory.db</c> 를 빌더가 찾아 채운다.
    /// </summary>
    public string? AlarmHistoryDb { get; set; }

    /// <summary>
    /// 알람 통계 기간(일). 로그 기간과 따로 잡는다 — 하루치로는 "무엇이 자주 뜨나" 가 안 보인다.
    /// 끝은 마지막 로그 시각(원격으로 받은 로그면 받은 날), 로그가 없으면 지금.
    /// </summary>
    public int AlarmDays { get; set; } = 30;

    /// <summary>zip 에서 꺼낸 임시 DB — 리포트를 만든 뒤 지운다.</summary>
    internal bool AlarmDbIsTemp { get; set; }

    /// <summary>범위를 줄였을 때 리포트에 남길 말 — 빌더가 채운다.</summary>
    internal string? SkippedNote { get; set; }
}

public sealed record LogReportResult(string OutputPath, int FileCount, int LineCount,
                                     IReadOnlyList<ReportFinding> Findings);

/// <summary>
/// 로그 → HTML 리포트. HMI 의 [리포트] 버튼과 개발 PC 도구(Tools/LogReport)가 같은 코드를 쓴다 —
/// 원격으로 받아 본 리포트와 현장에서 버튼으로 본 리포트가 같아야 서로 말이 통한다.
/// </summary>
public static class LogReportBuilder
{
    private static readonly Regex DayFile = new(@"^\d{4}-\d{2}-\d{2}(_\d+)?\.txt$", RegexOptions.IgnoreCase);

    /// <summary>
    /// 입력(로그 파일 · 로그 폴더 · [로그 압축] zip)에서 읽을 로그를 고른다.
    /// </summary>
    public static List<LogSource> Collect(IEnumerable<string> inputs, LogReportOptions opt)
    {
        var explicitFiles = new List<LogSource>();
        var pool = new List<LogSource>();   // 날짜 수로 거를 것

        foreach (var input in inputs)
        {
            if (Directory.Exists(input))
            {
                foreach (var f in Directory.GetFiles(input, "*.txt").Where(f => DayFile.IsMatch(Path.GetFileName(f))))
                    pool.Add(FromFile(f));
            }
            else if (File.Exists(input) && input.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                pool.AddRange(FromZip(input));
                if (opt.AlarmHistoryDb == null && ExtractAlarmDb(input) is { } tmp)
                {
                    opt.AlarmHistoryDb = tmp;
                    opt.AlarmDbIsTemp  = true;
                }
            }
            else if (File.Exists(input))
            {
                explicitFiles.Add(FromFile(input));
            }
            else throw new FileNotFoundException("로그를 찾지 못했습니다.", input);
        }

        var days = pool.Select(s => s.Day).Distinct().OrderDescending().Take(Math.Max(1, opt.Days)).ToHashSet();
        var picked = explicitFiles.Concat(pool.Where(s => days.Contains(s.Day)))
            .GroupBy(s => s.Name).Select(g => g.First())
            .ToList();

        if (opt.MaxBytes > 0 && picked.Sum(s => s.Bytes) > opt.MaxBytes)
        {
            // 최근 날부터 채운다. 가장 최근 날은 상한을 넘어도 읽는다 — 아무것도 안 보여 주면 버튼이 쓸모없다.
            var kept = new List<LogSource>();
            long total = 0;
            foreach (var day in picked.GroupBy(s => s.Day).OrderByDescending(g => g.Key))
            {
                long size = day.Sum(s => s.Bytes);
                if (kept.Count > 0 && total + size > opt.MaxBytes) break;
                kept.AddRange(day);
                total += size;
            }
            int droppedDays = picked.Select(s => s.Day).Distinct().Count() - kept.Select(s => s.Day).Distinct().Count();
            opt.SkippedNote = $"로그가 커서 오래된 {droppedDays}일은 뺐습니다(상한 {opt.MaxBytes / 1024 / 1024}MB). " +
                              "전체를 보려면 [로그 압축] 파일을 개발 PC 의 Tools/LogReport 로 여세요.";
            picked = kept;
        }

        // 같은 날의 _1, _2 파트는 이름순으로 이어진다.
        return picked.OrderBy(s => s.Day).ThenBy(s => s.Name.Length).ThenBy(s => s.Name).ToList();
    }

    public static LogReportResult Generate(IReadOnlyList<LogSource> sources, string outputPath, LogReportOptions opt)
    {
        var lines = LogReader.Read(sources);
        var data  = LogAnalyzer.Build(lines, sources.Select(s => s.Name), opt);
        try { AddAlarms(data, lines, opt); }
        finally
        {
            if (opt.AlarmDbIsTemp && opt.AlarmHistoryDb != null)
                try { File.Delete(opt.AlarmHistoryDb); } catch { /* 임시 폴더 — 남아도 해는 없다 */ }
        }

        // 기본 인코더는 < > & 와 비ASCII 를 \uXXXX 로 적는다 — <script> 안에 넣어도 태그가 닫히지 않는다.
        string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllText(outputPath, LogReportTemplate.Html.Replace("/*__DATA__*/null", json), new UTF8Encoding(false));

        return new LogReportResult(Path.GetFullPath(outputPath), sources.Count, lines.Count, data.Findings);
    }

    /// <summary>
    /// 알람 통계를 붙이고 점검에 한 줄 더한다. 알람 DB 를 못 읽어도 리포트는 만든다 — 로그 쪽이 본체다.
    /// </summary>
    private static void AddAlarms(LogReportData data, List<LogLine> lines, LogReportOptions opt)
    {
        if (opt.AlarmHistoryDb == null) return;

        DateTime until = lines.Count > 0 ? lines[^1].Time : DateTime.Now;
        DateTime since = until.Date.AddDays(-(Math.Max(1, opt.AlarmDays) - 1));
        List<AlarmRecord>? records;
        try { records = AlarmStats.Read(opt.AlarmHistoryDb, since); }
        catch (Exception ex)
        {
            data.Findings.Add(new ReportFinding("info", "알람 이력을 읽지 못했습니다", $"{opt.AlarmHistoryDb} — {ex.Message}", null));
            return;
        }
        if (records == null) return;

        var a = data.Alarms = AlarmStats.Summarize(records, since, until);
        if (a.Total == 0)
        {
            data.Findings.Add(new ReportFinding("ok", $"최근 {a.Days}일 알람 없음", "알람 이력에 기록이 없습니다.", null));
        }
        else
        {
            var top = a.Codes.Take(3).Select(c => $"{c.Code} ×{c.Count}");
            int topShare = (int)Math.Round(a.Codes.Take(3).Sum(c => c.Count) * 100.0 / a.Total);
            data.Findings.Add(new ReportFinding("info",
                $"최근 {a.Days}일 알람 {a.Total}건 · {a.Codes.Count}종",
                $"자주 뜬 순: {string.Join(", ", top)} (상위 3종이 {topShare}%)" +
                (a.Uncleared > 0 ? $" · 해제 기록 없는 {a.Uncleared}건(앱 종료 등)" : ""), null));
        }

        var order = new Dictionary<string, int> { ["bad"] = 0, ["warn"] = 1, ["info"] = 2, ["ok"] = 3 };
        data.Findings = data.Findings.OrderBy(f => order.GetValueOrDefault(f.Severity, 9)).ToList();
    }

    /// <summary>[로그 압축] zip 의 알람 이력 DB 를 임시 파일로 꺼낸다(SQLite 는 파일이어야 연다). 없으면 null.</summary>
    private static string? ExtractAlarmDb(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("AlarmHistory.db", StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;

        string tmp = Path.Combine(Path.GetTempPath(), $"IJP_AlarmHistory_{Guid.NewGuid():N}.db");
        entry.ExtractToFile(tmp, overwrite: true);
        return tmp;
    }

    /// <summary>기본 파일 이름 —<c>LogReport_2026-09-14.html</c> / <c>LogReport_2026-09-08_2026-09-14.html</c>.</summary>
    public static string DefaultFileName(IReadOnlyList<LogSource> sources)
    {
        if (sources.Count == 0) return "LogReport.html";
        string a = sources[0].Day.ToString("yyyy-MM-dd"), b = sources[^1].Day.ToString("yyyy-MM-dd");
        return a == b ? $"LogReport_{a}.html" : $"LogReport_{a}_{b}.html";
    }

    /// <summary>오래된 리포트를 지운다. 반환: 지운 개수.</summary>
    public static int PurgeOld(string directory, int keepDays)
    {
        if (!Directory.Exists(directory)) return 0;
        int n = 0;
        var cutoff = DateTime.Now.AddDays(-keepDays);
        foreach (var f in Directory.EnumerateFiles(directory, "LogReport_*.html"))
        {
            try { if (File.GetLastWriteTime(f) < cutoff) { File.Delete(f); n++; } }
            catch { /* 열려 있는 파일 — 다음에 지운다 */ }
        }
        return n;
    }

    private static LogSource FromFile(string path)
    {
        var fi = new FileInfo(path);
        // 앱이 쓰는 중인 오늘 로그도 읽을 수 있게 공유 모드로 연다.
        return new LogSource(fi.Name, LogReader.DayOf(fi.Name, fi.LastWriteTime), fi.Length,
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    }

    /// <summary>[로그 압축] zip 의 <c>logs/yyyy-MM-dd.txt</c>. 풀지 않고 항목을 바로 읽는다.</summary>
    private static IEnumerable<LogSource> FromZip(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries
            .Where(e => DayFile.IsMatch(e.Name))
            .Select(e =>
            {
                string full = e.FullName;
                return new LogSource(e.Name, LogReader.DayOf(e.Name, e.LastWriteTime.DateTime), e.Length, () =>
                {
                    // 항목 스트림은 ZipArchive 가 살아 있어야 읽힌다 — 통째로 메모리에 풀어 넘긴다(하루치 ≤ 50MB).
                    using var z = ZipFile.OpenRead(zipPath);
                    var ms = new MemoryStream();
                    using (var s = z.GetEntry(full)!.Open()) s.CopyTo(ms);
                    ms.Position = 0;
                    return ms;
                });
            })
            .ToList();
    }
}
