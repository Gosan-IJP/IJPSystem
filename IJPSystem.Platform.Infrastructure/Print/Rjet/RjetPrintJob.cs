using System;
using IJPSystem.Platform.Domain.Models.Printing;   // IPrintJobCommands

namespace IJPSystem.Platform.Infrastructure.Print.Rjet
{
    /// <summary>
    /// RJet 인쇄 명령. <see cref="IPrintJobCommands"/> 의 RJet 자리다.
    ///
    /// <para><b>순서</b>:
    /// <code>
    ///   StartJob   : resetPosition + useExternalTrigger(1)      ; 엔코더 기준점 = 인쇄 원점
    ///   스와스마다 : StartSwath(방향)
    ///                SendImage → rewindMemory + beginWritePixel + writePixel + endWritePixel
    ///                          + startPrinting                  ; 여기서 발사가 무장된다
    ///                (스캔축 주행 — 엔코더가 돌면서 찍힌다)
    ///                EndSwath → stopPrinting
    ///   EndJob     : (남은 구동 정리)
    /// </code></para>
    ///
    /// <para><b>★데이터를 여기서 쓴다.</b> Meteor 는 적재 때 엔진에 올려 두고 여기서는 번호로
    /// 가리킬 뿐이지만, RJet 은 픽셀 메모리가 순차 하나라 스와스 직전에 그 장을 써 넣는다.
    /// 토출·인쇄 중에는 드라이버와 통신할 수 없으므로(매뉴얼 21-1) 장을 바꿀 수 있는
    /// 유일한 틈이 스와스 <b>사이</b>다.</para>
    ///
    /// <para><b>트리거는 Meteor 와 같은 모양이다</b> — 명령이 이동보다 먼저다. 무장해 두고
    /// 스캔축을 움직이면 엔코더가 도는 순간 발사된다.</para>
    /// </summary>
    public sealed class RjetPrintJob : IPrintJobCommands
    {
        private readonly RjetSession _session;
        private readonly RjetImageStore _store;
        private readonly Action<string>? _log;
        private readonly object _io = new();

        private bool _printing;

        public RjetPrintJob(RjetImageStore store, Action<string>? log = null)
            : this(RjetSession.Shared, store, log) { }

        public RjetPrintJob(RjetSession session, RjetImageStore store, Action<string>? log = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _store   = store   ?? throw new ArgumentNullException(nameof(store));
            _log     = log;
        }

        public string Name => "RJet 스캔 인쇄";

        /// <summary>
        /// 인쇄 작업 시작. 엔코더를 0 으로 맞추는 것이 좌표의 기준이 된다 —
        /// 캐리지가 인쇄 원점에 있는 상태에서 불러야 한다(Meteor 의 <c>PiSetHome</c> 자리).
        /// </summary>
        public void StartJob(int jobId)
        {
            lock (_io)
            {
                _session.EnsureCanTalk("인쇄 작업 시작");

                RjetSession.Check(RjetNative.RJETresetPosition(), "resetPosition");

                // 엔코더가 발사를 끌게 한다. 이걸 빼면 명령은 멀쩡히 들어가는데 주행해도
                // 아무것도 안 찍힌다.
                RjetSession.Check(RjetNative.RJETuseExternalTrigger(1), "useExternalTrigger(ON)");

                _log?.Invoke($"인쇄 작업 시작 — Job {jobId}, 헤드 #{_store.HeadIndex}, 엔코더 트리거");
            }
        }

        /// <summary>
        /// 스와스 시작.
        ///
        /// <para>★<b>역방향을 아직 낼 수 없다.</b> 네이티브 <c>RJetDLL</c> 에는 헤드 드라이버의
        /// 인쇄 방향을 바꾸는 함수가 없다 — <c>EPUsetDirection</c> 은 EPU 모듈 것이고,
        /// 양방향에 필요한 <c>setNozzleDirection</c>·<c>enableBidirectionalPrint</c>·
        /// <c>setBidirectionalOffset</c> 은 신세대 관리 드라이버(<c>RDriver.dll</c> 의
        /// <c>wRJet</c>)에만 있다.</para>
        ///
        /// <para>그래서 조용히 정방향 데이터를 역방향 주행에 싣지 않고 <b>여기서 멈춘다</b> —
        /// 그렇게 찍으면 그림이 좌우로 뒤집힌 채 글라스에 남고, 다 찍은 뒤에야 안다.
        /// 16노즐 헤드는 스와스가 수십 번이라 양방향이 사실상 필수이므로, 이 제약이
        /// 드라이버 세대 선택을 가른다.</para>
        /// </summary>
        public void StartSwath(bool forward)
        {
            lock (_io)
            {
                if (!forward)
                    throw new NotSupportedException(
                        "RJet 네이티브 드라이버로는 역방향 스와스를 낼 수 없습니다 — " +
                        "인쇄 방향을 바꾸는 함수가 RJetDLL 에 없습니다. " +
                        "단방향으로 돌리거나, 양방향이 필요하면 신세대 관리 드라이버(RDriver)로 " +
                        "가야 합니다.");

                _log?.Invoke("스와스 시작 — 정방향");
            }
        }

        /// <summary>
        /// 이 스와스에 찍을 장을 드라이버에 써 넣고 인쇄를 무장한다.
        ///
        /// <para><paramref name="bufferId"/> 는 <see cref="RjetPrintDataDownloader.BufferIds"/>
        /// 가 내준 <b>목록 순번</b>이다. <paramref name="plane"/>·<paramref name="xLeftPx"/>·
        /// <paramref name="yTopPx"/>·<paramref name="widthPx"/> 는 Meteor 의 자르기 인수라
        /// RJet 에는 대응이 없다 — 위치·노즐이 이미 데이터에 들어 있다. 0 이 아니면
        /// 지켜 줄 수 없는 요청이므로 거부한다.</para>
        /// </summary>
        public void SendImage(uint bufferId, int plane, int xLeftPx, int yTopPx, int widthPx)
        {
            lock (_io)
            {
                _session.EnsureCanTalk($"이미지 전송(#{bufferId})");

                if (xLeftPx != 0 || yTopPx != 0)
                    throw new NotSupportedException(
                        $"RJet 은 이미지 자르기를 받지 않습니다(요청 {xLeftPx},{yTopPx}) — " +
                        "찍을 자리는 변환 때 엔코더 좌표로 굳습니다. 자를 필요가 있으면 " +
                        "패턴을 다시 뽑아야 합니다.");

                if (!_store.TryGet(bufferId, out var block))
                    throw new InvalidOperationException(
                        $"변환된 장 #{bufferId} 이 없습니다(가진 것 {_store.Blocks.Count}장) — " +
                        "[인쇄 데이터 로드] 를 먼저 하세요.");

                int head = _store.HeadIndex;

                // 앞 스와스가 써 둔 것 위에 이어 쓰면 엉뚱한 엔코더 자리를 찍는다.
                RjetSession.Check(RjetNative.RJETrewindMemory(head), "rewindMemory");

                RjetSession.Check(RjetNative.RJETbeginWritePixel(head), "beginWritePixel");
                RjetSession.Check(
                    RjetNative.RJETwritePixel(head, block.PixelCount, block.Positions, block.Data),
                    "writePixel");
                RjetSession.Check(RjetNative.RJETendWritePixel(head), "endWritePixel");

                // 실제로 내려간 양 — 압축되므로 보낸 바이트보다 작다. 0 이면 아무것도
                // 안 들어갔다는 뜻이라 주행해도 안 찍힌다.
                int downloaded = RjetNative.RJETgetLastSize(head);
                _log?.Invoke($"픽셀 전송 — 장 #{bufferId}, {block.Describe()}, " +
                             $"드라이버 수신 {downloaded:N0}바이트" +
                             (plane != 0 ? $" (plane {plane} 은 RJet 에서 쓰이지 않습니다)" : ""));

                if (downloaded <= 0)
                    throw new InvalidOperationException(
                        "드라이버가 받은 픽셀이 0바이트입니다 — 이 상태로 주행하면 아무것도 찍히지 않습니다.");

                RjetSession.Check(RjetNative.RJETstartPrinting(head), "startPrinting");
                _printing = true;
                _session.MarkBusy();   // ★여기서부터 중단 외의 통신이 막힌다
            }
        }

        /// <summary>스와스 끝 — 인쇄를 내려 다음 장을 쓸 수 있게 한다.</summary>
        public void EndSwath()
        {
            lock (_io)
            {
                if (!_printing) return;

                int rc = RjetNative.RJETstopPrinting(_store.HeadIndex);
                _printing = false;
                _session.MarkIdle();   // 통신 금지 해제 — 내려간 것을 확인한 뒤에 푼다

                RjetSession.Check(rc, "stopPrinting");
                _log?.Invoke("스와스 끝");
            }
        }

        /// <summary>
        /// 인쇄 작업 끝. 아직 구동 중이면 내린다 — 중간에 끊긴 작업이 무장된 채 남으면
        /// 다음 주행에서 엉뚱하게 발사된다.
        /// </summary>
        public void EndJob()
        {
            lock (_io)
            {
                if (_printing)
                {
                    try { RjetNative.RJETstopPrinting(_store.HeadIndex); }
                    catch (Exception ex) { _log?.Invoke("인쇄 정리 중 stopPrinting 실패 — " + ex.Message); }
                    _printing = false;
                    _session.MarkIdle();
                }

                _log?.Invoke("인쇄 작업 끝");
            }
        }
    }
}
