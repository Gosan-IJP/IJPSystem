using System;
using System.Collections.Generic;
using IJPSystem.Platform.Domain.Models.Printing;   // IHeadVoltage, HeadVoltageScale
using IJPSystem.Platform.Infrastructure.Print.Rjet;

namespace IJPSystem.Platform.Infrastructure.Devices.PrintHead
{
    /// <summary>
    /// RJet 헤드 구동 전압 보정. <see cref="IHeadVoltage"/> 의 RJet 자리다.
    ///
    /// <para><b>단위가 % 인 것은 그대로 맞는다.</b> Meteor 는 <c>CPEX_WF_VScaleCoeff</c> 라는
    /// 배율 파라미터 하나를 받지만, RJet 에는 그런 파라미터가 없다 — 대신 파형 제어점을
    /// 우리가 직접 들고 있으므로 <b>전압 자리만 배율을 걸어 다시 써 넣는다</b>
    /// (<see cref="RjetPixelData.ScaleVoltages"/>). 결과는 같고, 셈이 PC 쪽으로 온 것뿐이다.</para>
    ///
    /// <para><b>★토출 중에는 못 바꾼다.</b> 매뉴얼 21-1 때문에 <c>setFG</c> 가 토출·인쇄 중에
    /// 막힌다. 랩뷰 5_WIZ 절차는 <b>토출을 보면서</b> 전압을 올렸다 내렸다 하며 4~6 m/s 를
    /// 맞추는데, RJet 에서는 그 흐름이 "멈추고 → 바꾸고 → 다시 토출" 로 바뀐다.
    /// 화면 절차를 그렇게 고쳐야 한다 — 발광 지연(<c>LEDdelay</c>)은 토출 중에도 바뀌므로
    /// 지연 스윕과 전압 스윕이 서로 다른 조작이 된다.</para>
    ///
    /// <para><b>채널 = 노즐이다.</b> <c>setFG</c> 의 채널은 RD16B 에서 0~15 이므로
    /// <b>노즐마다 파형이 다를 수 있다</b>. 지금은 한 파형을 모든 채널에 똑같이 넣는다 —
    /// 노즐별 파형은 <c>WaveformRepository</c> 의 <c>.ComA</c>/<c>.ComB</c> 파일 모델로
    /// 표현할 수 없어서, 요구사항이 정해질 때 저장 형식부터 손봐야 한다.</para>
    /// </summary>
    public sealed class RjetHeadVoltage : IHeadVoltage
    {
        /// <summary>헤드 드라이버 출력 상한[V] — RD16B(16노즐) 는 0~40 이다.</summary>
        public const double Rd16bMaxVolt = 40.0;

        /// <summary>SG1024V·RD256QV 는 0~100 이다.</summary>
        public const double Sg1024vMaxVolt = 100.0;

        private readonly RjetSession _session;
        private readonly int _headIndex;
        private readonly double _maxVolt;
        private readonly Func<IReadOnlyList<double>?> _baseControlPoints;
        private readonly Action<string>? _log;

        /// <param name="baseControlPoints">
        /// 기준 파형의 제어점 <c>{t,V, t,V, …}</c>. 레시피의 파형이 바뀌면 다른 값을
        /// 돌려줘야 하므로 값이 아니라 함수로 받는다. 아직 없으면 null 을 돌린다.
        /// </param>
        /// <param name="maxVolt">헤드 드라이버 상한[V]. 넘는 값은 여기서 잘린다.</param>
        public RjetHeadVoltage(Func<IReadOnlyList<double>?> baseControlPoints,
                               int headIndex = 0, double maxVolt = Rd16bMaxVolt,
                               Action<string>? log = null)
            : this(RjetSession.Shared, baseControlPoints, headIndex, maxVolt, log) { }

        public RjetHeadVoltage(RjetSession session, Func<IReadOnlyList<double>?> baseControlPoints,
                               int headIndex, double maxVolt, Action<string>? log)
        {
            _session           = session ?? throw new ArgumentNullException(nameof(session));
            _baseControlPoints = baseControlPoints ?? throw new ArgumentNullException(nameof(baseControlPoints));
            _headIndex         = headIndex;
            _maxVolt           = maxVolt;
            _log               = log;
        }

        /// <summary>마지막으로 <b>헤드에 실제로 들어간</b> 보정값(%). 화면 입력값이 아니다.</summary>
        public double AppliedPercent { get; private set; }

        public bool IsAvailable => NotReadyReason == null;

        public string? NotReadyReason
        {
            get
            {
                string? why = _session.NotReadyReason;
                if (why != null) return why;

                if (!_session.CanTalkToDriver)
                    return "토출·인쇄가 도는 중입니다 — RJet 은 이때 파형을 받지 않습니다. " +
                           "먼저 멈추고 전압을 바꾸세요.";

                var cp = SafeBase();
                if (cp == null || cp.Count == 0)
                    return "기준 파형이 없습니다 — 레시피의 파형을 먼저 고르세요.";

                if (cp.Count % 2 != 0)
                    return $"기준 파형의 제어점 수가 {cp.Count} 로 홀수입니다 — {{t,V}} 쌍이어야 합니다.";

                if (_session.NozzleCountOf(_headIndex) <= 0)
                    return $"헤드 드라이버 #{_headIndex} 의 노즐 수를 읽지 못했습니다.";

                return null;
            }
        }

        /// <summary>
        /// 보정값을 헤드에 적용한다 — 모든 채널에 같은 파형을 다시 써 넣는다.
        /// 실패하면 이유를 담아 던진다.
        /// </summary>
        public void Apply(double percent)
        {
            string? why = NotReadyReason;
            if (why != null) throw new InvalidOperationException("헤드 전압을 걸 수 없습니다 — " + why);

            _session.EnsureCanTalk("헤드 전압 적용");

            var basis = SafeBase()!;
            double clamped = HeadVoltageScale.ClampPercent(percent);
            double coeff   = HeadVoltageScale.ToCoefficient(clamped);
            var cp         = RjetPixelData.ScaleVoltages(basis, coeff, _maxVolt);

            int channels = _session.NozzleCountOf(_headIndex);
            int nCp      = cp.Length / 2;

            for (int ch = 0; ch < channels; ch++)
                RjetSession.Check(RjetNative.RJETsetFG(_headIndex, ch, nCp, cp), $"setFG(ch {ch})");

            AppliedPercent = clamped;

            double peak = 0;
            for (int i = 1; i < cp.Length; i += 2) peak = Math.Max(peak, Math.Abs(cp[i]));
            _log?.Invoke($"헤드 전압 {clamped:+0.0;-0.0;0}% 적용 — 배율 {coeff:F3}, " +
                         $"제어점 {nCp}개 × 채널 {channels}개, 최대 {peak:F2}V/{_maxVolt:F0}V");
        }

        private IReadOnlyList<double>? SafeBase()
        {
            try { return _baseControlPoints(); }
            catch { return null; }   // 상태 조회가 던지면 화면이 이유를 못 띄운다
        }
    }
}
