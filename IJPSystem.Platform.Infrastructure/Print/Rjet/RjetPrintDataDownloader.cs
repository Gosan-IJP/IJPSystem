using System;
using System.Collections.Generic;

namespace IJPSystem.Platform.Infrastructure.Print.Rjet
{
    /// <summary>
    /// 발사 지도를 RJet 이 받는 모양으로 바꿔 <b>PC 에 들고 있는</b> 쪽.
    /// <see cref="IPrintDataDownloader"/> 의 RJet 자리다.
    ///
    /// <para><b>★Meteor 쪽과 역할 분담이 다르다.</b> Meteor 전송기는 여기서 엔진 메모리에
    /// 실제로 올리고 버퍼 번호를 받아 온다. RJet 드라이버의 픽셀 메모리는 순차 하나라
    /// 번호로 가리킬 장이 없어서, 여기서는 <b>변환만</b> 하고 실제 쓰기는 스와스 직전
    /// (<see cref="RjetPrintJob.SendImage"/>)에 한다. 까닭은 <see cref="RjetImageStore"/>
    /// 주석에 있다.</para>
    ///
    /// <para>그래서 이 클래스가 막는 것은 <b>전송 실패</b>가 아니라 <b>변환 실패</b>다 —
    /// 엔코더 분해능보다 촘촘한 스캔 스텝, 헤드 폭보다 넓은 패턴 같은 것들이고, 전부
    /// 잉크가 나가기 전에 걸러진다.</para>
    /// </summary>
    public sealed class RjetPrintDataDownloader : IPrintDataDownloader
    {
        private readonly RjetSession _session;
        private readonly RjetImageStore _store;
        private readonly Action<string>? _log;

        private List<uint> _ids = new();
        private string? _detail;

        public RjetPrintDataDownloader(RjetImageStore store, Action<string>? log = null)
            : this(RjetSession.Shared, store, log) { }

        /// <summary>세션을 주입하는 생성자 — 시험에서 쓴다.</summary>
        public RjetPrintDataDownloader(RjetSession session, RjetImageStore store, Action<string>? log = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _store   = store   ?? throw new ArgumentNullException(nameof(store));
            _log     = log;
        }

        public string Name => "RJet 픽셀 변환";

        /// <summary>
        /// 변환할 수 있는가. ★여기서 UData 를 <b>연다</b>(열기는 멱등이고 두 번째부터는 공짜다).
        ///
        /// <para>속성에서 장치를 여는 것이 좋은 모양은 아니지만, <c>PrintJobController</c> 가
        /// 적재 직전에 보는 유일한 문이라 이 자리에 연결 확인이 있어야 한다. 실패해도
        /// 예외를 던지지 않고 <see cref="NotReadyReason"/> 에 사유만 남는다.</para>
        /// </summary>
        public bool IsReady => (_session.IsOpen || _session.Open()) && _store.EncoderUmPerCount > 0;

        public string? NotReadyReason
        {
            get
            {
                string? why = _session.NotReadyReason;
                if (why != null) return why;

                if (_store.EncoderUmPerCount <= 0)
                    return "엔코더 1카운트의 이동량[µm]이 설정되지 않았습니다 — " +
                           "이 값 없이는 픽셀의 엔코더 좌표를 계산할 수 없습니다.";

                int nz = _session.NozzleCountOf(_store.HeadIndex);
                if (nz <= 0)
                    return $"헤드 드라이버 #{_store.HeadIndex} 의 노즐 수를 읽지 못했습니다 — " +
                           "드라이버 번호와 연결을 확인하세요.";

                return null;
            }
        }

        /// <summary>
        /// 장마다 변환해서 들고 있는다. 드라이버로는 <b>아직 아무것도 나가지 않는다</b>.
        /// </summary>
        public void Download(PrintJob job)
        {
            if (job == null) throw new ArgumentNullException(nameof(job));

            int nz = _session.NozzleCountOf(_store.HeadIndex);
            if (nz <= 0)
                throw new InvalidOperationException(
                    NotReadyReason ?? $"헤드 드라이버 #{_store.HeadIndex} 의 노즐 수를 읽지 못했습니다.");

            // 장이 여러 개면 전부 쓴다 — 첫 장만 쓰면 나머지 폭·패스가 같은 그림으로
            // 되풀이 찍힌다(PrintJobFile.Load 가 전부 읽는 것과 같은 이유).
            var images = job.Images.Count > 0 ? job.Images : new[] { job.Pattern };

            var blocks = new List<RjetPixelBlock>(images.Count);
            long totalPixels = 0, totalBytes = 0;

            for (int i = 0; i < images.Count; i++)
            {
                // ★스와스마다 엔코더를 0 으로 되돌리고 시작한다(RjetPrintJob.StartJob 의
                //   resetPosition). 그래서 모든 장의 시작 카운트가 0 이다 — 장마다 다른
                //   시작점을 주면 되감기와 어긋난다.
                var block = RjetPixelData.FromPattern(
                    images[i],
                    _store.EncoderUmPerCount,
                    nozzleCount: nz,
                    startCount: 0,
                    reverseNozzleOrder: _store.ReverseNozzleOrder);

                blocks.Add(block);
                totalPixels += block.PixelCount;
                totalBytes  += block.TotalBytes;

                _log?.Invoke($"변환 {i + 1}/{images.Count} — {block.Describe()}");
            }

            _store.Set(blocks);

            _ids = new List<uint>(blocks.Count);
            for (int i = 0; i < blocks.Count; i++) _ids.Add((uint)i);

            _detail = $"{blocks.Count}장 변환, 픽셀 {totalPixels:N0}개 / {totalBytes:N0}바이트 " +
                      $"(헤드 #{_store.HeadIndex}, {nz}노즐, 엔코더 {_store.EncoderUmPerCount:F3}µm/카운트)";
            _log?.Invoke(_detail);
        }

        /// <summary>
        /// 들고 있던 것을 버린다. 드라이버 픽셀 메모리도 되감아 둔다 — 다음 작업이 앞
        /// 데이터 위에 이어 쓰면 엉뚱한 자리를 찍는다.
        /// </summary>
        public void Release()
        {
            _store.Clear();
            _ids = new List<uint>();
            _detail = null;

            if (!_session.CanTalkToDriver) return;   // 구동 중이면 건드리지 않는다

            try { RjetNative.RJETrewindMemory(_store.HeadIndex); }
            catch (Exception ex) { _log?.Invoke("픽셀 메모리 되감기 실패(무시) — " + ex.Message); }
        }

        /// <summary>
        /// 무엇이 변환됐는가. ★Meteor 와 달리 "드라이버에 들어간 양" 이 아니다 —
        /// 실제로 내려간 바이트는 스와스마다 <c>RJETgetLastSize</c> 로 로그에 남는다.
        /// </summary>
        public string? LastTransferDetail => _detail;

        /// <summary>
        /// ★<b>드라이버 버퍼 핸들이 아니라 목록 순번</b>이다(0, 1, 2 …).
        /// RJet 에는 번호로 가리킬 버퍼가 없다. 인쇄 명령은 이 번호로 어느 장을 쓸지
        /// 고르고, 실제 쓰기는 그때 일어난다.
        /// </summary>
        public IReadOnlyList<uint> BufferIds => _ids;
    }
}
