using System;
using IJPSystem.Platform.Infrastructure.Print.Rjet;

namespace IJPSystem.Platform.Infrastructure.Devices.PrintHead
{
    /// <summary>RJet 쪽 상태 1회 조회 결과.</summary>
    /// <param name="Reachable">드라이버에 말을 걸 수 있었는가(부착 여부와 별개).</param>
    /// <param name="Connected">헤드 드라이버가 하나 이상 보이는가.</param>
    /// <param name="DriverCount">보이는 헤드 드라이버 수.</param>
    /// <param name="NozzleCount">쓰는 헤드의 노즐 수. RD16B 면 16.</param>
    /// <param name="HeaterC">헤드 온도[℃]. 히터가 없거나 못 읽으면 null.</param>
    /// <param name="Spitting">토출이 도는 중인가.</param>
    /// <param name="EncoderCount">현재 엔코더 카운트. 주행 중이면 늘어난다.</param>
    /// <param name="LedModules">LED 드라이버 모듈 수. 0 이면 스트로보를 이쪽으로 옮길 수 없다.</param>
    /// <param name="Detail">상태바 툴팁 한 줄.</param>
    public sealed record RjetHeadSnapshot(
        bool Reachable,
        bool Connected,
        int DriverCount,
        int NozzleCount,
        double? HeaterC,
        bool Spitting,
        int EncoderCount,
        int LedModules,
        string Detail);

    /// <summary>
    /// RJet 헤드 상태를 한 번 조회하는 곳.
    ///
    /// <para><b>★왜 <c>IMeteorStatusSource</c> 를 구현하지 않는가 — 그 DTO 가 PCC 모양이다.</b>
    /// <c>MeteorHeadStatus</c> 는 <c>PccsAttached</c>·<c>PccsRequired</c>·<c>PccsPresent</c>·
    /// <c>PreloadDocsSent</c>·<c>FifoDocsSent</c>·<c>DocsQueuedLane1/2</c> 처럼 Meteor
    /// 데이터 경로를 그대로 적은 항목으로 차 있다. RJet 에는 대응이 하나도 없다. 그것을
    /// 0 으로 채워 넘기면 화면은 "PCC 0/0 · 큐 0" 을 멀쩡히 띄우고, 그 숫자는 거짓이다.</para>
    ///
    /// <para><b>그래서 공용 인터페이스를 일부러 뒤로 미뤘다.</b> 두 구현을 알기 전에 중립
    /// 인터페이스를 지으면 한쪽을 베낀 모양이 된다. 더구나 어느 세대를 쓸지가 아직
    /// 안 정해졌다 — 신세대 관리 드라이버(<c>RDriver.dll</c> 의 <c>wRJet</c>)는
    /// <c>getDCDCVolt</c>·<c>getPCBTemperature</c>·<c>getHeadTemperature</c>·
    /// <c>readMCUStatus</c> 처럼 상태 항목이 훨씬 많다.</para>
    ///
    /// <para><b>묶을 때 중립 인터페이스에 들어갈 것</b>(양쪽에 다 있는 것만):
    /// <list type="bullet">
    ///   <item><c>Name</c> — 무엇으로 읽었는가</item>
    ///   <item><c>Reachable</c> / <c>Connected</c> — 말이 통하는가 / 붙어 있는가</item>
    ///   <item><c>IsSimulated</c> — 만들어 낸 값인가(초록불 오인 방지)</item>
    ///   <item><c>Detail</c> — 상태바 한 줄</item>
    ///   <item>★<c>CanPollNow</c> — RJet 때문에 새로 필요한 것. 토출·인쇄 중에는 드라이버에
    ///         말을 걸 수 없다(매뉴얼 21-1). 이것이 인터페이스에 있으면 폴링 타이머에
    ///         벤더별 분기를 넣지 않아도 된다.</item>
    /// </list>
    /// 벤더 고유값(PCC 큐 / DCDC 전압)은 각 구현이 자기 스냅샷으로 들고, 화면은 그쪽을
    /// 아는 전용 화면(PCC-E 화면이 그렇게 하고 있다)에서만 캐스팅해 읽는다.</para>
    /// </summary>
    public sealed class RjetHeadStatus : IDisposable
    {
        private readonly RjetSession _session;
        private readonly int _headIndex;
        private readonly bool _hasHeater;

        public RjetHeadStatus(int headIndex = 0, bool hasHeater = false)
            : this(RjetSession.Shared, headIndex, hasHeater) { }

        /// <param name="hasHeater">
        /// 히터를 읽을 것인가. ★매뉴얼이 엇갈린다 — 20-9 는 SG1024V·RD16B 가 히터를
        /// 가진다고 하는데 7-1 의 RD16B 기능 목록에는 없다. 없는 헤드에 물어 실패를
        /// 쌓지 않도록 설정으로 가른다.
        /// </param>
        public RjetHeadStatus(RjetSession session, int headIndex, bool hasHeater)
        {
            _session   = session ?? throw new ArgumentNullException(nameof(session));
            _headIndex = headIndex;
            _hasHeater = hasHeater;
        }

        public string Name => "RJet UData";

        /// <summary>
        /// 지금 조회해도 되는가. ★토출·인쇄 중이면 false 다 — 폴링이 이것을 봐야 한다.
        /// Meteor 에는 없던 제약이고, 모르고 부르면 인쇄 중인 데이터가 틀어질 수 있다.
        /// </summary>
        public bool CanPollNow => _session.CanTalkToDriver;

        /// <summary>
        /// 상태 1회 조회. <b>절대 예외를 던지지 않는다</b> — 상태 표시가 앱을 멈추면 안 된다
        /// (<c>IMeteorStatusSource.Poll</c> 과 같은 약속).
        /// </summary>
        public RjetHeadSnapshot Poll()
        {
            if (!_session.IsOpen && !_session.Open())
                return Detached(_session.NotReadyReason ?? "RJet 미연결");

            // 토출·인쇄 중에는 묻지 않는다. 그렇다고 "미연결" 로 보여서도 안 된다 —
            // 한창 찍고 있는데 빨간불이 뜨면 그게 오작동으로 보인다.
            if (!_session.CanTalkToDriver)
                return new RjetHeadSnapshot(
                    Reachable: true, Connected: true,
                    DriverCount: _session.HeadCount,
                    NozzleCount: _session.NozzleCountOf(_headIndex),
                    HeaterC: null, Spitting: true, EncoderCount: 0, LedModules: 0,
                    Detail: "구동 중 — RJet 은 토출·인쇄 중 상태 조회를 받지 않습니다");

            try
            {
                int drivers = _session.HeadCount;
                int nozzles = _session.NozzleCountOf(_headIndex);

                double? heater = null;
                if (_hasHeater)
                {
                    double t = RjetNative.RJETgetHeater(_headIndex);
                    if (!double.IsNaN(t) && t > -100 && t < 300) heater = t;
                }

                bool spitting = RjetNative.RJETisSpittingStopped() != 1;
                int  position = RjetNative.RJETgetPosition();
                int  leds     = RjetNative.LEDgetCount();

                string detail =
                    $"RJet 드라이버 {drivers}대 · 헤드 #{_headIndex} {nozzles}노즐" +
                    (heater.HasValue ? $" · {heater.Value:F1}℃" : "") +
                    $" · 엔코더 {position:N0}" +
                    (leds > 0 ? $" · LED 모듈 {leds}" : " · LED 모듈 없음") +
                    (spitting ? " · 토출 중" : "");

                return new RjetHeadSnapshot(
                    Reachable: true, Connected: drivers > 0,
                    DriverCount: drivers, NozzleCount: nozzles,
                    HeaterC: heater, Spitting: spitting,
                    EncoderCount: position, LedModules: leds,
                    Detail: detail);
            }
            catch (Exception ex)
            {
                return Detached("RJet 상태 조회 실패 — " + ex.Message);
            }
        }

        private static RjetHeadSnapshot Detached(string why) =>
            new(Reachable: false, Connected: false, DriverCount: 0, NozzleCount: 0,
                HeaterC: null, Spitting: false, EncoderCount: 0, LedModules: 0, Detail: why);

        // ── ★아직 못 읽는 것 ───────────────────────────────────────────────
        //
        // DLL 에 있는데 매뉴얼에 시그니처가 없어 선언하지 못한 보호·진단 항목들이다.
        // 확인되면 위 스냅샷에 그대로 붙는다 — 이쪽이 Meteor 보다 풍부하다:
        //
        //   RJETgetDCDCVoltage      구동 전압 실측
        //   RJETgetPCBTemperature   보드 온도
        //   RJETisOverCurrent       과전류
        //   RJETisOverTemperature   과열
        //   RJETisHighVoltageFailed 고압 이상
        //
        // 이 다섯은 "인쇄를 걸어도 되는가" 판정에 바로 쓸 값들이라, 실물 확인 항목에서
        // 우선순위가 높다.

        public void Dispose() { /* 세션은 공용이라 여기서 닫지 않는다 */ }
    }
}
