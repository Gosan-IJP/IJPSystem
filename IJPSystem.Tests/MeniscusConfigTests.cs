using System;
using System.IO;
using IJPSystem.Platform.Domain.Models.Config;
using IJPSystem.Platform.Infrastructure.Config;
using IJPSystem.Platform.Infrastructure.Devices.Meniscus;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 메니스커스(DMD) 설정이 AppConfig 에서 MeniscusConfig.json 으로 옮겨 간 것에 대한 고정.
    ///
    /// <para>
    /// 여기서 지키는 것은 <b>하위호환</b>이다. 제어 PC 의 AppConfig.json 에는 이미 COM 포트가
    /// 현장 값으로 들어 있어서, 파일이 없다고 코드 기본값으로 떨어지면 배포 직후 조용히
    /// 연결이 끊긴다 — 로그만 보고는 "장비가 안 붙네" 로만 보인다.
    /// </para>
    /// </summary>
    public class MeniscusConfigTests
    {
        private static string WriteTemp(string json)
        {
            string path = Path.Combine(Path.GetTempPath(), $"meni_{Guid.NewGuid():N}.json");
            File.WriteAllText(path, json);
            return path;
        }

        // 파일이 없으면 null 이라 호출부가 폴백할 수 있다
        [Fact]
        public void MissingFile_ReturnsNullForCallerFallback()
        {
            var cfg = new ConfigLoader().LoadMeniscusConfig(
                Path.Combine(Path.GetTempPath(), $"없는파일_{Guid.NewGuid():N}.json"));

            Assert.Null(cfg);
        }

        // 시리얼과 레지스터를 파일에서 읽는다
        [Fact]
        public void ReadsSerialAndRegistersFromFile()
        {
            string path = WriteTemp("""
                {
                  "ComPort": "COM6", "BaudRate": 19200,
                  "Parity": 2, "DataBits": 8, "StopBits": 2, "TimeoutMs": 500,
                  "UnitId": 3,
                  "PressureReadAddress": 16, "PressureSetAddress": 272, "ControlAddress": 273,
                  "PressureScale": 0.01, "PressureOffset": -100.0
                }
                """);
            try
            {
                var cfg = new ConfigLoader().LoadMeniscusConfig(path);

                Assert.NotNull(cfg);
                Assert.Equal("COM6", cfg!.ComPort);
                Assert.Equal(19200, cfg.BaudRate);
                Assert.Equal(System.IO.Ports.Parity.Even, cfg.Parity);
                Assert.Equal(System.IO.Ports.StopBits.Two, cfg.StopBits);
                Assert.Equal(500, cfg.TimeoutMs);
                Assert.Equal(3, cfg.UnitId);

                // 레지스터를 빌드 없이 고칠 수 있어야 한다 — 주소·스케일이 아직 미검증이다.
                Assert.Equal(16, cfg.PressureReadAddress);
                Assert.Equal(272, cfg.PressureSetAddress);
                Assert.Equal(273, cfg.ControlAddress);
                Assert.Equal(0.01, cfg.PressureScale);
                Assert.Equal(-100.0, cfg.PressureOffset);
            }
            finally { File.Delete(path); }
        }

        // 주석 키는 무시하고 적힌 값만 덮어쓴다
        [Fact]
        public void IgnoresCommentKeys_OverridesOnlyGivenValues()
        {
            string path = WriteTemp("""
                { "_comment1": "설명", "ComPort": "COM9" }
                """);
            try
            {
                var cfg = new ConfigLoader().LoadMeniscusConfig(path);

                Assert.Equal("COM9", cfg!.ComPort);
                Assert.Equal(9600, cfg.BaudRate);        // 안 적은 값은 기본값 유지
                Assert.Equal(1, cfg.UnitId);
            }
            finally { File.Delete(path); }
        }

        // ── DriverMode.Meniscus 하위호환 ──────────────────────────────────────
        // 판정 규칙은 PatternPrintViewModel.MeniscusEnabled 에 있지만 그 화면은 IO/모션이
        // 붙어야 만들어져 테스트에서 세울 수 없다. 규칙 자체를 여기 옮겨 적어 고정한다.
        private static bool Enabled(AppSettings cfg)
        {
            string mode = cfg.DriverMode?.Meniscus ?? "";
            return string.IsNullOrWhiteSpace(mode)
                 ? cfg.MeniscusEnabled
                 : mode.Trim().Equals("Dmd", StringComparison.OrdinalIgnoreCase);
        }

        // DriverMode 가 있으면 그것을 따른다
        [Theory]
        [InlineData("Dmd", true)]
        [InlineData("dmd", true)]
        [InlineData("Virtual", false)]
        [InlineData("None", false)]
        public void DriverMode_WhenPresent_IsUsed(string mode, bool expected)
        {
            var cfg = new AppSettings { MeniscusEnabled = !expected };   // 옛 키는 반대로 둬 본다
            cfg.DriverMode.Meniscus = mode;

            Assert.Equal(expected, Enabled(cfg));
        }

        // DriverMode 가 비어 있으면 옛 키를 따른다
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DriverMode_WhenEmpty_UsesLegacyKey(bool legacy)
        {
            var cfg = new AppSettings { MeniscusEnabled = legacy };
            cfg.DriverMode.Meniscus = "";

            Assert.Equal(legacy, Enabled(cfg));
        }

        /// <summary>기본 AppSettings 는 꺼져 있어야 한다 — 설정 없는 장비에서 COM 을 열면 안 된다.</summary>
        // 기본값은 연결하지 않는다
        [Fact]
        public void Default_DoesNotConnect()
        {
            Assert.False(Enabled(new AppSettings()));
            Assert.Equal("", new AppSettings().DriverMode.Meniscus);
        }

        // ── 단위 변환 ────────────────────────────────────────────────────
        //
        // 장비 레지스터는 0.1Pa 단위이고 바깥 규약은 kPa 다. 스케일 하나가 틀어지면
        // 13.8Pa 가 13,800Pa 로 보이는데, 통신이 멀쩡하니 아무 에러도 안 난다
        // — 실제로 11호기에서 그렇게 떴다(2026-09-08). 장비 없이 여기서 잡는다.

        /// <summary>랩뷰 맵 기준: 레지스터 1 = 0.1Pa.</summary>
        // 레지스터를 kPa 로 읽는다
        [Theory]
        [InlineData(0,     0.0)]        // 0
        [InlineData(500,   0.05)]       // 50Pa  = 0.050kPa
        [InlineData(138,   0.0138)]     // 13.8Pa — 11호기 관측값
        [InlineData(10000, 1.0)]        // 1000Pa = 1kPa
        public void RegisterToKpa(int raw, double expectedKpa)
            => Assert.Equal(expectedKpa, new DmdConfig().ToPressure((ushort)raw), 6);

        /// <summary>목표압력은 10배 정수로 써 넣는다(SV ÷10).</summary>
        // kPa 를 레지스터로 쓴다
        [Theory]
        [InlineData(0.05, 500)]
        [InlineData(1.0,  10000)]
        public void KpaToRegister(double kpa, int expectedRaw)
            => Assert.Equal((ushort)expectedRaw, new DmdConfig().ToRaw(kpa));

        /// <summary>음압도 다뤄야 한다 — 메니스커스는 보통 음압으로 잡는다.</summary>
        // 음압은 부호가 유지된다
        [Fact]
        public void NegativePressure_KeepsSign()
        {
            var cfg = new DmdConfig();
            ushort raw = cfg.ToRaw(-0.2);                 // -200Pa
            Assert.Equal(-0.2, cfg.ToPressure(raw), 6);   // 왕복해도 부호가 살아 있어야 한다
        }

        // ── RUN 이 안 먹을 때 원인 가르기 ─────────────────────────────────
        // 원격으로 로그만 받아 판단해야 한다(2026-09-14 10호기). 문구가 갈래를 틀리게 짚으면
        // 현장 사람이 엉뚱한 곳(주소·배선)을 다시 뒤진다.

        // 목표 0Pa 면 가를 수 없다고 말한다
        [Fact]
        public void DescribeStop_ZeroTarget_SaysIndistinguishable()
        {
            var cfg = new DmdConfig();
            string msg = MeniscusStateMachine.DescribeStop(0, 0, 0, 0, 0, cfg);
            Assert.Contains("0 이 아닌", msg);
            Assert.Contains("50번=0", msg);
        }

        // SV 가 되읽히면 장비 쪽이라고 짚는다
        [Fact]
        public void DescribeStop_SvEchoed_PointsToDevice()
        {
            var cfg = new DmdConfig();
            ushort raw = cfg.ToRaw(-0.15);   // -150Pa
            string msg = MeniscusStateMachine.DescribeStop(-0.15, cfg.ToPressure(raw), raw, 0, raw, cfg);
            Assert.Contains("장비에 들어갔지만", msg);
            Assert.Contains("장비 쪽", msg);
        }

        // SV 가 안 되읽히면 원격 쓰기 거부로 짚는다
        [Fact]
        public void DescribeStop_SvNotEchoed_PointsToRemoteWriteRejected()
        {
            var cfg = new DmdConfig();
            ushort raw = cfg.ToRaw(-0.15);
            string msg = MeniscusStateMachine.DescribeStop(-0.15, 0, raw, 0, 0, cfg);
            Assert.Contains("LOCAL/REMOTE", msg);
            Assert.Contains($"1번={raw}", msg);
        }

        /// <summary>
        /// 기본 주소가 랩뷰 맵과 같아야 한다. 읽기와 쓰기가 <b>다른 주소</b>이고
        /// 쓰기 쪽(0·1)은 write-only 라, 이 값이 흐트러지면 읽기 스윕으로는 되찾을 수 없다.
        /// </summary>
        // 기본 주소는 랩뷰 맵과 같다
        [Fact]
        public void DefaultAddresses_MatchLabViewMap()
        {
            var cfg = new DmdConfig();
            Assert.Equal(51, cfg.PressureReadAddress);    // PV
            Assert.Equal(1,  cfg.PressureSetAddress);     // SV 쓰기 (write-only)
            Assert.Equal(0,  cfg.ControlAddress);         // RUN/STOP 쓰기 (write-only)
            Assert.Equal(50, cfg.RunStateAddress);        // RUN/STOP 상태
            Assert.Equal(52, cfg.SetpointReadAddress);    // SV 되읽기
        }
    }
}
