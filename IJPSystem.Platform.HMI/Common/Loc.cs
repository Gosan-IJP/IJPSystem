using IJPSystem.Platform.Common.Utilities;
using System;
using System.Windows;

namespace IJPSystem.Platform.HMI.Common
{
    /// <summary>
    /// ViewModel/Code-behind 에서 리소스 딕셔너리 문자열을 가져오는 헬퍼.
    /// System.Windows.Application.Current.Resources 에 로드된 언어 파일(ko-KR / en-US)을 그대로 사용합니다.
    /// </summary>
    public static class Loc
    {
        /// <summary>
        /// 언어 사전을 갈아 끼운 <b>뒤</b>에 올라옵니다.
        ///
        /// <para>★XAML 의 <c>DynamicResource</c> 는 사전이 바뀌면 알아서 다시 그리지만,
        /// <see cref="T(string)"/> 로 만든 ViewModel 속성은 그렇지 않습니다 — 이미 문자열로
        /// 굳었기 때문에, 그 속성을 가진 쪽이 여기서 PropertyChanged 를 다시 올려야 화면이
        /// 따라옵니다. 안 하면 그 줄만 이전 언어로 남습니다.</para>
        /// </summary>
        public static event Action? LanguageChanged;

        /// <summary>언어 전환을 마친 쪽에서 한 번 호출합니다.</summary>
        public static void RaiseLanguageChanged() => LanguageChanged?.Invoke();

        /// <summary>키에 해당하는 현재 언어 문자열을 반환합니다.</summary>
        public static string T(string key)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? key;

        /// <summary>키에 해당하는 문자열을 string.Format으로 포매팅합니다.</summary>
        public static string T(string key, params object[] args)
        {
            string template = T(key);
            try
            {
                return string.Format(template, args);
            }
            catch (FormatException ex)
            {
                LoggerService.WriteToFile("WARN", $"Loc.T format error for key '{key}' (args={args.Length}): {ex.Message}");
                return template;
            }
        }

        // ── 로그 전용: UI 언어와 무관하게 항상 한국어(ko-KR) 로 남긴다 ──
        // 로그는 유지보수/추적용이라 선택 언어(일본어 등)로 번역되면 안 됨.
        private static ResourceDictionary? _koDict;

        private static ResourceDictionary KoDict
            => _koDict ??= new ResourceDictionary
            {
                Source = new Uri("Common/Resources/Languages/ko-KR.xaml", UriKind.Relative)
            };

        /// <summary>키에 해당하는 한국어(ko-KR) 문자열을 반환합니다. 로그 전용.</summary>
        public static string TLog(string key)
            => KoDict[key] as string ?? key;

        /// <summary>키에 해당하는 한국어 문자열을 string.Format으로 포매팅합니다. 로그 전용.</summary>
        public static string TLog(string key, params object[] args)
        {
            string template = TLog(key);
            try
            {
                return string.Format(template, args);
            }
            catch (FormatException ex)
            {
                LoggerService.WriteToFile("WARN", $"Loc.TLog format error for key '{key}' (args={args.Length}): {ex.Message}");
                return template;
            }
        }
    }
}
