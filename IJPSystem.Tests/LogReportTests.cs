using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 로그 리포트의 판정 규칙. 원격 대응에서 이 리포트를 먼저 보게 되므로, 틀린 경고(빨간불)가
    /// 나오면 엉뚱한 곳을 뒤지고 — 반대로 조용하면 문제를 놓친다. 둘 다 여기서 고정한다.
    /// </summary>
    public class LogReportTests
    {
        private static readonly DateTime Day = new(2026, 9, 14);

        private static LogReportData Analyze(string text, LogReportOptions? opt = null)
        {
            var src = new LogSource("2026-09-14.txt", Day, text.Length,
                                    () => new MemoryStream(Encoding.UTF8.GetBytes(text)));
            var lines = LogReader.Read(new[] { src });
            return LogAnalyzer.Build(lines, new[] { src.Name }, opt ?? new LogReportOptions());
        }

        // 여러 줄 메시지와 운전번호를 한 줄로 읽는다
        [Fact]
        public void Reader_MergesMultilineMessageAndRunId()
        {
            var r = LogReader.Read(new[] { new LogSource("2026-09-14.txt", Day, 0, () => new MemoryStream(Encoding.UTF8.GetBytes(
                "[17:32:12.748] [Error] [SEQ] AUTO PRINT — 중단 (첫 줄  ⟨R260914-173230⟩\n(둘째 줄)\n" +
                "[17:32:13.000] [INFO] [MEM] 사용 1MB · 여유 2MB · 최대연속 3MB\n"))) });

            Assert.Equal(2, r.Count);
            Assert.Equal("R260914-173230", r[0].RunId);
            Assert.Contains("(둘째 줄)", r[0].Msg);
            Assert.DoesNotContain("⟨", r[0].Msg);
            Assert.Equal("Info", r[1].Level);            // INFO → Info
            Assert.Equal(Day.Add(new TimeSpan(0, 17, 32, 13)), r[1].Time);
        }

        /// <summary>앱이 정상 종료를 Fatal 로 남긴다 — 매번 "Fatal 1건" 빨간불이 켜지면 리포트를 안 믿게 된다.</summary>
        // 정상 종료의 Fatal 은 문제로 세지 않는다
        [Fact]
        public void NormalShutdownFatal_NotCountedAsProblem()
        {
            var r = Analyze("[09:34:34.422] [Fatal] [SYS] 시스템 종료를 시도합니다...\n");
            Assert.False(r.Levels.ContainsKey("Fatal"));
            Assert.DoesNotContain(r.Findings, f => f.Severity == "bad");
        }

        /// <summary>한 번의 빌드가 분 경계를 넘으면 1413 과 1412 가 섞여 찍힌다(앱과 같은 2분 규칙).</summary>
        // 빌드 섞임은 2분을 넘을 때만
        [Theory]
        [InlineData("20260912-1413", "20260912-1412", false)]
        [InlineData("20260914-0936", "20260914-1051", true)]
        public void MixedBuild_OnlyBeyondTwoMinutes(string a, string b, bool mixed)
        {
            var r = Analyze(
                "[10:38:10.546] [INFO] [BOOT] IJPSystem HMI v1.0.0.0 | x86(32bit) | Admin=True | .NET 8.0.31 | OS 10 | PC CTRL\n" +
                $"[10:38:10.553] [INFO] [BOOT]   IJPSystem.Platform.HMI: 빌드 {a} · 파일 …\n" +
                $"[10:38:10.554] [INFO] [BOOT]   IJPSystem.Platform.Infrastructure: 빌드 {b} · 파일 …\n");

            Assert.Equal(mixed, r.Boots.Single().Mixed);
            Assert.Equal(mixed, r.Findings.Any(f => f.Severity == "bad" && f.Title.Contains("섞였습니다")));
        }

        private const string CfgLine =
            "[10:38:15.092] [Info] [CONFIG]   Meteor cfg: HeadType={0}, PccType=PCC2E, WaveformFileIdx={1}, Yinterlace=1\n";

        // 파형 번호는 헤드별 기대값으로만 판정한다
        [Theory]
        [InlineData("EPSON_S800", 1, true)]
        [InlineData("EPSON_S800", 13, false)]
        [InlineData("EPSON_S3200", 1, false)]   // 기대값을 모르는 헤드는 판정하지 않는다
        public void WaveformIdx_CheckedOnlyAgainstHeadExpectation(string head, int idx, bool warn)
        {
            var r = Analyze(string.Format(CfgLine, head, idx));
            Assert.Equal(warn, r.Findings.Any(f => f.Title.Contains("기본 파형")));
        }

        // 파형 번호는 마지막 기동 값을 본다
        [Fact]
        public void WaveformIdx_UsesLastBoot()
        {
            var r = Analyze(string.Format(CfgLine, "EPSON_S800", 1) +
                            string.Format(CfgLine, "EPSON_S800", 13).Replace("10:38:15.092", "17:31:59.485"));
            Assert.DoesNotContain(r.Findings, f => f.Title.Contains("기본 파형"));
        }

        // 운전과 단계 시간을 묶는다
        [Fact]
        public void GroupsRunsAndStepTimes()
        {
            var r = Analyze("""
                [17:32:30.212] [Info] [RUN] ▶ R260914-173230 AutoPrint 시작 (Engineer)  ⟨R260914-173230⟩
                [17:32:30.224] [Info] [RUN]   레시피 'PULSE_10_S800' · Print Run · 단방향  ⟨R260914-173230⟩
                [17:32:31.851] [Info] [SEQ] AutoPrint step 1 Step_AutoPrint_WaitGlass — 완료 (1.50s)  ⟨R260914-173230⟩
                [17:32:36.318] [Info] [SEQ] AutoPrint step 5 Step_GlassAlign_Mark1Move — 완료 (3.41s)  ⟨R260914-173230⟩
                [17:32:38.022] [Error] [SEQ] AutoPrint step 7 Step_GlassAlign_Mark1Find — 실패 (0.08s): 마크1 을(를) 찾지 못했습니다  ⟨R260914-173230⟩
                [17:32:45.341] [Warning] [RUN] ■ R260914-173230 AutoPrint 실패 · 사이클 1 · 총 15.1s · 마지막 택트 15.1s  ⟨R260914-173230⟩
                """);

            var run = r.Runs.Single();
            Assert.Equal("실패", run.Outcome);
            Assert.Equal(15.1, run.TotalSec);
            Assert.Equal("PULSE_10_S800", run.Recipe);
            Assert.Equal("Print Run", run.Mode);
            Assert.Equal("step 7 Step_GlassAlign_Mark1Find", run.FailStep);
            Assert.Equal(1, run.Errors);

            Assert.Equal(3.41, r.Steps.Single(s => s.Number == 5).Max);
            Assert.Equal(1, r.Steps.Single(s => s.Number == 7).Failed);
            Assert.Contains(r.Findings, f => f.Title.StartsWith("자동 운전 1회") && f.Severity == "warn");
        }

        // 같은 정렬 완료 두 줄은 한 번만 센다
        [Fact]
        public void DuplicateAlignDone_CountedOnce()
        {
            var r = Analyze("""
                [17:32:39.843] [Success] [ALIGN] 정렬 완료 — 이동 ΔX +0.012 · ΔY -0.003 mm · 허용 오차 안  ⟨R1⟩
                [17:32:39.874] [Success] [ALIGN] 정렬 완료 — 이동 ΔX +0.012 · ΔY -0.003 mm · 허용 오차 안  ⟨R1⟩
                """.Replace("⟨R1⟩", "⟨R260914-1⟩"));
            var a = Assert.Single(r.Align);
            Assert.Equal(0.012, a.Dx);
            Assert.Equal(-0.003, a.Dy);
        }

        // 숫자만 다른 경고는 한 묶음이다
        [Fact]
        public void WarningsDifferingOnlyByNumbers_Grouped()
        {
            var r = Analyze("""
                [10:38:16.642] [WARN] [ComiEcat] Axis 1 알람 raw=0x0038 (bit3 ServoFault=1)
                [10:38:16.676] [WARN] [ComiEcat] Axis 2 알람 raw=0x0038 (bit3 ServoFault=1)
                """);
            Assert.Equal(2, Assert.Single(r.Groups).Count);
        }

        // 메니스커스 RUN 실패와 메모리 여유를 짚는다
        [Fact]
        public void FlagsMeniscusRunFailureAndLowMemory()
        {
            var r = Analyze("""
                [10:38:10.565] [INFO] [MEM] x86 · 천장 4GB · 사용 430MB · 여유 3460MB · 최대연속 2030MB · GC 2MB
                [10:38:40.575] [INFO] [MEM] 사용 2900MB · 여유 700MB · 최대연속 350MB · GC 17MB
                [10:54:09.126] [Warning] [MENISCUS] 목표압력 50.0Pa 과 RUN 을 보냈고 장비가 응답했지만 아무것도 반영되지 않았습니다(되읽기 0.0Pa).
                """);
            Assert.Equal(2, r.Memory.Count);
            Assert.Contains(r.Findings, f => f.Severity == "bad" && f.Title.Contains("최소 연속여유 350MB"));
            Assert.Contains(r.Findings, f => f.Title.Contains("메니스커스 RUN"));
        }

        // ── 알람 통계 ──────────────────────────────────────────────────

        private static AlarmRecord A(string code, string sev, string start, double? clearSec) =>
            new(code, code + " 이름", sev, DateTime.Parse(start), clearSec is null ? null : DateTime.Parse(start).AddSeconds(clearSec.Value));

        // 알람은 많이 뜬 순으로 묶고 해제된 건만 시간을 잰다
        [Fact]
        public void AlarmStats_ParetoOrder_TimesOnlyCleared()
        {
            var recs = new[]
            {
                A("SNS-EMO",       "Fatal",   "2026-09-10 10:00:00", 30),
                A("SNS-EMO",       "Fatal",   "2026-09-12 10:00:00", 90),
                A("SNS-EMO",       "Fatal",   "2026-09-14 10:00:00", null),   // 앱 종료로 해제 기록 없음
                A("MOT-SERVO-ON",  "Error",   "2026-09-14 11:00:00", 5),
                A("SEQ-OLD",       "Error",   "2026-08-01 11:00:00", 5),      // 기간 밖
            };
            var s = AlarmStats.Summarize(recs, new DateTime(2026, 9, 10), new DateTime(2026, 9, 14, 23, 0, 0));

            Assert.Equal(4, s.Total);
            Assert.Equal(1, s.Uncleared);
            Assert.Equal(5, s.Days);
            var emo = s.Codes[0];
            Assert.Equal(("SNS-EMO", 3, 2), (emo.Code, emo.Count, emo.Cleared));
            Assert.Equal(60, emo.AvgClearSec);
            Assert.Equal(90, emo.MaxClearSec);
            Assert.DoesNotContain(s.Codes, c => c.Code == "SEQ-OLD");

            // 빈 날도 자리를 갖는다
            Assert.Equal(5, s.Daily.Count);
            Assert.Equal(0, s.Daily.Single(d => d.Date == "2026-09-11").Fatal + s.Daily.Single(d => d.Date == "2026-09-11").Error);
            var d14 = s.Daily.Single(d => d.Date == "2026-09-14");
            Assert.Equal((1, 1), (d14.Fatal, d14.Error));
        }

        /// <summary>앱(AlarmRepository, Dapper)이 적은 DB 를 그대로 읽는다 — 시각이 TEXT 로 들어 있다.</summary>
        // 앱이 적은 알람 DB 를 읽어 리포트에 붙인다
        [Fact]
        public void AlarmStats_ReadsAppDbIntoReport()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"lra_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            string db = Path.Combine(dir, "AlarmHistory.db");
            try
            {
                using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        CREATE TABLE AlarmHistory (Id INTEGER PRIMARY KEY AUTOINCREMENT, AlarmCode TEXT, AlarmName TEXT,
                            Severity TEXT, StartTime DATETIME, EndTime DATETIME, IsAcknowledged INTEGER DEFAULT 0);
                        INSERT INTO AlarmHistory (AlarmCode, AlarmName, Severity, StartTime, EndTime)
                        VALUES ('SNS-EMO', '비상정지', 'Fatal', '2026-09-14 10:00:00.1234567', '2026-09-14 10:00:40.1234567'),
                               ('IO-VISION-DISCONNECT', '카메라 미연결', 'Warning', '2026-09-13 09:00:00', NULL);
                        """;
                    cmd.ExecuteNonQuery();
                }

                File.WriteAllText(Path.Combine(dir, "2026-09-14.txt"), "[10:00:00.000] [Info] [SYS] x\n");
                var opt = new LogReportOptions { AlarmHistoryDb = db };
                var sources = LogReportBuilder.Collect(new[] { dir }, opt);
                LogReportBuilder.Generate(sources, Path.Combine(dir, "r.html"), opt);

                var recs = AlarmStats.Read(db, new DateTime(2026, 9, 1))!;
                Assert.Equal(2, recs.Count);
                Assert.Equal(40, (recs.Single(r => r.Code == "SNS-EMO").End - recs.Single(r => r.Code == "SNS-EMO").Start)!.Value.TotalSeconds, 3);

                string html = File.ReadAllText(Path.Combine(dir, "r.html"));
                Assert.Contains("\"alarms\":{", html);
                File.Delete(db);   // 풀링 없이 열었으니 바로 지워져야 한다(zip 임시 파일 정리의 전제)
            }
            finally { Directory.Delete(dir, true); }
        }

        // 알람 DB 가 없거나 테이블이 없으면 null
        [Fact]
        public void AlarmStats_MissingDbOrTable_ReturnsNull()
        {
            Assert.Null(AlarmStats.Read(Path.Combine(Path.GetTempPath(), $"none_{Guid.NewGuid():N}.db"), DateTime.MinValue));
        }

        // ── 입력 고르기 ────────────────────────────────────────────────

        // 폴더와 zip 은 최근 날짜만 읽고 상한을 넘으면 오래된 날부터 뺀다
        [Fact]
        public void Collect_FolderAndZip_RecentDaysOnly_DropsOldestOverLimit()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"lr_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string line = "[10:00:00.000] [Info] [SYS] x\n";
                File.WriteAllText(Path.Combine(dir, "2026-09-12.txt"), line + new string('a', 3000));
                File.WriteAllText(Path.Combine(dir, "2026-09-13.txt"), line + new string('a', 3000));
                File.WriteAllText(Path.Combine(dir, "2026-09-14.txt"), line);
                File.WriteAllText(Path.Combine(dir, "2026-09-14_1.txt"), line);
                File.WriteAllText(Path.Combine(dir, "memo.txt"), line);   // 날짜 이름이 아니면 안 읽는다

                var two = LogReportBuilder.Collect(new[] { dir }, new LogReportOptions { Days = 2 });
                Assert.Equal(new[] { "2026-09-13.txt", "2026-09-14.txt", "2026-09-14_1.txt" }, two.Select(s => s.Name));

                var opt = new LogReportOptions { Days = 3, MaxBytes = 2000 };
                var capped = LogReportBuilder.Collect(new[] { dir }, opt);
                Assert.All(capped, s => Assert.Equal(new DateTime(2026, 9, 14), s.Day));   // 가장 최근 날은 남는다
                Assert.Equal("LogReport_2026-09-14.html", LogReportBuilder.DefaultFileName(capped));

                // [로그 압축] zip — logs/ 아래 항목을 풀지 않고 읽는다
                string zip = Path.Combine(dir, "pkg.zip");
                using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    var e = z.CreateEntry("logs/2026-09-14.txt");
                    using var w = new StreamWriter(e.Open());
                    w.Write("[10:00:00.000] [Warning] [MENISCUS] zip 안의 줄\n");
                }
                var fromZip = LogReportBuilder.Collect(new[] { zip }, new LogReportOptions());
                var zl = LogReader.Read(fromZip);
                Assert.Equal("zip 안의 줄", Assert.Single(zl).Msg.Replace("[MENISCUS] ", ""));

                string html = Path.Combine(dir, "out", "r.html");
                var result = LogReportBuilder.Generate(two, html, new LogReportOptions());
                string text = File.ReadAllText(html);
                Assert.DoesNotContain("/*__DATA__*/null", text);
                Assert.Equal(3, result.LineCount);   // 파일 3개 × 1줄
                Assert.Equal(3, result.FileCount);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
