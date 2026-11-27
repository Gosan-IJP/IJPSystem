using System;
using System.Runtime.InteropServices;

namespace IJPSystem.Platform.Infrastructure.Print.Rjet
{
    /// <summary>
    /// <c>RJetDLL.dll</c> 선언만 모아 둔 자리. <b>밖에서는 보이지 않는다</b>(internal) —
    /// 네이티브 이름이 새면 화면·시퀀스가 벤더에 묶인다. Meteor 쪽이 <c>Ttp.Meteor</c> 를
    /// Infrastructure 안에만 두는 것과 같은 규칙이다.
    ///
    /// <para><b>★이름이 매뉴얼과 다르다.</b> 매뉴얼(Revision D, 2016-12-15)은 <c>init</c>,
    /// <c>setFG</c>, <c>writePixel</c> 로 적지만 실제 export 는 <c>RJETinit</c>,
    /// <c>RJETsetFG</c>, <c>RJETwritePixel</c> 다. 여기 적힌 이름은 고산 1호기 설치본의
    /// DLL(1,401,856바이트, 2022-04-26 빌드, export 105개)에서 직접 읽은 것이다.
    /// LED·AWG·EPU 쪽은 접두사가 없다(<c>LEDdelay</c>, <c>AWGsetFG</c>, <c>EPUgetX</c>).</para>
    ///
    /// <para><b>★x64 전용이다.</b> 그 DLL 은 PE32+/AMD64 다. 지금 앱은
    /// <c>PlatformTarget=x86</c>(Meteor 가 x86 만 있어서)이라 <b>이 선언들은 호출되는 순간
    /// <see cref="BadImageFormatException"/> 이 난다</b>. 그래서 <see cref="RjetSession"/> 이
    /// 호출 전에 비트수를 먼저 보고 막는다 — 자세한 사정은 그쪽 주석에 있다.</para>
    ///
    /// <para><b>호출 규약을 고민할 필요가 없다.</b> x64 Windows 는 ABI 가 하나뿐이라
    /// cdecl/stdcall 선택이 무의미하다(x86 이었다면 틀리면 스택이 깨지는 자리다).</para>
    ///
    /// <para><b>반환값 규약</b>: 대부분 <c>1</c>=성공, <c>0</c>=실패다. 실패하면
    /// <see cref="RJETgetErrorMessage"/> 가 사유를 들고 있다 — 반환값만 보고 넘기면
    /// 무엇이 틀렸는지 영영 모른다.</para>
    ///
    /// <para><b>여기 없는 export</b>: DLL 에는 매뉴얼에 없는 함수가 더 있다. 시그니처를
    /// 모르는 것을 추측해서 선언해 두면 누가 부르는 순간 인수가 어긋나므로 <b>일부러 비워
    /// 두었다</b>. 목록은 파일 끝 주석에 있고, CHM 이나 testApplication 으로 확인한 뒤
    /// 하나씩 옮긴다.</para>
    /// </summary>
    internal static class RjetNative
    {
        /// <summary>
        /// 네이티브 DLL 이름. 탐색 경로는 <b>실행 파일 폴더</b>다 — <c>lib\Rjet\x64\</c> 에서
        /// 출력 폴더로 복사돼야 한다(<c>lib\Rjet\x64\README.md</c>).
        /// </summary>
        public const string Dll = "RJetDLL.dll";

        // ── 초기화·열거 ────────────────────────────────────────────────────

        /// <summary>UData 를 연다. <paramref name="id"/> 가 −1 이면 아무 것이나 잡는다.</summary>
        [DllImport(Dll)] public static extern int RJETinit(int id);

        /// <summary>붙어 있는 헤드 드라이버 개수. 인덱스는 0부터다.</summary>
        [DllImport(Dll)] public static extern int RJETgetHeadDriverCount();

        /// <summary>그 헤드의 노즐 수. RD16B 면 16 이다.</summary>
        [DllImport(Dll)] public static extern int RJETgetNozzleCount(int headIndex);

        /// <summary>노즐 열(row) 수.</summary>
        [DllImport(Dll)] public static extern int RJETgetRowCount(int headIndex);

        /// <summary>그 열에 속한 노즐 수.</summary>
        [DllImport(Dll)] public static extern int RJETgetRow(int headIndex, int row);

        /// <summary>열의 스캔방향 어긋남. 칩 헤드의 <c>RowOffset</c> 과 같은 성격이다.</summary>
        [DllImport(Dll)] public static extern double RJETgetRowOffset(int headIndex, int row);

        /// <summary>그 헤드가 담을 수 있는 파형 개수.</summary>
        [DllImport(Dll)] public static extern int RJETgetWaveformCount(int headIndex);

        /// <summary>
        /// 마지막 실패 사유(<c>char*</c>). <b>성공했을 때의 값은 믿지 않는다</b> —
        /// 지워지는지 매뉴얼에 적혀 있지 않다. 실패한 직후에만 읽을 것.
        /// </summary>
        [DllImport(Dll)] public static extern IntPtr RJETgetErrorMessage();

        // ── 파형 ───────────────────────────────────────────────────────────

        /// <summary>
        /// 채널 하나의 파형. <paramref name="cp"/> 는 제어점 <c>{t,V, t,V, …}</c> 이고
        /// <paramref name="nCP"/> 는 <b>제어점 수</b>(배열 길이의 절반)다.
        ///
        /// <para>★<b>채널이 노즐이다</b> — RD16B 는 0~15, SG1024V 는 0~7, RD256QV 는 0~1,
        /// RDFAB 는 0 뿐이다. 즉 16노즐 헤드는 <b>노즐마다 파형이 다를 수 있다</b>.
        /// 지금 <c>WaveformRepository</c> 의 <c>.ComA</c>/<c>.ComB</c> 파일 모델로는
        /// 표현할 수 없는 자유도다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int RJETsetFG(int headIndex, int channel, int nCP, double[] cp);

        /// <summary>VersaDrop(다단 토출) 설정. RD16B 에는 이 기능이 없다 — 방울 단계가 1비트뿐이다.</summary>
        [DllImport(Dll)]
        public static extern int RJETsetVersaDrop(int headIndex, double t1, double t2,
            double a1, double b1, double c1, double a2, double b2, double c2,
            double a3, double b3, double c3);

        // ── 토출(스핏) ─────────────────────────────────────────────────────

        /// <summary>그 노즐을 토출 대상에 넣거나 뺀다. 노즐 번호는 0부터다.</summary>
        [DllImport(Dll)] public static extern int RJETselectSpittingNozzle(int headIndex, int nozzle, int onOff);

        /// <summary>토출 준비 — 쓸 파형 번호를 고른다.</summary>
        [DllImport(Dll)] public static extern int RJETenableSpitting(int headIndex, int activeWave);

        /// <summary>
        /// 토출 개시. ★<b>단위가 kHz 다</b>(Hz 아님). <paramref name="nDrop"/> 가 0 이면 무한.
        ///
        /// <para>화면·설정은 Hz 로 다루므로(<c>SpitSettings.FrequencyHz</c>) 넘기기 전에
        /// 1000 으로 나눠야 한다. 1000 배 틀리면 헤드가 멀쩡히 돌면서 아무것도 안 보인다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int RJETstartSpitting(double kHz, int nDrop);

        /// <summary>실제로 멈췄는가. 1 이면 정지.</summary>
        [DllImport(Dll)] public static extern int RJETisSpittingStopped();

        /// <summary>토출 중단.</summary>
        [DllImport(Dll)] public static extern int RJETstopSpitting();

        // ── 트리거 ─────────────────────────────────────────────────────────

        /// <summary>외부 트리거 사용 여부.</summary>
        [DllImport(Dll)] public static extern int RJETuseExternalTrigger(int onOff);

        /// <summary>
        /// UData 버스 트리거의 출처.
        ///
        /// <para><c>−1</c>(기본) = Encoder 모듈의 <b>토출 트리거</b>. <c>0</c> 이상 = 그 번호
        /// PControl 채널의 <b>픽셀 인쇄 트리거</b>. 드랍와처는 −1 이면 토출 1발마다,
        /// 인쇄 중 관찰은 채널 번호를 주면 찍히는 픽셀마다 동기된다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int RJETsetBusTriggerSource(int source);

        // ── 인쇄 데이터 ────────────────────────────────────────────────────

        /// <summary>픽셀 쓰기 시작.</summary>
        [DllImport(Dll)] public static extern int RJETbeginWritePixel(int headIndex);

        /// <summary>
        /// 픽셀을 쓴다 — <b>찍을 자리만</b> 보낸다.
        ///
        /// <para><paramref name="pixelPosition"/> 은 <b>엔코더 카운트</b>이고 인쇄 순서대로
        /// 늘어나야 한다. <paramref name="pixelData"/> 는 <b>노즐당 1바이트</b>이므로 길이가
        /// <c>nPixel × 노즐수</c> 다. 압축은 드라이버가 안에서 한다.</para>
        ///
        /// <para>Meteor 의 MSB-first DWORD 포장(<c>MeteorImageBuffer.Pack</c>)과 달리 비트를
        /// 우리가 모을 일이 없다 — 대신 <b>엔코더 좌표를 PC 가 계산해야</b> 한다.
        /// 그 셈은 <see cref="RjetPixelData"/> 에 있다.</para>
        /// </summary>
        [DllImport(Dll)]
        public static extern int RJETwritePixel(int headIndex, int nPixel, int[] pixelPosition, byte[] pixelData);

        /// <summary>픽셀 쓰기 끝.</summary>
        [DllImport(Dll)] public static extern int RJETendWritePixel(int headIndex);

        /// <summary>직전에 실제로 내려간 바이트 수. 전송 확인용이다.</summary>
        [DllImport(Dll)] public static extern int RJETgetLastSize(int headIndex);

        // ── 인쇄 ───────────────────────────────────────────────────────────

        /// <summary>엔코더 위치를 0 으로. 인쇄 좌표의 기준점이다(Meteor 의 <c>PiSetHome</c> 자리).</summary>
        [DllImport(Dll)] public static extern int RJETresetPosition();

        /// <summary>현재 엔코더 카운트.</summary>
        [DllImport(Dll)] public static extern int RJETgetPosition();

        /// <summary>인쇄 개시 — 이후 엔코더가 돌면 발사된다.</summary>
        [DllImport(Dll)] public static extern int RJETstartPrinting(int headIndex);

        /// <summary>인쇄 중단.</summary>
        [DllImport(Dll)] public static extern int RJETstopPrinting(int headIndex);

        /// <summary>써 둔 픽셀 메모리를 처음으로 되돌린다 — 같은 데이터를 다시 찍거나 덮어쓸 때.</summary>
        [DllImport(Dll)] public static extern int RJETrewindMemory(int headIndex);

        // ── 히터 ───────────────────────────────────────────────────────────

        /// <summary>목표 온도[℃]. SG1024V·RD16B 가 지원한다(매뉴얼 20-9).</summary>
        [DllImport(Dll)] public static extern int RJETsetHeater(int headIndex, double temperature);

        [DllImport(Dll)] public static extern int RJETenableHeater(int headIndex);

        /// <summary>현재 온도[℃].</summary>
        [DllImport(Dll)] public static extern double RJETgetHeater(int headIndex);

        [DllImport(Dll)] public static extern int RJETdisableHeater(int headIndex);

        // ── LED 드라이버 모듈 ──────────────────────────────────────────────
        //
        // ★이것이 iCore 를 대체할 수 있는 자리다. 고산 1호기 드랍와처가 실제로 쓰는 길이고
        //   (SW Luncher.vi 가 LEDuseBusTrigger + setBusTriggerSource + LEDsetCount +
        //    LEDBrightness 를 걸고, 드랍와처 화면이 LEDdelay 만 만진다), 그 장비에는
        //   DAQ 보드가 없다. 카메라도 트리거하지 않는다 — IMAQdx 는 Open → Configure Grab →
        //   Grab2 뿐인 자유실행이고, 발광이 전부 같은 위상이라 방울이 정지해 보인다.

        /// <summary>LED 모듈 개수. 0 이면 그 UData 에 LED 모듈이 없다.</summary>
        [DllImport(Dll)] public static extern int LEDgetCount();

        /// <summary>버스 트리거로 쓴다 — 토출·인쇄에 자동으로 동기된다(권장).</summary>
        [DllImport(Dll)] public static extern int LEDuseBusTrigger(int ledIndex);

        /// <summary>외부 트리거(BNC) 로 쓴다.</summary>
        [DllImport(Dll)] public static extern int LEDuseExternalTrigger(int ledIndex);

        /// <summary>
        /// 내부 주파수원으로 쓴다. ★<b>동기가 끊긴다</b> — 임의 위상에서 찍은 그림이 되어
        /// 액적 속도값을 믿을 수 없다. iCore 를 Internal(0)로 두었을 때와 같은 함정이고
        /// (<c>StrobeConfig.json</c> <c>_comment9</c>), 고산 1호기도 쓰지 않는다.
        /// </summary>
        [DllImport(Dll)] public static extern int LEDuseInternalTrigger(int ledIndex);

        /// <summary>
        /// 발광 지연과 지속[µs]. 둘 다 0.02~10,000 (20ns 해상도).
        ///
        /// <para>지금 10호기는 이것을 2단으로 만든다 — DAQ 의 조(coarse) 지연
        /// <c>LedDelayUs</c> 와 iCore 내부 레지스터 0x314(실장 890~900µs). 이 한 번의 호출이
        /// 그 둘을 합친다. 지속은 iCore 의 내부 Duration(실측 10.0µs) 자리다.</para>
        ///
        /// <para>★토출이 도는 중에 불러도 된다 — 고산 1호기 드랍와처 화면이 startSpitting 과
        /// stopSpitting <b>사이에서</b> 이것만 만진다. 매뉴얼 21-1 의 "토출 중 통신 금지" 는
        /// 헤드 드라이버에만 걸리는 말이다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int LEDdelay(int ledIndex, int channel, double delayUs, double durationUs);

        /// <summary>
        /// 구동 전압[V] — 0~14.5, 4mV 해상도.
        ///
        /// <para>★지금은 밝기를 앱에서 못 바꾼다(iPulse Configurator 전용). 이쪽으로 오면
        /// 코드에서 조절된다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int LEDBrightness(int ledIndex, int channel, double volts);

        /// <summary>
        /// 발광 횟수. 0 이면 무한.
        ///
        /// <para>★<b>분주기가 아니다</b>(버스트 횟수다). 버스 트리거를 걸면 토출 1발마다
        /// 1회 발광하고, ÷N 은 어디에도 없다. 지금 체인의 ÷100 은 카메라 프레임레이트를
        /// 정하던 것이지 발광 주기가 아니었다 — 카메라를 자유실행으로 두면 필요가 없다.</para>
        /// </summary>
        [DllImport(Dll)] public static extern int LEDsetCount(int ledIndex, int count);

        /// <summary>내부 주파수원[Hz]. ★Internal 트리거에서만 뜻이 있다.</summary>
        [DllImport(Dll)] public static extern int LEDsetFrequency(int ledIndex, double hz);

        /// <summary>TRIG OUT 극성. iCore·카메라에 물릴 때 맞춘다.</summary>
        [DllImport(Dll)] public static extern int LEDsetTrigOutPolarity(int ledIndex, int normalLow);

        [DllImport(Dll)] public static extern int LEDstart(int ledIndex);
        [DllImport(Dll)] public static extern int LEDstop(int ledIndex);

        /// <summary>버스트가 끝났는가(무한이면 끝나지 않는다).</summary>
        [DllImport(Dll)] public static extern int LEDisfinish(int ledIndex);

        // ── ★시그니처 미확인 — 매뉴얼에 없는 export ─────────────────────────
        //
        // DLL 에는 있는데 매뉴얼(Revision D, 2016)에 없다. 인수를 추측해 선언해 두면
        // 부르는 순간 어긋나므로 비워 둔다. CHM(hh.exe -decompile) 이나 제조사
        // testApplication 으로 확인한 뒤 위로 옮길 것.
        //
        //   진단·보호   RJETgetDCDCVoltage, RJETgetPCBTemperature, RJETisOverCurrent,
        //               RJETisOverTemperature, RJETisHighVoltageFailed, RJETgetSlotPosition
        //               → IHeadStatusSource 에 들어갈 값들이다. Meteor 보다 오히려 풍부하다.
        //   트리거      RJETsetTriggerDelay, RJETsetTriggerDuration
        //               → 헤드 드라이버 쪽에도 지연·지속이 있다는 뜻. LED 모듈 없이
        //                 iCore 로 주는 길(B안)이 여기다.
        //   에뮬레이터  RJETenableEmulator, RJETstartEmulation, RJETstopEmulation,
        //               RJETresetEmulator, RJETisEmulationStopped, RJETdisableEmulator
        //               → ★하드웨어 없이 검증할 수 있다. DriverMode.Head="Virtual" 이
        //                 흉내가 아니라 실제 드라이버 경로가 될 수 있는 자리.
        //   파형        RJETsetFGM, RJETsetFGMV, RJETsetFGV, RJETgetWaveform, RJETsetYChannel
        //   레지스터    RJETread, RJETwrite, RJETreadDriver, RJETwriteDriver
        //   기타        RJETloadFirmware, RJETselfTestMode, RJETgetErrorMessageCS,
        //               RJETenableSpittingWithPrintingData, RJETdebugMemoryCheck/Write
        //
        // 다른 모듈(AWG 12개 · EPU 18개)도 전부 들어 있다. 쓸 일이 생기면 그때 선언한다.

        /// <summary>네이티브가 돌려준 실패 사유. 없으면 빈 문자열.</summary>
        public static string LastError()
        {
            try
            {
                IntPtr p = RJETgetErrorMessage();
                return p == IntPtr.Zero ? "" : (Marshal.PtrToStringAnsi(p) ?? "");
            }
            catch
            {
                // 사유를 읽다가 또 실패하면 원래 실패를 가리지 않도록 조용히 비운다.
                return "";
            }
        }
    }
}
