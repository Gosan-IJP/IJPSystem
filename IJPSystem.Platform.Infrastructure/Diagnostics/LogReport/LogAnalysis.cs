using System.Globalization;
using System.Text.RegularExpressions;

namespace IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;

// ※ 이 폴더의 파일은 BCL + Microsoft.Data.Sqlite 만 쓴다 — Tools/LogReport(개발 PC 도구)가 소스를 그대로
//   링크해 빌드한다. Infrastructure 의 다른 타입(Dapper·Repository 등)을 참조하면 도구 빌드가 깨진다.

/// <summary>로그 한 줄. 여러 줄에 걸친 메시지(예외 스택, 줄바꿈 든 안내문)는 앞줄에 붙인다.</summary>
public sealed record LogLine(DateTime Time, string Level, string Tag, string Msg, string? RunId, string File, int LineNo);

/// <summary>읽을 로그 하나 — 디스크 파일이거나 [로그 압축] zip 안의 항목.</summary>
public sealed record LogSource(string Name, DateTime Day, long Bytes, Func<Stream> Open);

/// <summary>
/// 앱 로그(LoggerService) 형식: <c>[HH:mm:ss.fff] [LEVEL] [TAG] 메시지  ⟨R운전번호⟩</c>.
/// 날짜는 줄에 없고 파일 이름(<c>yyyy-MM-dd.txt</c>, <c>yyyy-MM-dd_1.txt</c>)에 있다.
/// </summary>
public static class LogReader
{
    private static readonly Regex Head    = new(@"^\[(\d{2}:\d{2}:\d{2}\.\d{3})\] \[([A-Za-z]+)\] ?(.*)$", RegexOptions.Compiled);
    private static readonly Regex TagRx   = new(@"^\[([^\]]{1,40})\]\s*", RegexOptions.Compiled);
    private static readonly Regex RunRx   = new(@"\s*⟨(R[\d-]+)⟩\s*$", RegexOptions.Compiled);
    private static readonly Regex DateRx  = new(@"(\d{4}-\d{2}-\d{2})", RegexOptions.Compiled);

    public static List<LogLine> Read(IEnumerable<LogSource> sources)
    {
        var all = new List<LogLine>();
        foreach (var src in sources)
        {
            LogLine? cur = null;
            int n = 0;

            using var sr = new StreamReader(src.Open());
            string? raw;
            while ((raw = sr.ReadLine()) != null)
            {
                n++;
                var m = Head.Match(raw);
                if (!m.Success)
                {
                    if (cur != null && raw.Length > 0) cur = cur with { Msg = cur.Msg + "\n" + raw };
                    continue;
                }
                if (cur != null) all.Add(Finish(cur));

                var t = TimeSpan.ParseExact(m.Groups[1].Value, @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
                string msg = m.Groups[3].Value;
                var tm = TagRx.Match(msg);
                string tag = tm.Success ? tm.Groups[1].Value.ToUpperInvariant() : "";
                cur = new LogLine(src.Day + t, NormalizeLevel(m.Groups[2].Value), tag, msg, null, src.Name, n);
            }
            if (cur != null) all.Add(Finish(cur));
        }
        return all.OrderBy(l => l.Time).ThenBy(l => l.File).ThenBy(l => l.LineNo).ToList();
    }

    /// <summary>운전 번호는 여러 줄 메시지면 첫 줄 끝에 붙는다 — 끝줄과 첫 줄을 다 본다.</summary>
    private static LogLine Finish(LogLine l)
    {
        string msg = l.Msg;
        string? run = null;
        int nl = msg.IndexOf('\n');
        string first = nl < 0 ? msg : msg[..nl];
        var rm = RunRx.Match(first);
        if (rm.Success)
        {
            run = rm.Groups[1].Value;
            msg = first[..rm.Index] + (nl < 0 ? "" : msg[nl..]);
        }
        else
        {
            rm = RunRx.Match(msg);
            if (rm.Success) { run = rm.Groups[1].Value; msg = msg[..rm.Index]; }
        }

        // 앱이 정상 종료를 Fatal 로 남긴다("[SYS] 시스템 종료를 시도합니다") — 문제로 세면 매번 빨간불이 켜진다.
        string level = l.Level == "Fatal" && msg.StartsWith("[SYS] 시스템 종료") ? "Info" : l.Level;
        return l with { Msg = msg, RunId = run, Level = level };
    }

    public static string NormalizeLevel(string s) => s.ToUpperInvariant() switch
    {
        "INFO"              => "Info",
        "WARN" or "WARNING" => "Warning",
        "ERROR"             => "Error",
        "FATAL"             => "Fatal",
        "SUCCESS"           => "Success",
        "DEBUG"             => "Debug",
        _                   => s,
    };

    /// <summary>파일 이름의 날짜. 없으면(붙여넣은 조각 등) <paramref name="fallback"/>.</summary>
    public static DateTime DayOf(string name, DateTime fallback)
    {
        var m = DateRx.Match(Path.GetFileName(name));
        return m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                                   DateTimeStyles.None, out var d)
            ? d : fallback.Date;
    }
}

// ── 리포트 모델 (JSON 으로 HTML 에 들어간다 — 속성 이름이 곧 템플릿의 키다) ──────────────

public sealed class LogReportData
{
    public string   GeneratedAt { get; set; } = "";
    public string   Machine     { get; set; } = "";
    public string[] Files       { get; set; } = [];
    public string   From        { get; set; } = "";
    public string   To          { get; set; } = "";
    public int      LineCount   { get; set; }
    public Dictionary<string, int> Levels { get; set; } = new();
    public List<ReportFinding> Findings  { get; set; } = new();
    public List<ReportBoot>    Boots     { get; set; } = new();
    public List<ReportRun>     Runs      { get; set; } = new();
    public List<ReportStep>    Steps     { get; set; } = new();
    public List<MemPoint>      Memory    { get; set; } = new();
    public List<MeniPoint>     Meniscus  { get; set; } = new();
    public List<AlignPoint>    Align     { get; set; } = new();
    public List<ReportGroup>   Groups    { get; set; } = new();
    public List<ReportEvent>   Timeline  { get; set; } = new();
    public bool                TimelineTruncated { get; set; }
    /// <summary>알람 이력 통계. 알람 DB 를 못 찾으면 null — 화면에 "DB 없음" 으로 보인다.</summary>
    public ReportAlarms?       Alarms    { get; set; }
}

/// <summary>기동·설정 점검 결과 한 줄. Severity: bad / warn / info / ok.</summary>
public sealed record ReportFinding(string Severity, string Title, string Detail, string? Time);
public sealed record ReportBoot(string Time, string Pc, string Arch, string Build, bool Mixed, string[] Modules);
public sealed record ReportRun(string Id, string Kind, string Start, string? End, string Outcome, double? TotalSec,
                               int? Cycles, string? Recipe, string? Mode, int Warnings, int Errors, string? FailStep);
public sealed record ReportStep(string Seq, int Number, string Step, int Count, double Avg, double Max,
                                double Last, int Failed, int Canceled);
public sealed record MemPoint(string T, double Used, double Free, double Contig);
public sealed record MeniPoint(string T, double Pv, double Sv, bool Run);
public sealed record AlignPoint(string T, string? Run, double? Dx, double? Dy, double? Rot);
public sealed record ReportGroup(string Level, string Tag, string Sample, int Count, string First, string Last);
public sealed record ReportEvent(string T, string Level, string Tag, string Msg, string? Run, string Kind);

public static class LogAnalyzer
{
    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
    private static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    // 앱 문구에 맞춘 정규식. 문구를 바꾸면 여기가 조용히 빈 결과를 낸다 — 리포트에 "기록 없음" 으로 보이면 의심할 것.
    private static readonly Regex MemRx      = new(@"\[MEM\].*?사용 (\d+)MB · 여유 (\d+)MB · 최대연속 (\d+)MB");
    private static readonly Regex MeniRx     = new(@"\[MENISCUS\] 추이 — 현재 (-?[\d.]+)Pa · 설정 (-?[\d.]+)Pa · (RUN|STOP)");
    private static readonly Regex StepRx     = new(@"^\[SEQ\] (.+?) step (\d+) (\S+) — (완료|취소|실패) \(([\d.]+)s\)(?:: (.*))?", RegexOptions.Singleline);
    private static readonly Regex RunStartRx = new(@"^\[RUN\] ▶ (\S+) (\S+) 시작");
    private static readonly Regex RunEndRx   = new(@"^\[RUN\] ■ (\S+) (\S+) (\S+) · 사이클 (\d+) · 총 ([\d.]+)s");
    private static readonly Regex RecipeRx   = new(@"^\[RUN\]\s+레시피 '([^']+)' · ([^·]+?) ·");
    private static readonly Regex AlignDone  = new(@"^\[ALIGN\] 정렬 완료 — 이동 ΔX ([+-]?[\d.]+) · ΔY ([+-]?[\d.]+) mm");
    private static readonly Regex AlignRot   = new(@"^\[ALIGN\] 회전 ([+-]?[\d.]+)°");
    private static readonly Regex BootRx     = new(@"^\[BOOT\] IJPSystem HMI \S+ \| (\S+) \|.*\| PC (\S+)");
    private static readonly Regex ModuleRx   = new(@"^\[BOOT\]\s+(IJPSystem\.[\w.]+): 빌드 (\d{8}-\d{4})");
    private static readonly Regex CfgFileRx  = new(@"^\[CONFIG\] (?:Meteor cfg )?([\w.\-]+\.(?:json|ini|cfg)) · (\d{4}-\d{2}-\d{2} \d{2}:\d{2})");
    private static readonly Regex WaveIdxRx  = new(@"^\[CONFIG\]\s+Meteor cfg: HeadType=([\w-]+).*WaveformFileIdx=(\d+)");
    private static readonly Regex BootFaultRx= new(@"부팅 잔류 폴트 자동 리셋\((\S+?)\)");
    private static readonly Regex NumRx      = new(@"[+-]?\d+(?:[.,:]\d+)*");

    private const int TimelineCap = 600;

    public static LogReportData Build(List<LogLine> lines, IEnumerable<string> fileNames, LogReportOptions opt)
    {
        var r = new LogReportData
        {
            GeneratedAt = Iso(DateTime.Now),
            Machine     = opt.MachineLabel ?? "",
            Files       = fileNames.ToArray(),
            LineCount   = lines.Count,
        };

        if (opt.SkippedNote != null)
            r.Findings.Add(new ReportFinding("info", "읽은 범위를 줄였습니다", opt.SkippedNote, null));
        if (lines.Count == 0) return r;

        r.From = Iso(lines[0].Time);
        r.To   = Iso(lines[^1].Time);
        r.Levels = lines.GroupBy(l => l.Level).ToDictionary(g => g.Key, g => g.Count());

        BootsAndConfig(lines, r);
        RunsAndSteps(lines, r);
        Series(lines, r);
        Groups(lines, r);
        Timeline(lines, r);
        Checks(lines, r, opt);

        // 심각한 것부터
        var order = new Dictionary<string, int> { ["bad"] = 0, ["warn"] = 1, ["info"] = 2, ["ok"] = 3 };
        r.Findings = r.Findings.OrderBy(f => order.GetValueOrDefault(f.Severity, 9)).ToList();
        return r;
    }

    private static void BootsAndConfig(List<LogLine> lines, LogReportData r)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var bm = BootRx.Match(lines[i].Msg);
            if (!bm.Success) continue;

            // 이 부팅의 모듈 빌드 줄은 바로 뒤 몇 줄 안에 있다.
            var mods = new List<string>();
            var stamps = new HashSet<string>();
            for (int j = i + 1; j < Math.Min(lines.Count, i + 40); j++)
            {
                if (BootRx.IsMatch(lines[j].Msg)) break;
                var mm = ModuleRx.Match(lines[j].Msg);
                if (!mm.Success) continue;
                mods.Add($"{mm.Groups[1].Value.Replace("IJPSystem.", "")} {mm.Groups[2].Value}");
                stamps.Add(mm.Groups[2].Value);
            }
            bool mixed = stamps.Count > 1 && !WithinSameBuild(stamps);
            r.Boots.Add(new ReportBoot(Iso(lines[i].Time), bm.Groups[2].Value, bm.Groups[1].Value,
                                       stamps.Count == 0 ? "-" : mixed ? "섞임" : stamps.Max()!,
                                       mixed, mods.ToArray()));
        }
    }

    /// <summary>
    /// 앱의 BuildInfo.WithinSameBuildWindow 와 같은 규칙(2분). 빌드 시각은 프로젝트마다 따로 찍혀,
    /// 한 번의 빌드가 분 경계를 넘으면 1413 과 1412 가 섞여 나온다 — 그것까지 "섞임" 으로 부르면 안 된다.
    /// </summary>
    public static bool WithinSameBuild(IEnumerable<string> stamps)
    {
        var times = new List<DateTime>();
        foreach (var s in stamps)
        {
            if (!DateTime.TryParseExact(s, "yyyyMMdd-HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                return false;
            times.Add(t);
        }
        return times.Count > 0 && (times.Max() - times.Min()).TotalMinutes <= 2;
    }

    private static void RunsAndSteps(List<LogLine> lines, LogReportData r)
    {
        var runs = new Dictionary<string, ReportRun>();
        foreach (var l in lines)
        {
            var s = RunStartRx.Match(l.Msg);
            if (s.Success)
            {
                runs[s.Groups[1].Value] = new ReportRun(s.Groups[1].Value, s.Groups[2].Value, Iso(l.Time), null,
                                                        "끝 기록 없음", null, null, null, null, 0, 0, null);
                continue;
            }
            if (l.RunId == null || !runs.TryGetValue(l.RunId, out var run)) continue;

            var rc = RecipeRx.Match(l.Msg);
            if (rc.Success) run = run with { Recipe = rc.Groups[1].Value, Mode = rc.Groups[2].Value.Trim() };

            var e = RunEndRx.Match(l.Msg);
            if (e.Success)
                run = run with { End = Iso(l.Time), Outcome = e.Groups[3].Value,
                                 Cycles = int.Parse(e.Groups[4].Value), TotalSec = D(e.Groups[5].Value) };

            if (l.Level == "Warning") run = run with { Warnings = run.Warnings + 1 };
            if (l.Level is "Error" or "Fatal") run = run with { Errors = run.Errors + 1 };

            var sf = StepRx.Match(l.Msg);
            if (sf.Success && sf.Groups[4].Value == "실패" && run.FailStep == null)
                run = run with { FailStep = $"step {sf.Groups[2].Value} {sf.Groups[3].Value}" };

            runs[l.RunId] = run;
        }
        r.Runs = runs.Values.OrderBy(x => x.Start).ToList();

        r.Steps = lines
            .Select(l => StepRx.Match(l.Msg))
            .Where(m => m.Success)
            .Select(m => (Seq: m.Groups[1].Value, No: int.Parse(m.Groups[2].Value), Step: m.Groups[3].Value,
                          Kind: m.Groups[4].Value, Sec: D(m.Groups[5].Value)))
            .GroupBy(x => (x.Seq, x.Step))
            .Select(g =>
            {
                var done = g.Where(x => x.Kind == "완료").Select(x => x.Sec).ToList();
                return new ReportStep(g.Key.Seq, g.Min(x => x.No), g.Key.Step, done.Count,
                                      done.Count == 0 ? 0 : Math.Round(done.Average(), 2),
                                      done.Count == 0 ? 0 : done.Max(), done.Count == 0 ? 0 : done[^1],
                                      g.Count(x => x.Kind == "실패"), g.Count(x => x.Kind == "취소"));
            })
            .OrderBy(s => s.Seq).ThenBy(s => s.Number)
            .ToList();
    }

    private static void Series(List<LogLine> lines, LogReportData r)
    {
        double? pendingRot = null;
        foreach (var l in lines)
        {
            var m = MemRx.Match(l.Msg);
            if (m.Success)
                r.Memory.Add(new MemPoint(Iso(l.Time), D(m.Groups[1].Value), D(m.Groups[2].Value), D(m.Groups[3].Value)));

            m = MeniRx.Match(l.Msg);
            if (m.Success)
                r.Meniscus.Add(new MeniPoint(Iso(l.Time), D(m.Groups[1].Value), D(m.Groups[2].Value), m.Groups[3].Value == "RUN"));

            m = AlignRot.Match(l.Msg);
            if (m.Success) pendingRot = D(m.Groups[1].Value);

            m = AlignDone.Match(l.Msg);
            if (!m.Success) continue;

            // 정렬 서비스와 시퀀스가 같은 완료 줄을 잇달아 남긴다 — 같은 운전에서 2초 안의 두 번째 줄은 버린다.
            if (r.Align.Count > 0 && r.Align[^1].Run == l.RunId &&
                (l.Time - DateTime.Parse(r.Align[^1].T, CultureInfo.InvariantCulture)).TotalSeconds < 2)
                continue;

            r.Align.Add(new AlignPoint(Iso(l.Time), l.RunId, D(m.Groups[1].Value), D(m.Groups[2].Value), pendingRot));
            pendingRot = null;
        }
    }

    /// <summary>같은 경고를 숫자만 바꿔 되풀이하는 일이 많다 — 숫자를 지운 문장으로 묶는다.</summary>
    private static void Groups(List<LogLine> lines, LogReportData r)
    {
        r.Groups = lines
            .Where(l => l.Level is "Warning" or "Error" or "Fatal")
            .GroupBy(l => (l.Level, l.Tag, Key: NumRx.Replace(FirstLine(l.Msg), "#")))
            .Select(g => new ReportGroup(g.Key.Level, g.Key.Tag, Clip(g.Last().Msg, 600), g.Count(),
                                         Iso(g.First().Time), Iso(g.Last().Time)))
            .OrderBy(g => g.Level switch { "Fatal" => 0, "Error" => 1, _ => 2 })
            .ThenByDescending(g => g.Count)
            .ToList();
    }

    private static void Timeline(List<LogLine> lines, LogReportData r)
    {
        var ev = new List<ReportEvent>();
        foreach (var l in lines)
        {
            string? kind =
                BootRx.IsMatch(l.Msg)                      ? "boot" :
                RunStartRx.IsMatch(l.Msg)                  ? "run-start" :
                RunEndRx.IsMatch(l.Msg)                    ? "run-end" :
                l.Level is "Fatal" or "Error" or "Warning" ? "level" : null;
            if (kind != null)
                ev.Add(new ReportEvent(Iso(l.Time), l.Level, l.Tag, Clip(l.Msg, 900), l.RunId, kind));
        }
        if (ev.Count > TimelineCap)
        {
            // 최근 것을 남긴다 — 분석하러 온 사람은 대개 끝 쪽(문제가 난 시점)을 본다.
            ev = ev.Skip(ev.Count - TimelineCap).ToList();
            r.TimelineTruncated = true;
        }
        r.Timeline = ev;
    }

    private static void Checks(List<LogLine> lines, LogReportData r, LogReportOptions opt)
    {
        var f = r.Findings;

        // ① 빌드 섞임 — 서로 다른 빌드의 DLL 조합은 MethodNotFound 로 죽는다.
        foreach (var b in r.Boots.Where(b => b.Mixed))
            f.Add(new ReportFinding("bad", "DLL 빌드가 섞였습니다",
                $"{b.Pc} 기동 — " + string.Join(", ", b.Modules) + ". Build-Hotfix.ps1 로 만든 한 세트를 다시 적용하세요.", b.Time));
        if (r.Boots.Count > 0 && r.Boots.All(b => !b.Mixed))
        {
            var last = r.Boots[^1];
            f.Add(new ReportFinding("ok", $"기동 {r.Boots.Count}회 · 빌드 일치",
                $"마지막 기동 {last.Pc} · {last.Arch} · build {last.Build}", last.Time));
        }

        // ② 헤드 파형 번호 — 마지막 기동 때 값이 지금 상태다(그 사이 되돌렸을 수 있다).
        //    기대값은 헤드 종류별이다. 모르는 헤드는 판정하지 않는다 — 틀린 경고가 더 해롭다.
        var wave = lines.Select(l => (l, m: WaveIdxRx.Match(l.Msg))).LastOrDefault(x => x.m.Success);
        if (wave.l != null &&
            opt.ExpectedWaveformIdx.TryGetValue(wave.m.Groups[1].Value, out int expected) &&
            int.Parse(wave.m.Groups[2].Value) != expected)
            f.Add(new ReportFinding("warn", $"Meteor cfg 기본 파형이 {wave.m.Groups[2].Value}번입니다",
                $"{wave.m.Groups[1].Value} 튜닝본은 {expected}번입니다. 파형 화면에서 [기본 파형 지정] 후 PCC 설정을 다시 읽으세요.",
                Iso(wave.l.Time)));

        // ③ 로그 날짜에 고친 설정 파일 — 현장 손질 흔적
        var edited = lines.Select(l => (l, m: CfgFileRx.Match(l.Msg)))
            .Where(x => x.m.Success && x.m.Groups[2].Value.StartsWith(x.l.Time.ToString("yyyy-MM-dd")))
            .GroupBy(x => x.m.Groups[1].Value)
            .Select(g => $"{g.Key} ({g.Last().m.Groups[2].Value[11..]})")
            .ToList();
        if (edited.Count > 0)
            f.Add(new ReportFinding("info", $"당일 수정된 설정 파일 {edited.Count}개", string.Join(", ", edited), null));

        // ④ 부팅 잔류 폴트
        var faults = lines.Select(l => BootFaultRx.Match(l.Msg)).Where(m => m.Success)
            .GroupBy(m => m.Groups[1].Value).Select(g => $"{g.Key} ×{g.Count()}").ToList();
        if (faults.Count > 0)
            f.Add(new ReportFinding("info", "부팅 잔류 서보 폴트(자동 리셋)", string.Join(", ", faults) +
                " — 리셋 후 풀렸다면 문제없습니다. INITIALIZE 가 서보 ON 에서 멈추면 이 축부터 보세요.", null));

        // ⑤ 메니스커스 RUN 실패
        var meni = lines.LastOrDefault(l => l.Tag == "MENISCUS" && l.Level == "Warning" &&
                                            (l.Msg.Contains("장비는 STOP") || l.Msg.Contains("반영되지 않았습니다") ||
                                             l.Msg.Contains("RUN 은 거부됐습니다")));
        if (meni != null)
            f.Add(new ReportFinding("warn", "메니스커스 RUN 이 걸리지 않았습니다", Clip(meni.Msg, 400), Iso(meni.Time)));

        // ⑥ 메모리 — x86 주소공간. 최대연속이 작아지면 큰 프레임 할당에서 죽는다(2026-09-03).
        var mem = r.Memory.Where(p => p.Contig < 8192).ToList();   // 64bit 개발 PC 값은 뺀다
        if (mem.Count > 0)
        {
            var worst = mem.MinBy(p => p.Contig)!;
            var peak  = mem.MaxBy(p => p.Used)!;
            string sev = worst.Contig < 400 ? "bad" : worst.Contig < 900 ? "warn" : "ok";
            f.Add(new ReportFinding(sev, $"메모리 최대 사용 {peak.Used:F0}MB · 최소 연속여유 {worst.Contig:F0}MB",
                sev == "ok" ? "주소공간 여유가 충분합니다." :
                "연속 여유가 작습니다 — 드랍와처 프레임(8MB)·큰 이미지 할당이 실패할 수 있습니다. 추이 차트에서 계속 오르는지 보세요.",
                worst.T));
        }

        // ⑦ 운전 결과
        var notDone = r.Runs.Where(x => x.Outcome != "완료").ToList();
        if (r.Runs.Count > 0)
            f.Add(new ReportFinding(notDone.Count == 0 ? "ok" : "warn",
                $"자동 운전 {r.Runs.Count}회 · 완료 {r.Runs.Count - notDone.Count} · 그 외 {notDone.Count}",
                notDone.Count == 0 ? "모든 운전이 완료로 끝났습니다." :
                string.Join(" / ", notDone.Select(x => $"{x.Id} {x.Outcome}{(x.FailStep is null ? "" : " @ " + x.FailStep)}")),
                null));

        int fatal = r.Levels.GetValueOrDefault("Fatal"), err = r.Levels.GetValueOrDefault("Error");
        if (fatal > 0) f.Add(new ReportFinding("bad", $"Fatal {fatal}건", "아래 '경고·오류 묶음' 맨 위를 보세요.", null));
        else if (err > 0) f.Add(new ReportFinding("warn", $"Error {err}건", "아래 '경고·오류 묶음' 을 보세요.", null));
    }

    private static string FirstLine(string s) { int i = s.IndexOf('\n'); return i < 0 ? s : s[..i]; }
    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + " …";
}
