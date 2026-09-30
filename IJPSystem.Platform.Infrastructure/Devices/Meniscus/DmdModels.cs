using System;
using System.IO.Ports;

namespace IJPSystem.Platform.Infrastructure.Devices.Meniscus
{
    /// <summary>
    /// LabVIEW "DMD Work State.ctl" enum 대응. 메니스커스(DMD) 동작 상태.
    /// </summary>
    public enum DmdWorkState
    {
        Init,   // DMD Init  : Modbus 시리얼 마스터 생성·연결
        Read,   // DMD Read  : 압력 주기 읽기
        Set,    // DMD Set   : 목표 압력 설정
        Stop    // DMD Stop  : 정지/해제
    }

    /// <summary>
    /// LabVIEW "DMD State.ctl" 클러스터 대응. (Pressure / DMD Value / Con / Err)
    /// </summary>
    public sealed class DmdState
    {
        /// <summary>현재 메니스커스 압력값. (Pressure)</summary>
        public double Pressure { get; set; }
        /// <summary>설정/제어 값. (DMD Value)</summary>
        public double Value { get; set; }
        /// <summary>연결 상태. (Con)</summary>
        public bool Connected { get; set; }
        /// <summary>에러 상태. (Err)</summary>
        public bool HasError { get; set; }
        /// <summary>마지막 에러 메시지.</summary>
        public string ErrorMessage { get; set; } = "";
        /// <summary>현재 상태머신 상태.</summary>
        public DmdWorkState WorkState { get; set; } = DmdWorkState.Stop;

        /// <summary>
        /// 장비가 <b>실제로</b> RUN 인가(주소 50 리드백). 명령을 넣었는지가 아니다.
        ///
        /// <para>화면 램프가 명령값을 그대로 비추면, RUN 을 눌렀는데 장비는 STOP 인 상태가
        /// 초록불로 보인다. 압력이 걸린 줄 알고 다음 단계로 넘어가게 되므로 위험하다
        /// (2026-09-08 11호기에서 실제로 RUN 명령이 먹지 않았다).</para>
        /// </summary>
        public bool Running { get; set; }

        /// <summary>
        /// 장비가 세운 에러(주소 52). 통신 실패(<see cref="HasError"/>)와 <b>다른 것</b>이다 —
        /// 통신은 멀쩡한데 장비가 압력을 못 만든 상태다. 해제는 RUN 재전송([Set Value]).
        /// </summary>
        public bool DeviceAlarm { get; set; }

        /// <summary>
        /// 마지막으로 쓴 목표압력[kPa]. SV 는 write-only 라 장비에서 되읽을 수 없어
        /// <b>여기서 기억한다</b>. 재연결·장비 전원 재투입 뒤에는 이 값을 다시 써야 한다.
        /// </summary>
        public double? LastSetpoint { get; set; }

        /// <summary>
        /// PV 의 원시 레지스터 값. 스케일이 확정될 때까지는 이것이 유일하게 믿을 수 있는 숫자다 —
        /// 표시가 0.0Pa 여도 원시값이 0 인지, 스케일이 작아 0 으로 보이는지는 여기서만 갈린다.
        /// </summary>
        public ushort RawPressure { get; set; }

        /// <summary>
        /// 마지막으로 <b>내보낸</b> SV 의 원시 레지스터 값. PV 와 같은 이유로 남긴다 —
        /// 스케일이 미확정인 동안에는 "몇 Pa 를 넣었나" 보다 "raw 몇을 보냈나" 가 사실이다.
        /// </summary>
        public ushort RawSetpoint { get; set; }
    }

    /// <summary>
    /// DMD 모듈 Modbus 레지스터 맵 + 시리얼 설정.
    /// ※ 주소/스케일/COM 설정은 placeholder. DMD_Read Pressure.vi 및 모듈 매뉴얼로 교체.
    /// </summary>
    public sealed class DmdConfig
    {
        // --- 시리얼(VISA INSTR / COM) 설정 : Create Serial Master.vi 입력 대응 ---
        public string ComPort { get; set; } = "COM3";
        public int BaudRate { get; set; } = 9600;
        public Parity Parity { get; set; } = Parity.None;
        public int DataBits { get; set; } = 8;
        public StopBits StopBits { get; set; } = StopBits.One;
        public int TimeoutMs { get; set; } = 1000;

        /// <summary>
        /// 한 트랜잭션의 재시도 횟수(0 = 재시도 없음). NModbus 기본값 3 을 그대로 쓰면 무응답일 때
        /// 읽기 하나가 (TimeoutMs + RetryWaitMs) × 4 만큼 걸려 화면도 종료도 그만큼 늦어진다.
        /// </summary>
        public int Retries { get; set; } = 0;

        /// <summary>재시도 사이 대기[ms].</summary>
        public int RetryWaitMs { get; set; } = 50;

        /// <summary>
        /// SV 를 쓰고 RUN 을 보내기까지의 간격[ms].
        ///
        /// <para>랩뷰(Data Acquisition Server.vi)는 이 둘을 <b>서로 다른 루프 반복</b>에서 내보내
        /// 자연히 수십~수백 ms 가 벌어진다. 우리는 연달아 쏘느라 간격이 사실상 0 이었다.
        /// SV 를 래치하기 전에 RUN 이 들어오면 무시하는 장비가 있어 간격을 둔다
        /// (10호기가 RUN·에러 어느 쪽도 세우지 않는 상태였다, 2026-09-22).</para>
        /// </summary>
        public int WriteGapMs { get; set; } = 100;

        /// <summary>
        /// 쓰기 검증 probe 주소. <b>0 이면 하지 않는다(기본).</b>
        ///
        /// <para>RUN 이 안 걸릴 때 딱 한 번, 이 주소에 <b>0 을 써 본다</b>. 장비가 거절하면
        /// 주소를 검사하는 장비라는 뜻이고, 그러면 0번(RUN)이 받아들여졌다는 사실이 비로소
        /// 증거가 된다. 받아들이면 FC06 응답은 아무 증거도 아니다.</para>
        ///
        /// <para>★반드시 <b>읽기 스캔에서 없는 것으로 확인된 주소</b>를 적을 것. 10호기는
        /// SerialScan 에서 0x200(512)이 Illegal Data Address 였다(2026-09-21). 모르는 주소를
        /// 적으면 엉뚱한 레지스터에 0 을 쓰게 된다.</para>
        /// </summary>
        public ushort WriteProbeAddress { get; set; }

        /// <summary>Modbus 슬레이브(Unit) ID. (Write Unit ID.vi 대응)</summary>
        public byte UnitId { get; set; } = 1;

        // --- 레지스터 맵 ---
        //
        // ★읽기와 쓰기가 <b>다른 주소</b>다. 그리고 쓰기 주소 0·1 은 <b>write-only</b> 라
        //   읽으면 Illegal Data Address 가 난다 — 읽기로 훑는 스캐너에는 아예 안 보인다.
        //   0~1000 을 다 훑고도 50·51·52 만 나왔던 이유가 이것이다(2026-09-07).
        //
        //   읽기(FC03/04)  50 = RUN/STOP 상태, 51 = PV 현재압력, 52 = <b>에러 상태</b>
        //   쓰기(FC06)      0 = RUN/STOP 명령,  1 = SV 목표압력
        //
        // ★★52 는 <b>SV 되읽기가 아니다</b>. 2026-09-08 에 그렇게 적어 두고 [Set Value] 의
        //   확인 근거로 삼았는데, 0호기 랩뷰(Mizar Operation SW) 분석에서 <b>에러 상태</b>
        //   (에러=1/정상=0)로 확인됐다(2026-09-21). 그 문서는 "SV 영역은 Write-Only —
        //   장비에서 현재 SV 를 읽어올 수 없다" 고 못을 박는다.
        //   그동안 10호기에서 52=0 을 "SV 가 안 들어갔다" 로 읽어 LOCAL/REMOTE 를 뒤졌지만,
        //   52=0 은 <b>에러 없음</b>이라는 뜻이었다. 되읽기는 원리적으로 불가능하므로
        //   마지막으로 쓴 SV 는 <b>SW 가 기억해야 한다</b>(장비 전원 재투입 뒤에도 다시 써야 한다).

        /// <summary>
        /// true 면 읽기를 입력 레지스터(FC04)로 한다. false(기본)면 홀딩(FC03)으로 읽고,
        /// 장비가 "주소 없음"으로 거절하면 FC04 로 한 번 더 시도한 뒤 성공하면 여기가 켜진다.
        /// </summary>
        public bool ReadInputRegisters { get; set; }

        /// <summary>현재 압력(PV) 읽기 주소. 읽기 전용.</summary>
        public ushort PressureReadAddress { get; set; } = 51;
        /// <summary>목표 압력(SV) 쓰기 주소. <b>쓰기 전용 — 되읽을 수 없다.</b></summary>
        public ushort PressureSetAddress { get; set; } = 1;
        /// <summary>RUN/STOP 명령 주소(1=RUN, 0=STOP). <b>쓰기 전용</b>.</summary>
        public ushort ControlAddress { get; set; } = 0;

        /// <summary>RUN/STOP <b>상태</b> 읽기 주소(1=RUN, 0=STOP). 명령을 넣었다고 도는 것은 아니다.</summary>
        public ushort RunStateAddress { get; set; } = 50;

        /// <summary>
        /// 에러 상태 읽기 주소(에러=1, 정상=0).
        ///
        /// <para>장비는 RUN 중 <b>15초 안에 SV 에 도달하지 못하면</b> 에러를 세우고 운전을 멈춘다.
        /// 해제는 <b>RUN 을 다시 보내는 것</b>이다(0호기 랩뷰 분석, 2026-09-21).</para>
        /// </summary>
        public ushort ErrorStateAddress { get; set; } = 52;

        /// <summary>
        /// 옛 이름. 현장 <c>MeniscusConfig.json</c> 에 <c>SetpointReadAddress</c> 로 적혀 있어
        /// 그대로 읽히게 둔다 — 주소값(52)은 같고 <b>의미만</b> 바뀌었다.
        /// 새 파일에는 <see cref="ErrorStateAddress"/> 로 적을 것.
        /// </summary>
        [Obsolete("52 는 SV 되읽기가 아니라 에러 상태다. ErrorStateAddress 를 쓸 것.")]
        public ushort SetpointReadAddress
        {
            get => ErrorStateAddress;
            set => ErrorStateAddress = value;
        }

        /// <summary>
        /// 레지스터 정수 → 압력[kPa]. 클라이언트 바깥 규약이 kPa 이므로 여기서 kPa 로 맞춘다.
        ///
        /// <para>장비 레지스터는 0.1Pa 단위다(PV 는 실제값의 10배, SV 도 10배로 써 넣는다).
        /// 0.1Pa = 0.0001kPa 이라 스케일은 <b>0.0001</b>. 예전 값 0.1 은 결과를 1000배로 부풀려
        /// 13.8Pa 를 13,800Pa 로 보이게 했다(2026-09-08 11호기).</para>
        /// </summary>
        public double PressureScale { get; set; } = 0.0001;
        /// <summary>압력 오프셋(부호 표현용).</summary>
        public double PressureOffset { get; set; } = 0.0;

        // ── 단위 변환 ────────────────────────────────────────────────────
        // 통신에서 떼어 둔다. 스케일 하나 틀리면 13.8Pa 가 13,800Pa 로 보이는데,
        // 그것을 확인하자고 장비를 붙일 수는 없다(2026-09-08 실제로 그랬다).

        /// <summary>레지스터 값 → 압력[kPa]. 음압이 있으므로 부호 있는 정수로 읽는다.</summary>
        public double ToPressure(ushort raw) => (short)raw * PressureScale + PressureOffset;

        /// <summary>압력[kPa] → 레지스터 값. <b>범위 검사를 하지 않는다</b> — 내보내기 전에는
        /// <see cref="TryMakeSetpointRaw"/> 를 쓸 것.</summary>
        public ushort ToRaw(double pressureKpa)
            => (ushort)Math.Round((pressureKpa - PressureOffset) / PressureScale);

        // ── SV 상한 ──────────────────────────────────────────────────────
        //
        // ★스케일이 확정되지 않은 동안에는 <b>얼마를 보냈는지</b>를 우리도 모른다.
        //   제조사 매뉴얼("음압 1pa 단위")과 제조사 시험 프로그램은 raw 를 그대로 Pa 로 쓰고,
        //   우리 PressureScale(0.0001 = 0.1Pa/LSB)은 그 10분의 1로 본다. 둘 중 어느 쪽이 맞든
        //   <b>장비가 받는 값은 raw 뿐</b>이고, 최악의 해석에서 raw 는 곧 Pa 다.
        //
        //   그래서 상한을 raw 에 건다 — "어떤 해석이 맞든 이 Pa 를 넘기지 않는다" 는 뜻이 된다.
        //   화면에 1,600Pa 를 넣으면 지금 스케일로는 raw 16000 이 나가고, 매뉴얼이 맞다면 그것은
        //   16,000Pa(16kPa) 음압이다 — 과도한 음압은 잉크 충전부터 다시 해야 한다.

        /// <summary>
        /// SV 로 내보낼 수 있는 raw 상한. <b>0 이면 제한하지 않는다.</b>
        ///
        /// <para>최악의 해석(1Pa/LSB)에서 raw 가 곧 Pa 이므로, 이 값이 사실상 "장비에 걸릴 수 있는
        /// 최대 음압[Pa]" 이다. 기본 3000 은 통상 메니스커스(1,600Pa)의 약 두 배로, 정상 운전은
        /// 막지 않으면서 자릿수 사고만 잡는다.</para>
        ///
        /// <para>★스케일이 실측으로 확정되면 <see cref="PressureScale"/> 과 함께 다시 볼 것.</para>
        /// </summary>
        public ushort MaxSetpointRaw { get; set; } = 3000;

        /// <summary>
        /// 목표압력[kPa] → 내보낼 raw. 막아야 할 값이면 <c>false</c> 와 <b>사람이 읽을 사유</b>를 준다.
        ///
        /// <para>막는 것은 셋이다 — ① 음수(현재 UI 는 음압을 양수 크기로 넣는다. 음수를 그대로
        /// <c>ushort</c> 로 캐스팅하면 -1,600Pa 가 raw 49936 이 되어 <b>최대 음압</b>이 나간다),
        /// ② 레지스터 범위(0~65535) 밖, ③ <see cref="MaxSetpointRaw"/> 초과.</para>
        /// </summary>
        public bool TryMakeSetpointRaw(double pressureKpa, out ushort raw, out string? reject)
        {
            raw = 0;
            reject = null;

            if (double.IsNaN(pressureKpa) || double.IsInfinity(pressureKpa))
            {
                reject = "목표압력이 숫자가 아닙니다.";
                return false;
            }

            double r = Math.Round((pressureKpa - PressureOffset) / PressureScale);

            if (r < 0)
            {
                reject = $"목표압력 {pressureKpa * 1000:F0}Pa 는 음수입니다 — 음압은 양수 크기로 넣습니다. " +
                         "음수를 그대로 보내면 장비에는 최대 음압에 가까운 값이 들어갑니다.";
                return false;
            }

            if (r > ushort.MaxValue)
            {
                reject = $"목표압력 {pressureKpa * 1000:F0}Pa 는 레지스터 범위(0~65535)를 벗어납니다(raw {r:F0}).";
                return false;
            }

            var candidate = (ushort)r;

            if (MaxSetpointRaw > 0 && candidate > MaxSetpointRaw)
            {
                reject = $"목표압력 {pressureKpa * 1000:F0}Pa → raw {candidate} 는 상한 {MaxSetpointRaw} 를 넘습니다. " +
                         $"스케일이 아직 확정되지 않아, 이 raw 는 장비에서 최대 {candidate}Pa 까지 될 수 있습니다" +
                         $"(매뉴얼 '음압 1pa 단위' 기준). 더 작은 값으로 시험하거나, 실제 압력계로 스케일을 " +
                         $"확정한 뒤 MeniscusConfig.json 의 MaxSetpointRaw 를 올리세요.";
                return false;
            }

            raw = candidate;
            return true;
        }

        /// <summary>
        /// raw 한 값을 <b>두 해석으로 함께</b> 적는다. 스케일이 확정되면 두 값이 같아지고 한 번만 적힌다.
        ///
        /// <para>로그에 이렇게 남겨 두면, 나중에 압력계로 스케일을 가린 뒤 <b>지난 로그까지 소급해서</b>
        /// 읽을 수 있다. 확정 전의 기록을 버리지 않기 위한 것이다.</para>
        /// </summary>
        public string DescribeRaw(ushort raw)
        {
            double byScale = raw * PressureScale * 1000.0;   // 현재 스케일 해석 [Pa]
            double byManual = raw;                            // 매뉴얼 음압 1Pa/LSB [Pa]
            return Math.Abs(byScale - byManual) < 0.5
                ? $"raw {raw} = {byManual:F0}Pa"
                : $"raw {raw} → {byScale:F0}Pa(현재 스케일 {PressureScale:G}) 또는 {byManual:F0}Pa(매뉴얼 1Pa/LSB)";
        }
    }
}
