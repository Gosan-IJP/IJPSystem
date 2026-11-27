using System;
using System.Collections.Generic;

namespace IJPSystem.Platform.Infrastructure.Print.Rjet
{
    /// <summary>
    /// UData 를 <b>혼자 소유</b>하는 자리. 열기·열거·실패 사유·배타 구간을 전부 여기서 본다.
    ///
    /// <para><b>왜 하나여야 하나</b>: <c>RJetDLL</c> 은 프로세스 전역 상태다
    /// (<c>RJETinit</c> 로 USB 모듈을 잡고, 그 뒤 모든 함수가 그 연결을 쓴다). 전송기·명령·
    /// 스핏·상태가 각자 열면 서로 뺏는다 — Meteor 에서 <c>MeteorStatusMonitor</c> 가 프린터
    /// 세션을 혼자 들고 있는 것과 같은 이유다(프린터는 한 프로세스만 소유 가능).</para>
    ///
    /// <para><b>★배타 구간이 있다.</b> 매뉴얼 21-1: <i>"During spitting/printing, you can not
    /// communicate with the drivers except the 'stop' command."</i> Meteor 에는 없던 제약이라
    /// 설계에 드러나 있어야 한다 — 그래서 상태 폴링이 <see cref="CanTalkToDriver"/> 를 보고
    /// 쉬고, 다른 호출은 <see cref="EnsureCanTalk"/> 에서 막힌다. 모르고 부르면 드라이버가
    /// 거부하는 정도가 아니라 <b>인쇄 중인 데이터가 틀어질</b> 수 있다.</para>
    ///
    /// <para>금지 대상은 <b>헤드 드라이버</b>뿐이다. LED·AWG·EPU 는 별개 UData 모듈이라
    /// 토출 중에도 만질 수 있다 — 고산 1호기 드랍와처 화면이 토출이 도는 중에 <c>LEDdelay</c>
    /// 를 바꾸는 것으로 확인된다. 그래서 LED 쪽에는 이 문을 걸지 않는다.</para>
    /// </summary>
    public sealed class RjetSession : IDisposable
    {
        /// <summary>UData 하나를 앱 전체가 같이 쓴다. 테스트는 <see cref="RjetSession()"/> 로 따로 만든다.</summary>
        public static RjetSession Shared { get; } = new RjetSession();

        private readonly object _gate = new();
        private bool _opened;
        private string? _blockedReason;
        private int[] _nozzleCounts = Array.Empty<int>();

        /// <summary>테스트·진단에서 쓸 별도 인스턴스. 실제 장비는 <see cref="Shared"/> 하나다.</summary>
        public RjetSession() { }

        /// <summary>사람이 읽을 이름 — 화면·로그에 "무엇으로" 를 남긴다.</summary>
        public string Name => "RJet UData";

        /// <summary>열려 있는가. 열어 본 적이 없으면 false 다(여기서 열지는 않는다).</summary>
        public bool IsOpen { get { lock (_gate) return _opened; } }

        /// <summary>붙어 있는 헤드 드라이버 수. 안 열렸으면 0.</summary>
        public int HeadCount { get { lock (_gate) return _nozzleCounts.Length; } }

        /// <summary>그 헤드의 노즐 수. 범위를 벗어나면 0.</summary>
        public int NozzleCountOf(int headIndex)
        {
            lock (_gate)
                return headIndex >= 0 && headIndex < _nozzleCounts.Length ? _nozzleCounts[headIndex] : 0;
        }

        /// <summary>
        /// 지금 헤드 드라이버에 말을 걸어도 되는가. 토출·인쇄 중이면 false 다.
        ///
        /// <para>상태 폴링이 이것을 봐야 한다 — 벤더별 분기를 폴링 타이머에 넣는 대신
        /// 드라이버가 스스로 "지금은 안 된다"고 말하게 둔다.</para>
        /// </summary>
        public bool CanTalkToDriver { get { lock (_gate) return _opened && !Busy; } }

        /// <summary>토출이나 인쇄가 도는 중인가. <see cref="MarkBusy"/>/<see cref="MarkIdle"/> 가 세운다.</summary>
        public bool Busy { get; private set; }

        /// <summary>
        /// 못 쓰는 이유 — <b>무엇을 하면 되는지</b>까지 말한다. 쓸 수 있으면 null.
        ///
        /// <para>절대 예외를 던지지 않는다. 화면이 띄우는 유일한 설명이라 여기서 던지면
        /// 사용자는 "왜 안 되는지" 를 영영 못 본다(<c>IPrintDataDownloader.NotReadyReason</c>
        /// 과 같은 약속).</para>
        /// </summary>
        public string? NotReadyReason
        {
            get
            {
                lock (_gate)
                {
                    if (_blockedReason != null) return _blockedReason;

                    // ★먼저 비트수를 본다. 호출해 보고 알면 BadImageFormatException 이
                    //   먼저 터지고, 그 메시지는 "왜 x86 인가" 를 설명해 주지 않는다.
                    if (!Environment.Is64BitProcess)
                        return "RJet 드라이버(RJetDLL.dll)는 x64 전용인데 앱이 x86 으로 돌고 있습니다 — " +
                               "앱을 x64 로 빌드해야 합니다. 지금 x86 인 이유는 Meteor 로, " +
                               "두 헤드 드라이버는 한 프로세스에 같이 들어갈 수 없습니다.";

                    if (!_opened) return "UData 를 아직 열지 않았습니다.";
                    return null;
                }
            }
        }

        /// <summary>
        /// UData 를 연다. 이미 열렸으면 아무것도 하지 않는다.
        ///
        /// <para>실패를 <b>숨기지 않는다</b> — 사유를 <see cref="NotReadyReason"/> 에 남기고
        /// false 를 돌린다. 조용히 가상으로 떨어지면 붙지도 않은 헤드가 초록불로 보인다.</para>
        /// </summary>
        /// <param name="id">UData 번호. −1 이면 아무 것이나 잡는다.</param>
        public bool Open(int id = -1)
        {
            lock (_gate)
            {
                if (_opened) return true;
                if (!Environment.Is64BitProcess) return false;   // 사유는 NotReadyReason 이 말한다

                try
                {
                    if (RjetNative.RJETinit(id) != 1)
                    {
                        _blockedReason = "UData 를 열지 못했습니다 — " + Describe(RjetNative.LastError()) +
                                         " USB 연결과 장치 관리자를 확인하세요.";
                        return false;
                    }

                    int heads = RjetNative.RJETgetHeadDriverCount();
                    if (heads <= 0)
                    {
                        _blockedReason = "UData 는 열렸는데 헤드 드라이버가 하나도 안 보입니다 — " +
                                         "드라이버 전원과 보드 간 연결을 확인하세요.";
                        return false;
                    }

                    var counts = new int[heads];
                    for (int h = 0; h < heads; h++) counts[h] = RjetNative.RJETgetNozzleCount(h);

                    _nozzleCounts = counts;
                    _opened = true;
                    _blockedReason = null;
                    return true;
                }
                catch (DllNotFoundException)
                {
                    _blockedReason = $"{RjetNative.Dll} 을 찾지 못했습니다 — " +
                                     @"lib\Rjet\x64\ 의 DLL 이 실행 폴더로 복사되는지 확인하세요.";
                    return false;
                }
                catch (BadImageFormatException)
                {
                    // 비트수 검사를 통과했는데도 여기 오면 DLL 자체가 x86 이거나 깨진 것이다.
                    _blockedReason = $"{RjetNative.Dll} 을 적재할 수 없습니다(비트수 불일치) — " +
                                     "x64 DLL 인지 확인하세요.";
                    return false;
                }
                catch (Exception ex)
                {
                    _blockedReason = "UData 를 여는 중 실패했습니다 — " + ex.Message;
                    return false;
                }
            }
        }

        /// <summary>
        /// 헤드 드라이버 호출 직전에 부른다. 배타 구간이면 던진다.
        ///
        /// <para>중단 명령은 예외다 — 토출·인쇄 중에 보낼 수 있는 유일한 것이라
        /// 이 문을 거치지 않는다.</para>
        /// </summary>
        public void EnsureCanTalk(string what)
        {
            lock (_gate)
            {
                if (!_opened)
                    throw new InvalidOperationException(
                        $"{what}: UData 가 열려 있지 않습니다 — {NotReadyReason}");

                if (Busy)
                    throw new InvalidOperationException(
                        $"{what}: 토출·인쇄가 도는 중입니다. RJet 드라이버는 이때 중단 명령 외의 " +
                        "통신을 받지 않습니다 — 먼저 멈추세요.");
            }
        }

        /// <summary>토출·인쇄 개시 직후에 세운다.</summary>
        public void MarkBusy() { lock (_gate) Busy = true; }

        /// <summary>정지가 <b>확인된 뒤</b>에 내린다 — 명령을 보낸 시점이 아니다.</summary>
        public void MarkIdle() { lock (_gate) Busy = false; }

        /// <summary>
        /// 네이티브 호출 결과를 검사한다. 실패면 드라이버가 들고 있는 사유를 붙여 던진다.
        /// </summary>
        public static void Check(int rc, string call)
        {
            if (rc == 1) return;
            throw new InvalidOperationException($"RJet {call} 실패 — {Describe(RjetNative.LastError())}");
        }

        private static string Describe(string nativeMessage)
            => string.IsNullOrWhiteSpace(nativeMessage) ? "(드라이버가 사유를 남기지 않았습니다)" : nativeMessage;

        /// <summary>진단 화면에 뿌릴 한 줄.</summary>
        public string Describe()
        {
            lock (_gate)
            {
                if (!_opened) return NotReadyReason ?? "미연결";
                var parts = new List<string>(_nozzleCounts.Length);
                for (int h = 0; h < _nozzleCounts.Length; h++) parts.Add($"#{h} {_nozzleCounts[h]}노즐");
                return $"드라이버 {_nozzleCounts.Length}대 — " + string.Join(", ", parts) +
                       (Busy ? " (구동 중)" : "");
            }
        }

        /// <summary>
        /// 닫는다. ★<b>매뉴얼에 종료 함수가 없다</b> — <c>RJETinit</c> 의 짝이 export 에 없다.
        /// 그래서 여기서는 우리 쪽 상태만 내린다. 프로세스가 끝나면 드라이버가 풀린다는
        /// 전제이고, 실물에서 재연결이 되는지 확인할 항목이다.
        /// </summary>
        public void Dispose()
        {
            lock (_gate)
            {
                _opened = false;
                Busy = false;
                _nozzleCounts = Array.Empty<int>();
            }
        }
    }
}
