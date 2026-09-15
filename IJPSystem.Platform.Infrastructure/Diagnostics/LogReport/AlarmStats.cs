using System.Globalization;
using Microsoft.Data.Sqlite;

namespace IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;

// ※ BCL + Microsoft.Data.Sqlite 만 쓴다(Tools/LogReport 가 소스를 링크한다 — Dapper·AlarmRepository 금지).

/// <summary>알람 이력 한 건 — AlarmHistory 테이블(AlarmRepository.LogAlarmStart/End 가 쓴다).</summary>
public sealed record AlarmRecord(string Code, string Name, string Severity, DateTime Start, DateTime? End);

public sealed class ReportAlarms
{
    public string Since     { get; set; } = "";
    public string Until     { get; set; } = "";
    public int    Days      { get; set; }
    public int    Total     { get; set; }
    public int    Uncleared { get; set; }
    public List<AlarmCodeStat> Codes { get; set; } = new();
    public List<AlarmDay>      Daily { get; set; } = new();
}

/// <summary>코드별 — 파레토 한 줄. 해제 시간은 해제된 건만 센다(초).</summary>
public sealed record AlarmCodeStat(string Code, string Name, string Severity, int Count, int Cleared,
                                   double? AvgClearSec, double? MaxClearSec, string First, string Last);
public sealed record AlarmDay(string Date, int Fatal, int Error, int Warning, int Other);

public static class AlarmStats
{
    /// <summary>
    /// <paramref name="since"/> 이후의 알람 이력. 파일이 없거나 테이블이 없으면 null.
    /// 앱이 같은 DB 를 쓰는 중이어도 읽을 수 있게 읽기 전용·풀링 없이 연다(풀링하면 zip 에서 푼 임시 파일이 안 지워진다).
    /// </summary>
    public static List<AlarmRecord>? Read(string dbPath, DateTime since)
    {
        if (!File.Exists(dbPath)) return null;

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode       = SqliteOpenMode.ReadOnly,
            Pooling    = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using (var chk = conn.CreateCommand())
        {
            chk.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='AlarmHistory'";
            if (Convert.ToInt64(chk.ExecuteScalar()) == 0) return null;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AlarmCode, AlarmName, Severity, StartTime, EndTime FROM AlarmHistory ORDER BY StartTime";
        using var rd = cmd.ExecuteReader();

        var list = new List<AlarmRecord>();
        while (rd.Read())
        {
            // 시각은 Dapper 가 TEXT 로 적었다. 형식이 달라도 한 줄 때문에 통계 전체를 잃지 않게 건너뛴다.
            if (!TryTime(rd, 3, out var start) || start < since) continue;
            DateTime? end = TryTime(rd, 4, out var e) ? e : null;
            list.Add(new AlarmRecord(
                rd.IsDBNull(0) ? "" : rd.GetString(0),
                rd.IsDBNull(1) ? "" : rd.GetString(1),
                rd.IsDBNull(2) ? "" : rd.GetString(2),
                start, end));
        }
        return list;
    }

    private static bool TryTime(SqliteDataReader rd, int i, out DateTime t)
    {
        t = default;
        if (rd.IsDBNull(i)) return false;
        return DateTime.TryParse(rd.GetValue(i).ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }

    public static ReportAlarms Summarize(IReadOnlyList<AlarmRecord> records, DateTime since, DateTime until)
    {
        static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

        var inRange = records.Where(r => r.Start >= since && r.Start <= until).ToList();
        var r = new ReportAlarms
        {
            Since     = Iso(since),
            Until     = Iso(until),
            Days      = (int)Math.Round((until.Date - since.Date).TotalDays) + 1,
            Total     = inRange.Count,
            Uncleared = inRange.Count(x => x.End == null),
        };

        r.Codes = inRange
            .GroupBy(x => x.Code)
            .Select(g =>
            {
                // 해제 시각이 발생보다 앞선 줄(시계 변경 등)은 시간 통계에서 뺀다.
                var secs = g.Where(x => x.End != null && x.End >= x.Start)
                            .Select(x => (x.End!.Value - x.Start).TotalSeconds).ToList();
                var last = g.Last();
                return new AlarmCodeStat(g.Key, last.Name, last.Severity, g.Count(), secs.Count,
                    secs.Count == 0 ? null : Math.Round(secs.Average(), 1),
                    secs.Count == 0 ? null : Math.Round(secs.Max(), 1),
                    Iso(g.First().Start), Iso(last.Start));
            })
            .OrderByDescending(s => s.Count).ThenBy(s => s.Code)
            .ToList();

        // 빈 날도 넣는다 — 막대가 없는 날이 "알람 0건" 인지 "기록 없음" 인지 차트에서 구분되게.
        var byDay = inRange.GroupBy(x => x.Start.Date).ToDictionary(g => g.Key, g => g.ToList());
        for (var d = since.Date; d <= until.Date; d = d.AddDays(1))
        {
            var day = byDay.GetValueOrDefault(d) ?? new List<AlarmRecord>();
            int Sev(string s) => day.Count(x => string.Equals(x.Severity, s, StringComparison.OrdinalIgnoreCase));
            int fatal = Sev("Fatal"), error = Sev("Error"), warn = Sev("Warning");
            r.Daily.Add(new AlarmDay(d.ToString("yyyy-MM-dd"), fatal, error, warn, day.Count - fatal - error - warn));
        }
        return r;
    }
}
