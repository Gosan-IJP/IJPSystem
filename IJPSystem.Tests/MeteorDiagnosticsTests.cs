using System;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print.Meteor;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>PCC Fault Register 해석. 화면에 숫자만 띄우면 아무도 못 읽는다.</summary>
    public class PccFaultDecoderTests
    {
        // 정상이면 비어 있다
        [Fact]
        public void Healthy_IsEmpty()
            => Assert.Empty(PccFaultDecoder.Decode(0));

        // 헤드1 언더런은 bit3
        [Fact]
        public void Head1Underrun_IsBit3()
        {
            // 헤드 n 은 4비트씩 쓴다: +0 preload, +1 command, +2 integrity, +3 under-run
            var f = Assert.Single(PccFaultDecoder.Decode(1u << 3));

            Assert.Equal(3, f.Bit);
            Assert.Equal(1, f.HeadNumber);
            Assert.Equal(PccFaultType.FifoDataUnderrun, f.Type);
        }

        // 헤드번호는 1부터다
        [Fact]
        public void HeadNumbers_StartAtOne()
        {
            // 0부터 매기면 로그·매뉴얼의 Head1 과 한 칸씩 어긋난다.
            var f = Assert.Single(PccFaultDecoder.Decode(1u << 20));   // 헤드 6, +0

            Assert.Equal(6, f.HeadNumber);
            Assert.Equal(PccFaultType.PreloadIntegrityTest, f.Type);
        }

        // 헤드는 여섯까지만 본다
        [Fact]
        public void OnlyFirstSixHeadsDecoded()
        {
            // bit 24 이상은 헤드가 아니라 PLL 계통이다.
            var f = Assert.Single(PccFaultDecoder.Decode(1u << 24));

            Assert.Null(f.HeadNumber);
            Assert.Equal(PccFaultType.PllSystemClock, f.Type);
        }

        // 여러 비트를 모두 푼다
        [Fact]
        public void DecodesAllSetBits()
        {
            var list = PccFaultDecoder.Decode((1u << 1) | (1u << 27));

            Assert.Equal(2, list.Count);
            Assert.Contains(list, f => f.Type == PccFaultType.FifoCommandSequence);
            Assert.Contains(list, f => f.Type == PccFaultType.PllDdramClock);
        }

        // 상태비트는 Monitor 와 같은 형식으로 적는다
        [Fact]
        public void StatusBits_FormattedLikeMonitor()
            => Assert.Equal("0x22F0 0A00", PccFaultDecoder.FormatStatusBits(0x22F00A00));
    }

    /// <summary>엔진 로그 버퍼. 오류 표시는 줄 앞의 ***.</summary>
    public class EngineLogViewTests
    {
        // 별표 세개는 오류다
        [Fact]
        public void TripleAsterisk_IsError()
            => Assert.Equal(EngineLogSeverity.Error,
                            EngineLogView.Classify("*** KUSB write failed"));

        // 평범한 줄은 정보다
        [Fact]
        public void PlainLine_IsInfo()
            => Assert.Equal(EngineLogSeverity.Info,
                            EngineLogView.Classify("14:09:39,238 Wrote PCC:1, Hdc:5 Fwd X-offset = 600"));

        // 경고와 오류를 구분한다
        [Fact]
        public void DistinguishesWarningFromError()
        {
            Assert.Equal(EngineLogSeverity.Warning, EngineLogView.Classify("PCC1 warning: retry"));
            Assert.Equal(EngineLogSeverity.Error,   EngineLogView.Classify("PCC1 fault register 0x8"));
        }

        // 시각을 읽는다
        [Fact]
        public void ParsesTimestamp()
        {
            var t = EngineLogView.ParseTimestamp("14:09:39,238 PCC1 Firmware version: 0xed5acbdc");

            Assert.NotNull(t);
            Assert.Equal(14, t!.Value.Hour);
            Assert.Equal(238, t.Value.Millisecond);
        }

        // 시각이 없으면 null
        [Fact]
        public void NoTimestamp_IsNull()
            => Assert.Null(EngineLogView.ParseTimestamp("PrintEngine started"));

        // 오류목록은 전체목록의 필터다
        [Fact]
        public void ErrorList_IsFilterOfAll()
        {
            // 따로 모으면 한쪽에만 있는 줄이 생긴다.
            var v = new EngineLogView();
            v.Append("ok 1");
            v.Append("*** bad");
            v.Append("ok 2");

            Assert.Equal(3, v.All().Count);
            Assert.Equal("*** bad", Assert.Single(v.Errors()).Text);
            Assert.True(v.HasErrors);
        }

        // 용량을 넘으면 오래된 것부터 버린다
        [Fact]
        public void OverCapacity_DropsOldestFirst()
        {
            var v = new EngineLogView { Capacity = 3 };
            for (int i = 0; i < 10; i++) v.Append("line " + i);

            Assert.Equal(3, v.Count);
            Assert.Equal("line 7", v.All()[0].Text);
        }

        // 버린 줄의 오류는 카운트에서도 빠진다
        [Fact]
        public void DroppedErrors_RemovedFromCount()
        {
            // 안 빼면 오류를 다 흘려보낸 뒤에도 오류 표시등이 켜져 있다.
            var v = new EngineLogView { Capacity = 2 };
            v.Append("*** bad");
            v.Append("ok 1");
            v.Append("ok 2");

            Assert.False(v.HasErrors);
        }

        // 화면만 지운다
        [Fact]
        public void Clear_OnlyClearsView()
        {
            var v = new EngineLogView();
            v.Append("*** bad");
            v.Clear();

            Assert.Equal(0, v.Count);
            Assert.False(v.HasErrors);
        }

        // 없는 파일은 0줄
        [Fact]
        public void MissingFile_ReturnsNoLines()
            => Assert.Equal(0, new EngineLogView().LoadTail(@"C:\없는폴더\none.log"));

        // 파일 끝을 읽는다
        [Fact]
        public void ReadsFileTail()
        {
            string p = Path.Combine(Path.GetTempPath(), "ijp_log_" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllLines(p, new[] { "a", "b", "*** c" });
            try
            {
                var v = new EngineLogView();

                Assert.Equal(3, v.LoadTail(p));
                Assert.True(v.HasErrors);
            }
            finally { File.Delete(p); }
        }
    }

    /// <summary>로그 상세 항목 ↔ cfg 의 LogCtrlBits.</summary>
    public class PrintEngineLogModuleTests : IDisposable
    {
        private readonly string _dir;

        public PrintEngineLogModuleTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "ijp_lm_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        // 항목이 열넷이다
        [Fact]
        public void HasFourteenEntries()
            => Assert.Equal(14, PrintEngineLogModuleSettings.All.Count);

        // 십육진수와 십진수를 모두 받는다
        [Fact]
        public void AcceptsHexAndDecimal()
        {
            Assert.Equal(PrintEngineLogModules.Setup | PrintEngineLogModules.Commands,
                         PrintEngineLogModuleSettings.Parse("0x5"));
            Assert.Equal(PrintEngineLogModules.Setup | PrintEngineLogModules.Commands,
                         PrintEngineLogModuleSettings.Parse("5"));
        }

        // 값이 없으면 null
        [Fact]
        public void MissingValue_IsNull()
            => Assert.Null(PrintEngineLogModuleSettings.Parse("   "));

        // 무거운 항목을 가려낸다
        [Fact]
        public void FlagsHeavyEntries()
        {
            Assert.True(PrintEngineLogModuleSettings.IsHeavy(PrintEngineLogModules.WaveformData));
            Assert.False(PrintEngineLogModuleSettings.IsHeavy(PrintEngineLogModules.Setup));
        }

        // 값을 적는 형식은 0x 다
        [Fact]
        public void ValueFormat_IsHex()
            => Assert.Equal("0x5", PrintEngineLogModuleSettings.Format(
                   PrintEngineLogModules.Setup | PrintEngineLogModules.Commands));

        // 없으면 기본값을 쓴다
        [Fact]
        public void Missing_UsesDefault()
        {
            string p = Path.Combine(_dir, "a.cfg");
            File.WriteAllText(p, "[Test]\nLogToDisk = 1\n");

            Assert.Equal(PrintEngineLogModuleSettings.Default,
                         PrintEngineLogModuleSettings.Read(MeteorConfigFile.Load(p)));
        }

        // 저장하면 그 키만 바뀐다
        [Fact]
        public void Save_ChangesOnlyThatKey()
        {
            // 이 파일은 현장에서 손으로 편집한다 — 통째로 다시 쓰면 주석과 순서가 날아간다.
            string p = Path.Combine(_dir, "b.cfg");
            File.WriteAllText(p,
                "; 머리 주석\n[Test]\nLogToDisk = 1     ; 로그 파일로\nLogCtrlBits = 0x1 ; 예전 값\n\n[System]\nHeadType = \"EPSON_S3200\"\n");

            PrintEngineLogModuleSettings.Save(p, PrintEngineLogModules.Waveforms);

            string[] lines = File.ReadAllLines(p);
            Assert.Equal("; 머리 주석", lines[0]);
            Assert.Contains(lines, l => l.StartsWith("LogToDisk = 1"));
            Assert.Contains(lines, l => l.StartsWith("LogCtrlBits = 0x10"));
            Assert.Contains(lines, l => l.Contains("[System]"));
            Assert.Contains(lines, l => l.Contains("EPSON_S3200"));
        }

        // 줄 끝 주석을 살린다
        [Fact]
        public void Save_KeepsTrailingComment()
        {
            string p = Path.Combine(_dir, "c.cfg");
            File.WriteAllText(p, "[Test]\nLogCtrlBits = 0x1 ; 왜 이 값인지 적어 둔 것\n");

            PrintEngineLogModuleSettings.Save(p, PrintEngineLogModules.Setup);

            Assert.Contains("왜 이 값인지 적어 둔 것", File.ReadAllText(p));
        }

        // 키가 없으면 그 섹션 안에 넣는다
        [Fact]
        public void MissingKey_InsertedInSection()
        {
            string p = Path.Combine(_dir, "d.cfg");
            File.WriteAllText(p, "[Test]\nLogToDisk = 1\n\n[System]\nHeadType = \"X\"\n");

            PrintEngineLogModuleSettings.Save(p, PrintEngineLogModules.Setup);

            string[] lines = File.ReadAllLines(p);
            int keyLine = Array.FindIndex(lines, l => l.StartsWith("LogCtrlBits"));
            int sysLine = Array.FindIndex(lines, l => l.Contains("[System]"));

            Assert.True(keyLine > 0);
            Assert.True(keyLine < sysLine, "다른 섹션으로 넘어가 버렸다");
        }

        // 섹션이 없으면 만든다
        [Fact]
        public void MissingSection_IsCreated()
        {
            string p = Path.Combine(_dir, "e.cfg");
            File.WriteAllText(p, "[System]\nHeadType = \"X\"\n");

            PrintEngineLogModuleSettings.Save(p, PrintEngineLogModules.Setup);

            var cfg = MeteorConfigFile.Load(p);
            Assert.Equal(PrintEngineLogModules.Setup, PrintEngineLogModuleSettings.Read(cfg));
            Assert.Equal("X", cfg.HeadType);
        }

        // 저장한 값을 다시 읽는다
        [Fact]
        public void SavedValue_ReadsBack()
        {
            string p = Path.Combine(_dir, "f.cfg");
            File.WriteAllText(p, "[Test]\nLogCtrlBits = 0x0\n");

            var picked = PrintEngineLogModules.Setup | PrintEngineLogModules.Waveforms |
                         PrintEngineLogModules.PccConnection;
            PrintEngineLogModuleSettings.Save(p, picked);

            Assert.Equal(picked, PrintEngineLogModuleSettings.Read(MeteorConfigFile.Load(p)));
        }

        // 임시파일을 남기지 않는다
        [Fact]
        public void Save_LeavesNoTempFile()
        {
            string p = Path.Combine(_dir, "g.cfg");
            File.WriteAllText(p, "[Test]\n");

            PrintEngineLogModuleSettings.Save(p, PrintEngineLogModules.Setup);

            Assert.False(File.Exists(p + ".tmp"));
        }

        // 로그 파일 경로는 cfg 폴더 기준이다
        [Fact]
        public void LogFilePath_RelativeToCfgFolder()
        {
            string p = Path.Combine(_dir, "h.cfg");
            File.WriteAllText(p, "[Test]\nLogToDisk = 1\nLogFile = \"PrintEngine.Log\"\n");

            var cfg = MeteorConfigFile.Load(p);

            Assert.True(cfg.LogToDisk);
            Assert.Equal(Path.Combine(_dir, "PrintEngine.Log"), cfg.LogFilePath);
        }

        // 로그를 안 쓰는 설정도 읽는다
        [Fact]
        public void ReadsConfigWithLoggingDisabled()
        {
            // LogToDisk = 0 이면 파일이 아예 안 생긴다 — 화면이 "파일 없음"과 구분해야 한다.
            string p = Path.Combine(_dir, "i.cfg");
            File.WriteAllText(p, "[Test]\nLogToDisk = 0\nLogFile = \"PrintEngine.Log\"\n");

            Assert.False(MeteorConfigFile.Load(p).LogToDisk);
        }
    }
}
