using System;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print.Meteor;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// Meteor 엔진 설정(.cfg) 읽기.
    ///
    /// <para>이 파일은 <b>우리가 만드는 파일이 아니다</b> — Meteor 설치가 관리한다.
    /// 화면은 "PCC 가 실제로 무엇을 읽는지"를 보여 주는 것이 목적이라, 잘못 읽으면
    /// 멀쩡한 설정을 틀렸다고 표시하게 된다.</para>
    /// </summary>
    public class MeteorConfigFileTests : IDisposable
    {
        private readonly string _dir;

        public MeteorConfigFileTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "ijp_cfg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string Write(string name, string text)
        {
            string p = Path.Combine(_dir, name);
            File.WriteAllText(p, text);
            return p;
        }

        private const string Sample = """
            ; Default PCCE configuration file for the Epson S3200 head.
            [Encoder]
            PrintClock          = 0     ; 0 = External Encoder
            Multiplier          = 3     ; Encoder multiplier
            Divider             = 127   ; Encoder divider
            Quadrature          = 1     ; Encoder is quadrature

            [System]
            PccType             = "PCC2E" ; PCC2E or PCCE
            HeadType            = "EPSON_S3200"

            [Planes]
            PlanesPerHdc        = 1
            Plane1              = 1:1

            [EPSON_S3200]
            Xdpi                = 600
            BitsPerPixel        = 2
            Waveform1           = "Waveform\Epson\S3200\TestS3200_Waveform.ComA" ; Default
            Waveform2           = "Waveform\Epson\S3200\Second.ComA"

            [DefaultParameterValues]
            WaveformFileIdx       = 2

            [Ethernet]
            Adapter1                = "PCC-E Network"
            ; Adapter2              = "Local Area Connection"
            """;

        // 없는 파일도 예외가 아니다
        [Fact]
        public void MissingFile_DoesNotThrow()
        {
            var cfg = MeteorConfigFile.Load(Path.Combine(_dir, "nope.cfg"));

            Assert.False(cfg.Exists);
            Assert.Empty(cfg.Waveforms);
            Assert.Equal("", cfg.HeadType);
        }

        // 빈 경로도 예외가 아니다
        [Fact]
        public void EmptyPath_DoesNotThrow()
            => Assert.False(MeteorConfigFile.Load("").Exists);

        // 따옴표와 주석을 벗긴다
        [Fact]
        public void StripsQuotesAndComments()
        {
            var cfg = MeteorConfigFile.Load(Write("a.cfg", Sample));

            Assert.Equal("PCC2E", cfg.PccType);
            Assert.Equal("EPSON_S3200", cfg.HeadType);
            Assert.Equal("PCC-E Network", cfg.EthernetAdapter);
        }

        // 주석만 있는 줄은 설정이 아니다
        [Fact]
        public void CommentOnlyLine_IsNotSetting()
        {
            // "; Adapter2 = ..." 를 값으로 읽으면 없는 어댑터를 있다고 표시한다.
            var cfg = MeteorConfigFile.Load(Write("b.cfg", Sample));

            Assert.Equal("", cfg.Get("Ethernet", "Adapter2"));
        }

        // 헤드 설정은 헤드이름 섹션에서 읽는다
        [Fact]
        public void HeadSettings_ReadFromHeadNameSection()
        {
            // [EPSON_S3200] — 헤드를 바꾸면 섹션 이름도 바뀐다.
            var cfg = MeteorConfigFile.Load(Write("c.cfg", Sample));

            Assert.Equal(600, cfg.Xdpi);
            Assert.Equal(2, cfg.BitsPerPixel);
        }

        // 계조는 비트수의 거듭제곱이다
        [Fact]
        public void GrayLevels_ArePowerOfBits()
        {
            // BPP 2 → 4단계(GL0~GL3). 파형 화면의 GL 배정표 칸 수와 같아야 한다.
            var cfg = MeteorConfigFile.Load(Write("d.cfg", Sample));

            Assert.Equal(4, cfg.GreyLevels);
        }

        // 파형 목록을 번호와 함께 읽는다
        [Fact]
        public void ReadsWaveformListWithIndices()
        {
            var cfg = MeteorConfigFile.Load(Write("e.cfg", Sample));
            var list = cfg.Waveforms;

            Assert.Equal(2, list.Count);
            Assert.Equal(1, list[0].Index);
            Assert.Equal("TestS3200_Waveform", list[0].Name);
            Assert.Equal("Second", list[1].Name);
        }

        // 기본 파형은 WaveformFileIdx 가 정한다
        [Fact]
        public void DefaultWaveform_FromWaveformFileIdx()
        {
            // 헤드는 레시피가 아니라 이 번호로 파형을 고른다 — 1번을 기본으로 못 박으면 안 된다.
            var cfg = MeteorConfigFile.Load(Write("f.cfg", Sample));

            Assert.False(cfg.Waveforms[0].IsDefault);
            Assert.True(cfg.Waveforms[1].IsDefault);
        }

        // 파형 경로는 cfg 폴더 기준으로 푼다
        [Fact]
        public void WaveformPath_ResolvedFromCfgFolder()
        {
            string cfgPath = Write("g.cfg", Sample);
            var w = MeteorConfigFile.Load(cfgPath).Waveforms[0];

            Assert.Equal(
                Path.GetFullPath(Path.Combine(_dir, @"Waveform\Epson\S3200\TestS3200_Waveform.ComA")),
                w.FullPath);
        }

        // 없는 파형은 없다고 표시한다
        [Fact]
        public void MissingWaveform_MarkedMissing()
        {
            // 목록에 적혀 있어도 파일이 없으면 헤드는 그 파형을 못 쓴다.
            var cfg = MeteorConfigFile.Load(Write("h.cfg", Sample));

            Assert.All(cfg.Waveforms, w => Assert.False(w.Exists));
        }

        // 있는 파형은 있다고 표시한다
        [Fact]
        public void ExistingWaveform_MarkedPresent()
        {
            string cfgPath = Write("i.cfg", Sample);
            string full = Path.Combine(_dir, @"Waveform\Epson\S3200\TestS3200_Waveform.ComA");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "[generic]");

            Assert.True(MeteorConfigFile.Load(cfgPath).Waveforms[0].Exists);
        }

        // 원문을 그대로 보관한다
        [Fact]
        public void KeepsRawText()
        {
            // 화면이 우리가 못 읽은 항목까지 보여 줄 수 있어야 한다 — 요약만 남기면
            // "화면에 안 뜨니 설정이 없다" 는 오해가 생긴다.
            var cfg = MeteorConfigFile.Load(Write("j.cfg", Sample));

            Assert.Equal(Sample, cfg.RawText);
        }

        // 실제 배포 파일을 읽는다
        [Fact]
        public void ReadsShippedFile()
        {
            // 저장소에 들어 있는 진짜 파일 — 형식이 바뀌면 여기서 먼저 걸린다.
            string p = Path.Combine(RepoRoot(), "Config", "PccE", "DefaultEpsonS3200_PccE.cfg");
            if (!File.Exists(p)) return;   // 배포본에 따라 없을 수 있다

            var cfg = MeteorConfigFile.Load(p);

            Assert.Equal("PCC2E", cfg.PccType);
            Assert.Equal("EPSON_S3200", cfg.HeadType);
            Assert.Equal(4, cfg.GreyLevels);
            Assert.Equal(600, cfg.Xdpi);
            Assert.Single(cfg.Waveforms);
            Assert.True(cfg.Waveforms[0].IsDefault);
        }

        /// <summary>
        /// 두 cfg 의 <c>Adapter1</c>·<c>PccType</c> 은 <b>같아야 한다</b>.
        ///
        /// <para>이 둘은 헤드가 아니라 <b>이 제어 PC 의 배선</b>을 적은 값이다. 헤드를 바꾸느라
        /// cfg 를 갈아 끼웠는데 어댑터 이름이 다르면 <b>PCC 가 아예 안 붙는다</b>(PCCsPresent=0).
        /// 벤더 샘플을 그대로 들여올 때 실제로 그랬다 — S3200 샘플은 "PCC-E Network" 였다
        /// (2026-09-29).</para>
        /// </summary>
        [Fact]
        public void BothShippedCfgs_AgreeOnAdapterAndPccType()
        {
            string s800  = Path.Combine(RepoRoot(), "Config", "PccE", "DefaultEpsonS800_PccE.cfg");
            string s3200 = Path.Combine(RepoRoot(), "Config", "PccE", "DefaultEpsonS3200_PccE.cfg");
            if (!File.Exists(s800) || !File.Exists(s3200)) return;   // 배포본에 따라 없을 수 있다

            var a = MeteorConfigFile.Load(s800);
            var b = MeteorConfigFile.Load(s3200);

            Assert.Equal(a.EthernetAdapter, b.EthernetAdapter);
            Assert.Equal(a.PccType,         b.PccType);
        }

        private static string RepoRoot()
            => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\"));
    }
}
