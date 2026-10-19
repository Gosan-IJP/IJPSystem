using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 세 언어 파일이 <b>같은 키를 가지고 있는가</b>.
    ///
    /// <para>★키가 한쪽에만 있으면 그 언어에서 그 자리가 <b>조용히 빈다</b> — 예외도 로그도
    /// 없다. <c>DynamicResource</c> 는 아무것도 안 그리고, <c>Loc.T</c> 는 키 이름을 그대로
    /// 돌려준다. 실제로 ja-JP 에 인쇄 주행 스텝 이름 열 개가 빠져 있어, 일본어로 두면
    /// 시퀀스 화면의 그 줄들이 비어 있었다(2026-10-19).</para>
    /// </summary>
    public class LanguageResourceParityTests
    {
        private static readonly string[] Languages = { "ko-KR", "en-US", "ja-JP" };

        /// <summary>한글 음절·자모. 일본어 문장의 「。」는 Hangul 스크립트 확장이라 \p{Hangul} 로는 걸러지지 않는다.</summary>
        private static readonly Regex Hangul = new(@"[가-힣ᄀ-ᇿ㄰-㆏]");

        private static string Path(string lang) =>
            FindUp($@"IJPSystem.Platform.HMI\Common\Resources\Languages\{lang}.xaml");

        private static List<string> Keys(string lang) =>
            Regex.Matches(File.ReadAllText(Path(lang)), @"x:Key=""([^""]+)""")
                 .Select(m => m.Groups[1].Value)
                 .ToList();

        // 세 언어가 같은 키를 갖는다
        [Fact]
        public void AllLanguages_HaveTheSameKeys()
        {
            var ko = Keys("ko-KR").ToHashSet(StringComparer.Ordinal);

            foreach (var lang in Languages.Skip(1))
            {
                var other = Keys(lang).ToHashSet(StringComparer.Ordinal);

                var missing = ko.Except(other).OrderBy(k => k, StringComparer.Ordinal).ToList();
                var extra   = other.Except(ko).OrderBy(k => k, StringComparer.Ordinal).ToList();

                Assert.True(missing.Count == 0,
                    $"{lang} 에 없는 키 {missing.Count}개 — 그 자리가 조용히 빈다:\n  " +
                    string.Join("\n  ", missing));
                Assert.True(extra.Count == 0,
                    $"{lang} 에만 있는 키 {extra.Count}개 — ko-KR 에도 넣어야 한다:\n  " +
                    string.Join("\n  ", extra));
            }
        }

        /// <summary>
        /// 같은 키가 두 번 있으면 ResourceDictionary 가 <b>로드 때 터진다</b> — 앱이 아예 안 뜬다.
        /// </summary>
        // 한 파일 안에 키가 중복되지 않는다
        [Theory]
        [InlineData("ko-KR")]
        [InlineData("en-US")]
        [InlineData("ja-JP")]
        public void NoDuplicateKeys(string lang)
        {
            var dup = Keys(lang).GroupBy(k => k, StringComparer.Ordinal)
                                .Where(g => g.Count() > 1)
                                .Select(g => $"{g.Key} ×{g.Count()}")
                                .ToList();

            Assert.True(dup.Count == 0, $"{lang} 키 중복 — 앱이 안 뜬다:\n  " + string.Join("\n  ", dup));
        }

        /// <summary>
        /// 영어·일본어를 골랐는데 한국어가 나오면 번역이 빠진 것이다. 한국어 화면에 영어 용어가
        /// 섞이는 것은 괜찮지만(Print 등), 그 반대는 안 된다.
        /// </summary>
        // 영어·일본어 자원에 한글이 남아 있지 않다
        [Theory]
        [InlineData("en-US")]
        [InlineData("ja-JP")]
        public void NonKoreanResources_ContainNoHangul(string lang)
        {
            var left = Regex.Matches(File.ReadAllText(Path(lang)),
                                     @"<system:String x:Key=""([^""]+)""[^>]*>([^<]*)<")
                            .Where(m => Hangul.IsMatch(m.Groups[2].Value))
                            .Select(m => $"{m.Groups[1].Value} = {m.Groups[2].Value}")
                            .ToList();

            Assert.True(left.Count == 0,
                $"{lang} 에 한글이 남았다 {left.Count}건:\n  " + string.Join("\n  ", left));
        }

        /// <summary>
        /// 화면(XAML)에 한글을 <b>직접</b> 적어 두지 않았는가.
        ///
        /// <para>한 줄만 직접 적혀 있어도 영어·일본어를 골랐을 때 그 줄만 한국어로 남는다. 눈에
        /// 잘 안 띄는 자리(<c>ToolTip</c>, <c>Style</c> 안의 <c>Setter</c>, <c>Run</c>, 창 제목)가
        /// 특히 오래 남아 있었다 — 그래서 속성만 보지 않고 줄 전체를 본다(2026-10-19).</para>
        ///
        /// <para>주석은 뺀다. 코드를 설명하는 글은 한국어로 두는 것이 이 저장소의 방침이다.</para>
        /// </summary>
        // 뷰 XAML 에 한글이 직접 적혀 있지 않다
        [Fact]
        public void Views_ContainNoRawKorean()
        {
            string root = Directory.GetParent(FindUp(@"IJPSystem.Platform.HMI\App.xaml"))!.FullName;

            var offenders = new List<string>();
            foreach (string file in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories))
            {
                if (file.Contains(@"Resources\Languages\", StringComparison.OrdinalIgnoreCase)) continue;

                string text = Regex.Replace(File.ReadAllText(file), "<!--.*?-->", "", RegexOptions.Singleline);
                var lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    if (Hangul.IsMatch(lines[i]))
                        offenders.Add($"{System.IO.Path.GetFileName(file)}:{i + 1}  {lines[i].Trim()}");
            }

            Assert.True(offenders.Count == 0,
                $"XAML 에 한글이 직접 적혀 있다 {offenders.Count}건 — 언어를 바꿔도 이 줄만 안 바뀐다:\n  " +
                string.Join("\n  ", offenders));
        }

        private static string FindUp(string relative)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                string p = System.IO.Path.Combine(d.FullName, relative);
                if (File.Exists(p)) return p;
            }
            throw new FileNotFoundException(relative);
        }
    }
}
