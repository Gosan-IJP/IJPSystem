using System;
using System.Diagnostics;
using System.Threading;
using IJPSystem.Platform.Domain.Models.Printing;   // IPrintJobCommands
using Ttp.Meteor;   // PrinterInterfaceCLS, CtrlCmdIds, eJOBTYPE, eRES, eSCANDIR, eRET, eHEADPOWERSTATE

namespace IJPSystem.Platform.Infrastructure.Print.Meteor
{
    /// <summary>
    /// Meteor 인쇄 명령 — <c>PiSendCommand</c> 로 DWORD 배열을 보낸다.
    ///
    /// <para><b>스캔 프린터 시퀀스</b> (SDK 매뉴얼 §10.11.6):
    /// <code>
    ///   PiSetHome()                              ; X 절대 카운터 0 — 이후 좌표의 기준
    ///   PCMD_STARTJOB, JT_SCAN
    ///   패스마다:  PCMD_STARTSCAN(방향) → PCMD_IMAGE_BUFFER → PCMD_ENDDOC
    ///   PCMD_ENDJOB
    /// </code>
    /// 스캔 프린터는 <c>PCMD_STARTFDOC</c>/<c>STARTPDOC</c> 을 쓰지 않는다 —
    /// <c>PCMD_STARTSCAN</c> 이 그 자리이고, <b>스와스 하나가 문서 하나</b>다.</para>
    ///
    /// <para><b>트리거는 자동이다.</b> 매뉴얼: "The print trigger can also be generated
    /// automatically at the start of a print swathe based on the encoder position and direction.
    /// This mode is used in scanning printers." 그래서 PD 센서가 없어도 되고, 명령을 큐에 넣어
    /// 둔 뒤 스캔축을 움직이면 엔코더가 도는 순간 발사된다 — <b>명령이 이동보다 먼저</b>다.</para>
    ///
    /// <para><b>프린터를 열지 않는다.</b> 세션은 MeteorStatusMonitor 가 소유한다(한 프로세스만
    /// 소유 가능). 여기서 열고 닫으면 서로 뺏는다.</para>
    /// </summary>
    public sealed class MeteorPrintJob : IPrintJobCommands
    {
        private readonly Action<string>? _log;
        private readonly eRES _resolution;
        private readonly object _io = new();

        /// <summary>
        /// 기본 해상도(RES_HIGH)로 만든다.
        ///
        /// <para>★Meteor 타입을 <b>생성자에 노출하지 않는다</b> — 노출하면 부르는 쪽(HMI)이
        /// MeteorCLS 를 참조해야 한다. 헤드 SDK 는 Infrastructure 안에만 있어야 하고,
        /// 화면은 <c>IPrintJobCommands</c> 만 알면 된다.</para>
        /// </summary>
        public MeteorPrintJob(Action<string>? log = null) : this(log, eRES.RES_HIGH) { }

        /// <param name="resolution">
        /// cfg 의 <c>[Encoder] Res1/Res2/Res3</c> 이 각각 RES_HIGH/MED/LOW 의 추가 분주다.
        /// S800 cfg 는 Res1=1 이므로 RES_HIGH 가 600dpi 원해상도다.
        /// </param>
        public MeteorPrintJob(Action<string>? log, eRES resolution)
        {
            _log = log;
            _resolution = resolution;
        }

        public string Name => "Meteor 스캔 인쇄";

        /// <summary>헤드 전원이 올라오기를 기다리는 한도. 전원부 램프업에 몇 초 걸린다.</summary>
        public const int HeadPowerTimeoutMs = 15000;

        /// <summary>
        /// 헤드 전원을 올린다. <b>인쇄 개시에 반드시 있어야 한다.</b>
        ///
        /// <para><b>없어서 생긴 일</b>: 저장소 전체에서 <c>PiSetHeadPower</c> 를 부르는 곳은
        /// 스핏 하나뿐이었다(<c>MeteorSpit.Start</c>). 그래서 앱을 띄우고 토출을 한 번도 하지
        /// 않은 채 인쇄를 걸면 <b>헤드 전원이 꺼진 채로 찍었다</b> — 모션은 돌고 오류도 안 나고
        /// 잉크만 안 나온다. 지금까지 안 걸린 것은 작업 전에 늘 토출을 한 번 했기 때문이다
        /// (2026-09-29, S3200 실장에서 드러남).</para>
        ///
        /// <para><c>PiSetHeadPower</c> 는 <b>보내고 끝나지 않는다</b> — HPS_OFF → HPS_HDC →
        /// HPS_HEAD 로 단계를 밟는다. 보내자마자 인쇄를 시작하면 앞 스와스가 전원이 덜 올라온
        /// 상태로 지나간다. 그래서 여기서 기다린다.</para>
        ///
        /// <para>이미 올라가 있으면 <b>아무것도 하지 않는다</b> — 토출로 이미 켜 둔 것을 다시
        /// 건드려 램프업을 되풀이할 이유가 없다.</para>
        /// </summary>
        private void EnsureHeadPower()
        {
            if (ReadHeadPower() == eHEADPOWERSTATE.HPS_HEAD) return;

            _log?.Invoke("헤드 전원을 올립니다 (HPS_HEAD)");
            Check(PrinterInterfaceCLS.PiSetHeadPower((int)eHEADPOWERSTATE.HPS_HEAD), "PiSetHeadPower");

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HeadPowerTimeoutMs)
            {
                if (ReadHeadPower() == eHEADPOWERSTATE.HPS_HEAD)
                {
                    _log?.Invoke($"헤드 전원 ON ({sw.ElapsedMilliseconds}ms)");
                    return;
                }
                Thread.Sleep(200);
            }

            // 여기까지 오면 인쇄를 시작해선 안 된다. 잉크가 안 나오는 채로 한 장을 다 돌고
            // 나면 원인이 전원인지 데이터인지 알 수 없게 된다.
            throw new InvalidOperationException(
                $"헤드 전원이 올라오지 않았습니다(현재 {ReadHeadPower()}, {HeadPowerTimeoutMs / 1000}초 대기). " +
                "다른 프로그램(Meteor Status Monitor·LabVIEW)이 프린터를 점유하고 있지 않은지, " +
                "헤드 전원부와 HDC 연결을 확인하세요.");
        }

        private static eHEADPOWERSTATE ReadHeadPower()
            => PrinterInterfaceCLS.PiGetPrnStatus(out TAppStatus st) == eRET.RVAL_OK
             ? st.HeadPowerState
             : eHEADPOWERSTATE.HPS_OFF;

        public void StartJob(int jobId)
        {
            lock (_io)
            {
                // ★모션보다 먼저다. 캐리지가 움직이기 시작한 뒤에 전원을 올리면 앞 스와스를
                //   놓친다(램프업이 몇 초 걸린다).
                EnsureHeadPower();

                // 캐리지가 인쇄 원점에 있는 상태에서 부른다 — 여기가 X 좌표 0 이 된다.
                Check(PrinterInterfaceCLS.PiSetHome(), "PiSetHome");

                // Cmd[1]=4 는 뒤따르는 DWORD 수(Job ID·Type·Res·문서폭).
                // 문서폭은 스캔 인쇄에서 무시되므로 0.
                Send("PCMD_STARTJOB", new[]
                {
                    (int)CtrlCmdIds.PCMD_STARTJOB, 4,
                    jobId, (int)eJOBTYPE.JT_SCAN, (int)_resolution, 0,
                });
                _log?.Invoke($"인쇄 작업 시작 — Job {jobId}, JT_SCAN, {_resolution}");
            }
        }

        public void StartSwath(bool forward)
        {
            lock (_io)
            {
                // Cmd[2] Bit0 = 방향. Bits31:16 은 스캔 오프셋(1/100 print clock)이라 0.
                var dir = forward ? eSCANDIR.SD_FWD : eSCANDIR.SD_REV;
                Send("PCMD_STARTSCAN", new[] { (int)CtrlCmdIds.PCMD_STARTSCAN, 1, (int)dir });
                _log?.Invoke($"스와스 시작 — {(forward ? "정방향" : "역방향")}");
            }
        }

        public void SendImage(uint bufferId, int plane, int xLeftPx, int yTopPx, int widthPx)
        {
            lock (_io)
            {
                // Cmd[1]=5 는 뒤따르는 DWORD 수(Plane·XLeft·YTop·Width·버퍼ID).
                // ※ Plane 최상위 비트를 세우면 인쇄 후 버퍼가 해제된다. 여기서는 세우지 않는다 —
                //   같은 데이터로 여러 스와스를 찍고, 반납은 화면이 [언로드] 할 때 한다.
                Send("PCMD_IMAGE_BUFFER", new[]
                {
                    (int)CtrlCmdIds.PCMD_IMAGE_BUFFER, 5,
                    plane, xLeftPx, yTopPx, widthPx, unchecked((int)bufferId),
                });
                _log?.Invoke($"이미지 지정 — 버퍼 #{bufferId}, plane {plane}, ({xLeftPx},{yTopPx}) 폭 {widthPx}");
            }
        }

        public void EndSwath()
        {
            lock (_io) Send("PCMD_ENDDOC", new[] { (int)CtrlCmdIds.PCMD_ENDDOC, 0 });
        }

        public void EndJob()
        {
            lock (_io)
            {
                Send("PCMD_ENDJOB", new[] { (int)CtrlCmdIds.PCMD_ENDJOB, 0 });
                _log?.Invoke("인쇄 작업 끝");
            }
        }

        private static void Send(string name, int[] cmd)
        {
            var r = PrinterInterfaceCLS.PiSendCommand(cmd);
            if (r != eRET.RVAL_OK)
                throw new InvalidOperationException(
                    $"Meteor {name} 실패: {r}" +
                    (r == eRET.RVAL_FULL ? " — 명령 큐가 찼습니다. 앞 작업이 끝나기를 기다려야 합니다." : ""));
        }

        private static void Check(eRET r, string call)
        {
            if (r != eRET.RVAL_OK) throw new InvalidOperationException($"Meteor {call} 실패: {r}");
        }
    }
}
