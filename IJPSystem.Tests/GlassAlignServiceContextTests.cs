using IJPSystem.Platform.Common.Enums;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Infrastructure.Vision;
using System.Collections.Generic;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 정렬 서비스가 화면 없이 서는지. 예전에는 MainViewModel 을 받아야 만들어져 시험에서 부를 수도 없었다.
    /// 시작 조건은 반쯤 움직인 뒤 멈추지 않으려고 <b>첫 단계에서</b> 거절하는 자리라, 순서가 지켜져야 한다.
    /// </summary>
    public class GlassAlignServiceContextTests
    {
        private sealed class Ctx : IGlassAlignContext
        {
            public bool HasActiveAlarm { get; set; }
            public IMachine? Machine => null;
            public IMotionService Motion => null!;
            public string? ActiveRecipeName { get; set; } = "R";
            public bool ActiveAutoAlignEnabled { get; set; } = true;
            public double FiducialPitchXMm => 0;
            public double FiducialPitchYMm => 150;
            public double PatternMinScore => 0.7;
            public double AlignToleranceDeg => 0.01;
            public double AlignToleranceXUm => 20;
            public double AlignToleranceYUm => 20;
            public string ResolveGlassCameraId(IVisionDriver vision) => "CAM_GV";
            public List<string> Logs { get; } = new();
            public void Log(string message, LogLevel level) => Logs.Add(message);
        }

        // 알람이 있으면 무엇보다 먼저 거절한다
        [Fact]
        public void ActiveAlarm_RejectsFirst()
        {
            var svc = new GlassAlignService(new Ctx { HasActiveAlarm = true, ActiveRecipeName = null });
            Assert.Equal("미해제 알람이 있습니다.", svc.NotReadyReason);
        }

        // 적용된 레시피가 없으면 거절한다
        [Fact]
        public void NoAppliedRecipe_Rejects()
        {
            var svc = new GlassAlignService(new Ctx { ActiveRecipeName = "" });
            Assert.Equal("적용된 레시피가 없습니다.", svc.NotReadyReason);
        }

        /// <summary>마크 없는 품종이 "마크를 못 찾음" 으로 고장처럼 읽히지 않게 — 사용 여부는 적용된 레시피가 정한다.</summary>
        // 레시피가 자동 정렬 미사용이면 거절하고 IsEnabled 도 끈다
        [Fact]
        public void AutoAlignDisabledInRecipe_RejectsAndClearsIsEnabled()
        {
            var svc = new GlassAlignService(new Ctx { ActiveAutoAlignEnabled = false });

            Assert.False(svc.IsEnabled);
            Assert.Contains("미사용", svc.NotReadyReason);
        }
    }
}
