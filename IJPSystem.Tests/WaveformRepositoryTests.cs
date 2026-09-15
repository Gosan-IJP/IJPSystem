using System;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print.Waveform;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 파형 저장소 — 목록 · 가져오기 · 삭제 · 이름 변경 · 기본값.
    ///
    /// <para>여기서 지키려는 것은 하나다: <b>파형은 파일 묶음(.ComA/.ComB/.Vst)</b>이라
    /// 모든 조작이 묶음 전체에 걸려야 한다. ComA 만 옮기면 목록에는 그대로 보이는데
    /// 로드할 때가 되어서야 짝이 없다는 걸 알게 된다.</para>
    /// </summary>
    public class WaveformRepositoryTests : IDisposable
    {
        private readonly string _dir;

        public WaveformRepositoryTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "ijp_wf_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string Make(string name, params string[] exts)
        {
            foreach (string ext in exts)
                File.WriteAllText(Path.Combine(_dir, name + ext), $"{name}{ext}");
            return Path.Combine(_dir, name + exts[0]);
        }

        private WaveformRepository Repo() => new(_dir);

        // List ComA 가 있는 것만 한 항목으로 센다
        [Fact]
        public void List_CountsOnlyEntriesWithComA()
        {
            Make("A", ".ComA", ".ComB");
            Make("B", ".ComA");
            Make("혼자ComB", ".ComB");          // 대표 파일이 없으면 목록에 안 나온다

            var list = Repo().List();

            Assert.Equal(new[] { "A", "B" }, list.Select(e => e.Name));
            Assert.True(list[0].HasComB);
            Assert.False(list[1].HasComB);
            Assert.Equal(new[] { 1, 2 }, list.Select(e => e.Index));
        }

        // BasePath 는 확장자가 없다 레시피에 적는 형식과 같다
        [Fact]
        public void BasePath_HasNoExtension_SameAsRecipeFormat()
        {
            Make("PULSE_Small", ".ComA");

            var e = Repo().List().Single();

            Assert.Equal(Path.Combine(_dir, "PULSE_Small"), e.BasePath);
            Assert.True(File.Exists(e.BasePath + ".ComA"));
        }

        // Import 는 고른 파일이 ComB 여도 짝을 모두 가져온다
        [Fact]
        public void Import_ComBSelected_ImportsWholePair()
        {
            string src = Path.Combine(Path.GetTempPath(), "ijp_src_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(src);
            try
            {
                File.WriteAllText(Path.Combine(src, "밖에있는.ComA"), "a");
                File.WriteAllText(Path.Combine(src, "밖에있는.ComB"), "b");

                var e = Repo().Import(Path.Combine(src, "밖에있는.ComB"));

                Assert.Equal("밖에있는", e.Name);
                Assert.True(e.HasComB);
                Assert.True(File.Exists(Path.Combine(_dir, "밖에있는.ComA")));
                Assert.True(File.Exists(Path.Combine(_dir, "밖에있는.ComB")));
            }
            finally { Directory.Delete(src, recursive: true); }
        }

        // Import 는 같은 이름이 있으면 덮어쓰지 않고 새 이름을 만든다
        [Fact]
        public void Import_NameExists_CreatesNewNameInsteadOfOverwrite()
        {
            Make("겹침", ".ComA");

            string src = Path.Combine(Path.GetTempPath(), "ijp_src_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(src);
            try
            {
                File.WriteAllText(Path.Combine(src, "겹침.ComA"), "새 내용");

                var e = Repo().Import(Path.Combine(src, "겹침.ComA"));

                Assert.Equal("겹침_2", e.Name);
                Assert.Equal("겹침.ComA", File.ReadAllText(Path.Combine(_dir, "겹침.ComA")));  // 원본 그대로
            }
            finally { Directory.Delete(src, recursive: true); }
        }

        // Rename 은 묶음 전체를 옮긴다
        [Fact]
        public void Rename_MovesWholeSet()
        {
            Make("옛이름", ".ComA", ".ComB", ".Vst");
            var repo = Repo();

            var e = repo.Rename(repo.List().Single(), "새이름");

            Assert.Equal("새이름", e.Name);
            foreach (string ext in WaveformRepository.Extensions)
            {
                Assert.True(File.Exists(Path.Combine(_dir, "새이름" + ext)), ext + " 가 안 옮겨졌다");
                Assert.False(File.Exists(Path.Combine(_dir, "옛이름" + ext)), ext + " 가 남았다");
            }
        }

        // Rename 은 짝 하나라도 겹치면 아무것도 바꾸지 않는다
        [Fact]
        public void Rename_AnyPairConflict_ChangesNothing()
        {
            Make("원본", ".ComA", ".ComB");
            Make("이미있음", ".ComB");            // ComA 는 없지만 ComB 가 이미 있다
            var repo = Repo();
            var src = repo.List().Single(e => e.Name == "원본");

            Assert.Throws<IOException>(() => repo.Rename(src, "이미있음"));

            Assert.True(File.Exists(Path.Combine(_dir, "원본.ComA")));
            Assert.True(File.Exists(Path.Combine(_dir, "원본.ComB")));
            Assert.Equal("이미있음.ComB", File.ReadAllText(Path.Combine(_dir, "이미있음.ComB")));
        }

        // Remove 는 묶음 전체를 지운다
        [Fact]
        public void Remove_DeletesWholeSet()
        {
            Make("지울것", ".ComA", ".ComB", ".Vst");
            Make("남을것", ".ComA");
            var repo = Repo();

            repo.Remove(repo.List().Single(e => e.Name == "지울것"));

            Assert.Empty(Directory.EnumerateFiles(_dir, "지울것.*"));
            Assert.True(File.Exists(Path.Combine(_dir, "남을것.ComA")));
        }

        // MakeDefault 는 표시가 남고 목록에 반영된다
        [Fact]
        public void MakeDefault_PersistsMarkerAndUpdatesList()
        {
            Make("가", ".ComA");
            Make("나", ".ComA");
            var repo = Repo();

            repo.MakeDefault(repo.List().Single(e => e.Name == "나"));

            var list = repo.List();
            Assert.False(list.Single(e => e.Name == "가").IsDefault);
            Assert.True(list.Single(e => e.Name == "나").IsDefault);
            Assert.Equal("나", repo.GetDefault()!.Name);
        }

        // 기본값을 이름 변경하면 표시도 따라간다
        [Fact]
        public void RenameDefault_MarkerFollows()
        {
            Make("기본", ".ComA");
            var repo = Repo();
            repo.MakeDefault(repo.List().Single());

            var e = repo.Rename(repo.List().Single(), "바뀐기본");

            Assert.True(e.IsDefault);
            Assert.Equal("바뀐기본", repo.GetDefault()!.Name);
        }

        // 기본값을 지우면 표시도 사라진다
        [Fact]
        public void RemoveDefault_MarkerRemoved()
        {
            Make("기본", ".ComA");
            Make("남는것", ".ComA");
            var repo = Repo();
            repo.MakeDefault(repo.List().Single(e => e.Name == "기본"));

            repo.Remove(repo.List().Single(e => e.Name == "기본"));

            Assert.Null(repo.GetDefault());
            Assert.False(repo.List().Single().IsDefault);
        }

        // 기본값 표시 파일은 파형으로 세지 않는다
        [Fact]
        public void DefaultMarkerFile_NotCountedAsWaveform()
        {
            Make("하나", ".ComA");
            var repo = Repo();
            repo.MakeDefault(repo.List().Single());

            Assert.Single(repo.List());
        }

        // BaseNameOf 는 파형 확장자만 떼어낸다
        [Theory]
        [InlineData("이름.ComA", "이름")]
        [InlineData("이름.ComB", "이름")]
        [InlineData("26.06.30_test1.ComA", "26.06.30_test1")]   // 이름에 점이 들어간다
        [InlineData("확장자없음", "확장자없음")]
        public void BaseNameOf_StripsOnlyWaveformExtension(string fileName, string expected)
            => Assert.Equal(expected, WaveformRepository.BaseNameOf(fileName));

        // SanitizeName 은 파일명에 못 쓰는 문자를 바꾼다
        [Fact]
        public void SanitizeName_ReplacesInvalidFileNameChars()
        {
            Assert.Equal("a_b", WaveformRepository.SanitizeName("a/b"));
            Assert.Equal("Untitled", WaveformRepository.SanitizeName("   "));
        }
    }
}
