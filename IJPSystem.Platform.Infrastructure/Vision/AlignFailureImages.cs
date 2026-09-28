using IJPSystem.Platform.Common.Constants;
using IJPSystem.Platform.Common.Utilities;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace IJPSystem.Platform.Infrastructure.Vision
{
    /// <summary>
    /// 정렬이 실패한 <b>그 순간의 화면</b>을 남긴다.
    ///
    /// <para><b>왜 필요한가</b>: 정렬 불량은 사진이 증거다. 로그에는 "마크1 을 찾지 못했습니다 —
    /// 최고 점수 0.412" 만 남는데, 그것만으로는 마크가 시야 밖이었는지 · 조명이 죽었는지 ·
    /// 글라스가 안 올라왔는지 · 패턴 등록이 틀렸는지가 갈리지 않는다. 넷은 조치가 전부 다르다.
    /// 출하 후에는 그 자리에 가서 다시 볼 수도 없다(2026-09-25).</para>
    ///
    /// <para><b>PNG 로 쓰는 이유</b>: 카메라 원본은 BMP 3.8MB 인데, 8비트 그레이라 PNG 로 말면
    /// 대개 1/5~1/10 이 된다. 무손실이라 점수를 다시 매겨 봐도 같은 값이 나온다 — JPG 로 줄이면
    /// 그 자리에서 다시 맞춰 보는 일이 안 된다.</para>
    ///
    /// <para><b>개수로 막는다</b>: 날짜로 지우면 문제가 잦은 장비에서 하루에 디스크를 채운다.
    /// 최근 <see cref="DefaultKeep"/> 장만 남기면 총량이 <b>고정</b>된다(200장 ≈ 80~160MB).
    /// 로그 정리(LogRetentionService)도 <c>Vision\</c> 밑의 png 를 이미 대상으로 삼으므로,
    /// 용량 상한에 걸리면 여기 것도 오래된 것부터 함께 줄어든다.</para>
    /// </summary>
    public static class AlignFailureImages
    {
        /// <summary>남길 장수. 이 수를 넘으면 오래된 것부터 지운다.</summary>
        public const int DefaultKeep = 200;

        /// <summary>저장 폴더 — <c>C:\Logs\Vision\AlignFail</c>.</summary>
        public static string Folder =>
            Path.Combine(AppConstants.LogFolder, "Vision", "AlignFail");

        private static readonly object _sync = new();

        /// <summary>
        /// 실패 화면 한 장을 남기고 <b>파일 경로</b>를 돌려준다. 남기지 못하면 null.
        ///
        /// <para><b>예외를 내보내지 않는다</b> — 사진을 못 남겼다고 정렬이 멈추면, 원래 진단하려던
        /// 실패 위에 엉뚱한 실패가 덮인다. 못 남긴 사실만 로그에 적고 넘어간다.</para>
        /// </summary>
        /// <param name="scene">실패를 판정한 그 화면.</param>
        /// <param name="reason">파일 이름에 넣을 짧은 사유(예: <c>mark1_notfound</c>).</param>
        /// <param name="score">그때의 최고 점수. 이름에 넣어 두면 파일 목록만 봐도 추세가 보인다.</param>
        public static string? Save(GrayImage? scene, string reason, double score, int keep = DefaultKeep)
        {
            if (scene == null) return null;

            try
            {
                lock (_sync)
                {
                    Directory.CreateDirectory(Folder);

                    // 운전 번호를 이름에 넣는다 — 로그의 ⟨R…⟩ 로 검색해 사진까지 바로 닿는다.
                    string run  = RunContext.CurrentId is string id ? $"_{id}" : "";
                    string safe = Sanitize(reason);
                    string name = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{safe}_s{score:F3}{run}.png";
                    string path = Path.Combine(Folder, name);

                    using (var mat = Mat.FromPixelData(scene.Height, scene.Width, MatType.CV_8UC1, scene.Pixels))
                    {
                        // 압축 9 — 쓰는 데 수십 ms 더 걸리지만 실패는 드물고, 파일은 오래 남는다.
                        if (!Cv2.ImWrite(path, mat, new ImageEncodingParam(ImwriteFlags.PngCompression, 9)))
                        {
                            LoggerService.WriteToFile("WARN", $"[VISION] 정렬 실패 화면 저장 실패 — {path}");
                            return null;
                        }
                    }

                    Trim(keep);
                    return path;
                }
            }
            catch (Exception ex)
            {
                LoggerService.WriteToFile("WARN",
                    $"[VISION] 정렬 실패 화면을 남기지 못했습니다 — {ExceptionText.Summary(ex)}");
                return null;
            }
        }

        /// <summary>최근 <paramref name="keep"/> 장만 남기고 지운다.</summary>
        public static int Trim(int keep = DefaultKeep)
        {
            if (keep <= 0) return 0;

            try
            {
                var dir = new DirectoryInfo(Folder);
                if (!dir.Exists) return 0;

                // 이름이 곧 시각이지만 정렬은 <b>수정 시각</b>으로 한다 — 파일을 손으로 옮겨 놓은
                // 경우에도 "최근 것"의 뜻이 흔들리지 않게.
                var old = dir.GetFiles("*.png")
                             .OrderByDescending(f => f.LastWriteTimeUtc)
                             .Skip(keep)
                             .ToList();

                int gone = 0;
                foreach (var f in old)
                {
                    try { f.Delete(); gone++; } catch { /* 열려 있으면 다음 번에 지운다 */ }
                }
                return gone;
            }
            catch { return 0; }
        }

        /// <summary>파일 이름에 못 쓰는 글자를 뺀다.</summary>
        private static string Sanitize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "fail";

            var bad = new HashSet<char>(Path.GetInvalidFileNameChars()) { ' ' };
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s) sb.Append(bad.Contains(c) ? '_' : c);

            string outName = sb.ToString();
            return outName.Length > 40 ? outName.Substring(0, 40) : outName;
        }
    }
}
