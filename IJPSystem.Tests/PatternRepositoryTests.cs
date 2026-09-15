using System;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Vision;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 정렬 패턴 저장소.
    ///
    /// <para>정의(json)와 이미지(png)가 <b>한 벌</b>이라는 것이 핵심이다. 한쪽만 남으면
    /// 화면에는 패턴이 있는 것처럼 보이는데 찾기가 안 된다.</para>
    /// </summary>
    public class PatternRepositoryTests : IDisposable
    {
        private readonly string _dir;
        private readonly PatternRepository _repo;

        public PatternRepositoryTests()
        {
            _dir  = Path.Combine(Path.GetTempPath(), "ijp_pat_" + Guid.NewGuid().ToString("N"));
            _repo = new PatternRepository(_dir);
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static GrayImage Template(int w = 40, int h = 30, byte seed = 7)
        {
            var px = new byte[w * h];
            for (int i = 0; i < px.Length; i++) px[i] = (byte)((i * 37 + seed) % 251);
            return new GrayImage(px, w, h);
        }

        private static PatternDefinition Def(string name = "GlassMark") => new()
        {
            Name        = name,
            ReferenceX  = 640.5,
            ReferenceY  = 512.25,
            SceneWidth  = 1280,
            SceneHeight = 1024,
            MinScore    = 0.82,
            SearchRadiusPx = 120,
        };

        // 저장한 것을 그대로 읽는다
        [Fact]
        public void Saved_ReadsBackUnchanged()
        {
            var templ = Template();
            _repo.Save(Def(), templ);

            var e = _repo.Load("GlassMark");

            Assert.NotNull(e);
            Assert.Equal(0.82, e!.Definition.MinScore, 3);
            Assert.Equal(120,  e.Definition.SearchRadiusPx);
            Assert.Equal(templ.Width,  e.Template.Width);
            Assert.Equal(templ.Height, e.Template.Height);
        }

        // 이미지가 한 픽셀도 변하지 않는다
        [Fact]
        public void Image_PixelExact()
        {
            // 손실 압축으로 저장하면 등록 당시와 다른 그림으로 찾게 된다.
            var templ = Template();
            _repo.Save(Def(), templ);

            var e = _repo.Load("GlassMark");

            Assert.Equal(templ.Pixels, e!.Template.Pixels);
        }

        // 기준 좌표는 소수점까지 남는다
        [Fact]
        public void ReferencePoint_KeepsFraction()
        {
            // 서브픽셀로 구한 기준을 정수로 깎으면 정렬 오차가 그만큼 붙는다.
            _repo.Save(Def(), Template());

            var d = _repo.Load("GlassMark")!.Definition;

            Assert.Equal(640.5,   d.ReferenceX, 4);
            Assert.Equal(512.25,  d.ReferenceY, 4);
        }

        // 패턴 크기는 이미지에서 받아 적는다
        [Fact]
        public void PatternSize_TakenFromImage()
        {
            // 정의에 적힌 크기와 실제 png 가 다르면 찾기 좌표가 어긋난다.
            var def = Def();
            def.TemplateWidth = def.TemplateHeight = 999;

            _repo.Save(def, Template(40, 30));

            var d = _repo.Load("GlassMark")!.Definition;
            Assert.Equal(40, d.TemplateWidth);
            Assert.Equal(30, d.TemplateHeight);
        }

        // 없는 이름은 null
        [Fact]
        public void MissingName_ReturnsNull()
            => Assert.Null(_repo.Load("없는패턴"));

        // 이미지만 남으면 없는 것으로 본다
        [Fact]
        public void ImageOnly_TreatedAsMissing()
        {
            // 한 벌이 아니면 화면에 있는 척하면 안 된다.
            _repo.Save(Def(), Template());
            File.Delete(_repo.BasePathOf("GlassMark") + ".json");

            Assert.Null(_repo.Load("GlassMark"));
        }

        // 목록에 이름이 나온다
        [Fact]
        public void List_ContainsName()
        {
            _repo.Save(Def("A"), Template());
            _repo.Save(Def("B"), Template());

            Assert.Equal(new[] { "A", "B" }, _repo.List().ToArray());
        }

        // 덮어써도 한 벌을 유지한다
        [Fact]
        public void Overwrite_KeepsSingleSet()
        {
            _repo.Save(Def(), Template(40, 30));
            _repo.Save(Def(), Template(24, 24, seed: 99));

            var e = _repo.Load("GlassMark");

            Assert.Equal(24, e!.Template.Width);
            Assert.Equal(24, e.Definition.TemplateWidth);
        }

        // 임시파일을 남기지 않는다
        [Fact]
        public void Save_LeavesNoTempFile()
        {
            _repo.Save(Def(), Template());

            Assert.False(File.Exists(_repo.BasePathOf("GlassMark") + ".png.tmp"));
        }

        // 지우면 두 파일이 다 없어진다
        [Fact]
        public void Delete_RemovesBothFiles()
        {
            _repo.Save(Def(), Template());
            _repo.Remove("GlassMark");

            Assert.Empty(_repo.List());
            Assert.False(File.Exists(_repo.BasePathOf("GlassMark") + ".png"));
        }

        // 파일명에 못 쓰는 문자를 걷어낸다
        [Fact]
        public void StripsInvalidFileNameChars()
        {
            Assert.DoesNotContain('/', PatternRepository.SanitizeName("glass/mark"));
            Assert.Equal("pattern", PatternRepository.SanitizeName("   "));
        }

        // 해상도가 다르면 알려 준다
        [Fact]
        public void DifferentResolution_Reported()
        {
            // 등록 때와 화면 크기가 다르면 기준 좌표를 믿을 수 없다.
            var d = Def();

            Assert.True(d.MatchesScene(1280, 1024));
            Assert.False(d.MatchesScene(640, 512));
        }

        // ── 해상도 차이 판정 ──────────────────────────────────────────────
        //
        // 매칭 자체는 해상도와 무관하다 — 템플릿을 장면 위로 훑을 뿐이다.
        // 흔들리는 것은 기준 좌표뿐이라, 조금 다르다고 막을 이유가 없다(2026-08-25).

        // 같은 해상도면 아무 말도 하지 않는다
        [Fact]
        public void SameResolution_Silent()
        {
            var c = Def().CheckScene(1280, 1024);

            Assert.Equal(SceneFit.Same, c.Fit);
            Assert.True(c.CanFind);
            Assert.Equal("", c.Message);
        }

        // 조금 다르면 막지 않고 오차를 알린다
        [Fact]
        public void SlightlyDifferent_WarnsWithError()
        {
            // 1280×1024 → 1282×1028 (0.16% / 0.39%)
            var c = Def().CheckScene(1282, 1028);

            Assert.Equal(SceneFit.Close, c.Fit);
            Assert.True(c.CanFind);                    // 찾기는 진행한다
            Assert.True(c.MaxRefErrorPx > 0);
            Assert.Contains("오차", c.Message);
        }

        // 크게 다르면 막는다
        [Fact]
        public void VeryDifferent_Blocked()
        {
            var c = Def().CheckScene(640, 512);

            Assert.Equal(SceneFit.Different, c.Fit);
            Assert.False(c.CanFind);
            Assert.Contains("다시 등록", c.Message);
        }

        // 허용 폭은 2퍼센트다
        [Theory]
        [InlineData(1280, 1024, SceneFit.Same)]
        [InlineData(1305, 1024, SceneFit.Close)]        // 1.95% — 경계 안
        [InlineData(1306, 1024, SceneFit.Different)]    // 2.03% — 경계 밖
        [InlineData(1280, 1045, SceneFit.Different)]    // 세로만 2.05%
        public void Tolerance_IsTwoPercent(int w, int h, SceneFit expect)
            => Assert.Equal(expect, Def().CheckScene(w, h).Fit);

        // 오차는 나쁜 쪽 해석으로 잡는다
        [Fact]
        public void Error_UsesWorseInterpretation()
        {
            // 배율이 달라진 것인지 가장자리를 더 잘라낸 것인지 알 수 없다.
            // 어느 쪽인지 모르니 큰 쪽을 말해야 한다.
            //   ① 배율: 640.5 × (1282/1280 - 1) = 1.0px
            //   ② 자름: |1282 - 1280|            = 2px
            var c = Def().CheckScene(1282, 1024);

            Assert.Equal(2.0, c.MaxRefErrorPx, 6);
        }

        // 등록 해상도가 없으면 따지지 않는다
        [Fact]
        public void NoRegisteredResolution_NotChecked()
        {
            // 옛 패턴 파일에는 해상도가 없다 — 그것 때문에 못 쓰게 되면 안 된다.
            var d = Def();
            d.SceneWidth = d.SceneHeight = 0;

            Assert.Equal(SceneFit.Same, d.CheckScene(999, 111).Fit);
        }

        // 저장한 패턴을 실제로 찾을 수 있다
        [Fact]
        public void SavedPattern_IsFindable()
        {
            // 저장 → 읽기 → 매칭까지 한 번에. 어느 단계에서 어긋나도 여기서 걸린다.
            const int W = 200, H = 160;
            var rnd = new Random(3);
            var scene = new byte[W * H];
            for (int i = 0; i < scene.Length; i++) scene[i] = (byte)(80 + rnd.Next(0, 30));
            for (int y = 60; y < 90; y++)
                for (int x = 70; x < 110; x++)
                    scene[y * W + x] = (byte)(x < 90 ? 240 : 15);

            var sceneImg = new GrayImage(scene, W, H);
            var templ    = sceneImg.Crop(65, 55, 50, 40);

            _repo.Save(new PatternDefinition { Name = "M", ReferenceX = 89.5, ReferenceY = 74.5 }, templ);
            var loaded = _repo.Load("M")!;

            var m = PatternMatcher.Find(sceneImg, loaded.Template);

            Assert.True(m.Found);
            Assert.Equal(loaded.Definition.ReferenceX, m.CenterX, 1);
            Assert.Equal(loaded.Definition.ReferenceY, m.CenterY, 1);
        }
    }
}
