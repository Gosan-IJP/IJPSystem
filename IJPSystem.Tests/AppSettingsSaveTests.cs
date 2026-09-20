using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using IJPSystem.Platform.Infrastructure.Config;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// AppConfig.json 저장이 파일을 망가뜨리지 않는가.
    ///
    /// <para>레시피 화면의 [도어 사용] 토글은 AppSettings 를 통째로 직렬화해 AppConfig.json 을
    /// 덮어쓴다. 예전에는 ① 모르는 키(<c>_comment</c>)가 전부 사라지고 ② 한글이 \uXXXX 로
    /// escape 돼, 토글 한 번에 DriverMode 의미·호기 적는 법 같은 설명이 날아갔다(2026-09-19).</para>
    /// </summary>
    public class AppSettingsSaveTests : IDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), $"appcfg_{Guid.NewGuid():N}.json");

        public void Dispose()
        {
            try { File.Delete(_path); } catch { }
        }

        private static string RepoRoot()
            => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\"));

        /// <summary>실제 저장소의 AppConfig.json 을 복사해 도어 토글 저장을 흉내 낸다.</summary>
        private (string before, string after) ToggleDoorOnRealConfig()
        {
            File.Copy(Path.Combine(RepoRoot(), "Config", "AppConfig.json"), _path);
            string before = File.ReadAllText(_path);

            var loader = new ConfigLoader();
            var cfg = loader.LoadAppSettings(_path);
            cfg.IsDoorCheckEnabled = !cfg.IsDoorCheckEnabled;
            loader.SaveAppSettings(_path, cfg);

            return (before, File.ReadAllText(_path));
        }

        // 도어 토글 저장 뒤에도 _comment 설명이 모두 남는다
        [Fact]
        public void DoorToggleSave_KeepsEveryCommentKey()
        {
            var (before, after) = ToggleDoorOnRealConfig();

            var keys = Regex.Matches(before, "\"(_comment[^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(keys);                 // 전제: 실제 파일에 설명이 있다
            Assert.All(keys, k => Assert.Contains($"\"{k}\"", after));
        }

        // 한글이 escape 되지 않고 읽히는 채로 남는다
        [Fact]
        public void DoorToggleSave_KeepsKoreanReadable()
        {
            var (_, after) = ToggleDoorOnRealConfig();

            Assert.Contains("호기", after);
            Assert.DoesNotMatch(@"\\u[0-9A-Fa-f]{4}", after);
        }

        // 계산으로 만드는 값은 파일에 끼어들지 않는다
        [Fact]
        public void DoorToggleSave_DoesNotWriteComputedProperties()
        {
            var (_, after) = ToggleDoorOnRealConfig();

            Assert.DoesNotContain("MachineNoText", after);
            Assert.DoesNotContain("HasLegacyMeniscusKeys", after);
        }

        // 설정값 자체는 저장되고 다시 읽힌다
        [Fact]
        public void DoorToggleSave_RoundTripsTheValue()
        {
            var (before, _) = ToggleDoorOnRealConfig();
            bool original = new ConfigLoader().LoadAppSettings(
                Path.Combine(RepoRoot(), "Config", "AppConfig.json")).IsDoorCheckEnabled;

            Assert.Equal(!original, new ConfigLoader().LoadAppSettings(_path).IsDoorCheckEnabled);
            Assert.NotEmpty(before);
        }
    }
}
