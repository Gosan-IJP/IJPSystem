using System;
using System.Collections.Generic;
using IJPSystem.Platform.Infrastructure.Print.Rjet;

namespace IJPSystem.Platform.Infrastructure.Devices.DropWatcher
{
    /// <summary>
    /// RJet 토출(스핏). <see cref="SpitBase"/> 를 상속해 <b>중단 절차를 그대로 재사용</b>한다 —
    /// 중단 명령 보내고 실제 정지까지 폴링하는 그 부분은 벤더와 무관하다.
    ///
    /// <para><b>Meteor 와 다른 점</b>:
    /// <list type="bullet">
    ///   <item>패턴 이미지를 만들지 않는다. Meteor 는 스핏도 인쇄 데이터로 보내지만
    ///         (<c>S800SingleSpitPatternBuilder</c>) RJet 은 <c>selectSpittingNozzle</c> 로
    ///         노즐을 고르고 <c>startSpitting(kHz, nDrop)</c> 하나로 끝난다.</item>
    ///   <item>BUSY 반환이 없다. Meteor 의 <c>RVAL_BUSY</c> 재시도 갈래가 RJet 에는 없어
    ///         <see cref="TryAbort"/> 는 성공/실패만 돌린다 — 재시도 로직은 남겨 두어도
    ///         해롭지 않고, 드라이버가 바뀌어도 그 자리가 비어 있지 않다.</item>
    ///   <item>★<b>토출 중에는 드라이버와 통신할 수 없다</b>(매뉴얼 21-1). 그래서 개시할 때
    ///         세션에 배타 표시를 걸고, <b>실제로 멎은 것을 확인한 뒤</b> 푼다.</item>
    /// </list></para>
    ///
    /// <para><b>스트로보는 여기 없다.</b> 고산 1호기는 토출과 LED 를 같은 화면에서 다루지만
    /// (드랍와처 VI 가 <c>startSpitting</c> 과 <c>LEDdelay</c> 를 같이 부른다) 이 저장소는
    /// 발광을 <c>StrobeTrigger</c>/<c>NiDaqTriggerChain</c> 쪽에서 따로 본다. RJet LED
    /// 드라이버 모듈로 iCore+DAQ 를 대체하는 길은 <see cref="RjetNative"/> 에 선언이 다
    /// 들어 있고, 그것을 쓰는 클래스가 아직 없을 뿐이다.</para>
    /// </summary>
    public sealed class RjetSpit : SpitBase
    {
        private readonly RjetSession _session;
        private readonly int _headIndex;
        private readonly int _firstNozzle;
        private readonly int _activeWaveform;
        private readonly Action<string>? _log;

        private double _frequencyHz;
        private bool _isSpitting;
        private IReadOnlyList<int> _ignored = Array.Empty<int>();

        /// <param name="headIndex">헤드 드라이버 번호(0부터).</param>
        /// <param name="firstNozzle">
        /// 화면·설정이 쓰는 노즐 번호의 시작값. 저장소는 1부터 센다(<c>HeadSpec.FirstNozzle</c>)
        /// 지만 RJet 은 0부터다 — 이 값으로 옮긴다. 어긋나면 한 칸씩 밀린 노즐이 토출된다.
        /// </param>
        /// <param name="activeWaveform">토출에 쓸 파형 번호.</param>
        public RjetSpit(int headIndex = 0, int firstNozzle = 1, int activeWaveform = 0,
                        Action<string>? log = null)
            : this(RjetSession.Shared, headIndex, firstNozzle, activeWaveform, log) { }

        public RjetSpit(RjetSession session, int headIndex, int firstNozzle, int activeWaveform,
                        Action<string>? log)
        {
            _session        = session ?? throw new ArgumentNullException(nameof(session));
            _headIndex      = headIndex;
            _firstNozzle    = firstNozzle;
            _activeWaveform = activeWaveform;
            _log            = log;
        }

        public override double FrequencyHz => _frequencyHz;
        public override bool   IsSpitting  => _isSpitting;

        /// <summary>
        /// 구동 중인가 — 드라이버에 직접 묻는다.
        ///
        /// <para>★멎은 것을 확인한 자리에서 <b>배타 구간도 같이 푼다</b>. 중단 명령을 보낸
        /// 시점에 풀면 아직 토출 중인데 폴링이 드라이버에 말을 걸게 된다.
        /// <see cref="SpitBase.StopAsync"/> 가 이 속성을 폴링하므로, 정지 확인과 금지 해제가
        /// 한 자리에서 일어난다.</para>
        /// </summary>
        public override bool IsBusy
        {
            get
            {
                bool stopped;
                try { stopped = RjetNative.RJETisSpittingStopped() == 1; }
                catch { return false; }   // 물어볼 수도 없으면 붙잡고 있지 않는다

                if (stopped) _session.MarkIdle();
                return !stopped;
            }
        }

        /// <summary>마지막 개시에서 헤드 범위를 벗어나 버려진 노즐 번호(화면 기준 번호).</summary>
        public override IReadOnlyList<int> IgnoredNozzles => _ignored;

        public override void Start(SpitSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            _session.EnsureCanTalk("토출 개시");

            int nz = _session.NozzleCountOf(_headIndex);
            if (nz <= 0)
                throw new InvalidOperationException(
                    $"헤드 드라이버 #{_headIndex} 의 노즐 수를 읽지 못했습니다 — {_session.NotReadyReason}");

            // ① 전부 끄고 고른 것만 켠다. "모두 해제" 함수가 없어 하나씩 내려야 한다 —
            //    앞 회차에 켜 둔 노즐이 남으면 고른 것보다 많이 토출된다.
            for (int n = 0; n < nz; n++)
                RjetSession.Check(RjetNative.RJETselectSpittingNozzle(_headIndex, n, 0),
                                  $"selectSpittingNozzle({n}, off)");

            var ignored = new List<int>();
            int selected = 0;
            foreach (int shown in settings.Nozzles ?? Array.Empty<int>())
            {
                int zero = shown - _firstNozzle;
                if (zero < 0 || zero >= nz) { ignored.Add(shown); continue; }

                RjetSession.Check(RjetNative.RJETselectSpittingNozzle(_headIndex, zero, 1),
                                  $"selectSpittingNozzle({zero}, on)");
                selected++;
            }
            _ignored = ignored;

            if (ignored.Count > 0)
                _log?.Invoke($"토출 노즐 {ignored.Count}개가 헤드 범위(1~{nz})를 벗어나 빠졌습니다 — " +
                             $"{string.Join(", ", ignored)}. 노즐 번호 기준을 확인하세요.");

            if (selected == 0)
                throw new InvalidOperationException(
                    "토출할 노즐이 없습니다 — 고른 번호가 전부 헤드 범위를 벗어났습니다.");

            // ② 쓸 파형을 고른다.
            RjetSession.Check(RjetNative.RJETenableSpitting(_headIndex, _activeWaveform),
                              $"enableSpitting(wave {_activeWaveform})");

            // ③ 개시. ★단위가 kHz 다 — 1000 배 틀리면 멀쩡히 돌면서 아무것도 안 보인다.
            //    nDrop 0 = 무한(화면이 중단을 누를 때까지).
            double kHz = settings.FrequencyHz / 1000.0;
            RjetSession.Check(RjetNative.RJETstartSpitting(kHz, 0), "startSpitting");

            _frequencyHz    = settings.FrequencyHz;
            CurrentSettings = settings;
            _isSpitting     = true;
            _session.MarkBusy();   // ★여기서부터 중단 외의 통신이 막힌다

            _log?.Invoke($"토출 개시 — 노즐 {selected}개, {settings.FrequencyHz:F0}Hz({kHz:F3}kHz), " +
                         $"파형 {_activeWaveform}, 무한");
        }

        /// <summary>
        /// 중단 명령 1회. <b>배타 구간은 여기서 풀지 않는다</b> — 보낸 것과 멎은 것은 다르다
        /// (<see cref="IsBusy"/> 가 확인한 뒤에 푼다).
        /// </summary>
        protected override SpitAbortResult TryAbort()
        {
            if (!_isSpitting) return SpitAbortResult.Ok;   // 이미 정지 — 중단은 멱등

            try
            {
                // 중단은 토출 중에 보낼 수 있는 유일한 명령이라 EnsureCanTalk 를 거치지 않는다.
                int rc = RjetNative.RJETstopSpitting();
                _isSpitting = false;

                if (rc == 1) return SpitAbortResult.Ok;

                _log?.Invoke("토출 중단 실패 — " + RjetNative.LastError());
                return SpitAbortResult.Failed;
            }
            catch (Exception ex)
            {
                _log?.Invoke("토출 중단 중 예외 — " + ex.Message);
                return SpitAbortResult.Failed;
            }
        }

        /// <summary>
        /// 화면이 닫힐 때 토출이 남지 않게 한다. 남겨 두면 잉크가 계속 나간다.
        /// </summary>
        public override void Dispose()
        {
            if (!_isSpitting) return;
            try { TryAbort(); } catch { /* 종료를 막지 않는다 */ }
            _session.MarkIdle();
        }
    }
}
