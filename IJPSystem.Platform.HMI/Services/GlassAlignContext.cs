using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.HMI.ViewModels;
using IJPSystem.Platform.Infrastructure.Vision;

namespace IJPSystem.Platform.HMI.Services
{
    /// <summary>
    /// 정렬 서비스(Infrastructure)에 HMI 가 넘겨주는 값들. 화면 객체를 통째로 넘기지 않고 쓰는 것만 이어 준다.
    /// </summary>
    internal sealed class GlassAlignContext : IGlassAlignContext
    {
        private readonly MainViewModel _main;

        public GlassAlignContext(MainViewModel main) => _main = main;

        public bool HasActiveAlarm => _main.HasActiveAlarm;
        public IMachine? Machine => _main.GetController()?.GetMachine();
        public IMotionService Motion => _main.Motion;

        public string? ActiveRecipeName    => _main.RecipeVM?.ActiveRecipeName;
        public bool ActiveAutoAlignEnabled => _main.RecipeVM?.ActiveAutoAlignEnabled ?? false;

        // 예전과 같이 레시피 화면이 들고 있는 값이다(적용값이 아니다) — 옮기며 기준을 바꾸지 않았다.
        public double FiducialPitchXMm  => _main.RecipeVM?.FiducialPitchXMm  ?? 0;
        public double FiducialPitchYMm  => _main.RecipeVM?.FiducialPitchYMm  ?? 0;
        public double PatternMinScore   => _main.RecipeVM?.PatternMinScore   ?? 0.70;
        public double AlignToleranceDeg => _main.RecipeVM?.AlignToleranceDeg ?? 0.010;
        public double AlignToleranceXUm => _main.RecipeVM?.AlignToleranceXUm ?? 20.0;
        public double AlignToleranceYUm => _main.RecipeVM?.AlignToleranceYUm ?? 20.0;

        public string ResolveGlassCameraId(IVisionDriver vision) => GlassViewModel.ResolveCamId(vision, _main);

        public void Log(string message, LogLevel level) => _main.AddLog(message, level);
    }
}
