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

        // 쓴 값과 읽은 상태를 원시값 그대로 남긴다 — 원격 판단의 유일한 근거다
        [Fact]
        public void DescribeStop_CarriesRawValues()
        {
            var cfg = new DmdConfig();
            ushort raw = cfg.ToRaw(-0.15);   // -150Pa
            string msg = MeniscusStateMachine.DescribeStop(-0.15, raw, 0, 0, cfg);

            Assert.Contains($"1번={raw}", msg);     // 쓴 SV
            Assert.Contains("0번=1", msg);          // 보낸 RUN
            Assert.Contains("50번=0", msg);         // 읽은 RUN 상태
            Assert.Contains("52번=0", msg);         // 읽은 에러 상태
        }

        /// <summary>
        /// ★52번을 "SV 되읽기" 로 알던 시절에는, 정상(0)을 "쓰기가 안 들어갔다" 로 읽어
        /// 늘 LOCAL/REMOTE 를 지목했다. 10호기에는 그런 스위치가 아예 없어 하루를 헤맸다
        /// (2026-09-21). 확인할 길이 없는 것을 단정하지 않는 것이 이 문구의 요건이다.
        /// </summary>
        [Fact]
        public void DescribeStop_DoesNotBlameRemoteWrite()
        {
            var cfg = new DmdConfig();
            string msg = MeniscusStateMachine.DescribeStop(-0.15, cfg.ToRaw(-0.15), 0, 0, cfg);

            Assert.DoesNotContain("LOCAL", msg);
            Assert.DoesNotContain("되읽기 0.0Pa", msg);
            Assert.Contains("write-only", msg);     // 확인할 수 없다는 사실을 밝힌다
        }

        /// <summary>
        /// 남은 갈래를 <b>둘 다</b> 적어야 한다. 한쪽만 적으면 그쪽만 뒤지게 된다 —
        /// 실제로 "장비 조건" 만 짚다가, 쓰기 주소가 확인된 적 없다는 사실을 놓치고 있었다
        /// (2026-09-22 10호기: PV 는 정상인데 RUN 만 안 걸렸다).
        /// </summary>
        [Fact]
        public void DescribeStop_NamesBothRemainingBranches()
        {
            var cfg = new DmdConfig();
            string msg = MeniscusStateMachine.DescribeStop(-0.05, cfg.ToRaw(-0.05), 0, 0, cfg);

            Assert.Contains("인터록", msg);                       // ① 장비 조건
            Assert.Contains($"{cfg.ControlAddress}번이", msg);    // ② 쓰기 주소 자체
            Assert.Contains("FC06 은 주소가 틀려도", msg);        // 응답 ≠ 확인
        }

        /// <summary>
        /// 쓰기 검증으로 갈래가 지워졌으면 <b>지워진 갈래를 다시 말하면 안 된다</b>.
        /// 그대로 두면 현장에서 이미 배제된 쪽(주소)을 또 뒤진다(2026-09-22 10호기).
        /// </summary>
        [Fact]
        public void DescribeStop_WhenWriteVerified_DropsAddressBranch()
        {
            var cfg = new DmdConfig();
            string msg = MeniscusStateMachine.DescribeStop(
                -0.04, cfg.ToRaw(-0.04), 0, 0, cfg,
                writeVerified: true, probeNote: "없는 주소 512 에 0 쓰기 → 거절(예외2)");

            Assert.Contains("명령은 장비에 닿고 있습니다", msg);
            Assert.Contains("진공원", msg);                   // 이제 봐야 할 곳
            Assert.DoesNotContain("남은 갈래는 둘", msg);     // 지워진 갈래를 다시 말하지 않는다
            Assert.Contains("512", msg);                      // 근거를 같이 남긴다
        }

        /// <summary>반대로 아무 주소나 받는 장비면, 응답이 증거가 아님을 분명히 해야 한다.</summary>
        [Fact]
        public void DescribeStop_WhenWriteNotVerified_PointsAtAddress()
        {
            var cfg = new DmdConfig();
            string msg = MeniscusStateMachine.DescribeStop(
                -0.04, cfg.ToRaw(-0.04), 0, 0, cfg, writeVerified: false);

            Assert.Contains("없는 주소에도 정상 응답", msg);
            Assert.Contains("정말 RUN 인지", msg);
            Assert.DoesNotContain("남은 갈래는 둘", msg);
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
            Assert.Equal(52, cfg.ErrorStateAddress);      // 에러 상태 (SV 되읽기가 아니다)
        }

        /// <summary>
        /// 현장 파일에 남아 있는 옛 이름(<c>SetpointReadAddress</c>)도 계속 읽혀야 한다.
        /// 주소값은 그대로 52 이고 <b>의미만</b> 바뀌었으므로, 설정을 못 읽어 0 으로 떨어지면
        /// 에러 상태를 엉뚱한 주소에서 읽는다.
        /// </summary>
        [Fact]
        public void LegacySetpointReadAddressKey_StillMapsToErrorState()
        {
            string json = """
                { "ComPort": "COM8", "UnitId": 3, "SetpointReadAddress": 52 }
                """;

            var cfg = System.Text.Json.JsonSerializer.Deserialize<DmdConfig>(
                json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

            Assert.Equal(52, cfg.ErrorStateAddress);
        }
    }
}
