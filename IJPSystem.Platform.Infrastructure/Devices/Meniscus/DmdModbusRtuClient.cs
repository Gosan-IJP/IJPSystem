using System;
using System.Collections.Generic;
using System.IO.Ports;
using IJPSystem.Platform.Common.Utilities;
using NModbus;
using NModbus.Serial;

namespace IJPSystem.Platform.Infrastructure.Devices.Meniscus
{
    /// <summary>
    /// LabVIEW "DMD_Read Pressure.vi" 의 시리얼 Modbus RTU 통신 변환.
    /// 사용 함수 매핑(NI Modbus Library → NModbus):
    ///   Create Serial Master   → CreateRtuMaster(SerialPort)
    ///   Write Unit ID          → UnitId
    ///   Read Holding Registers → ReadHoldingRegisters (FC03)
    ///   Shutdown               → Close/Dispose
    /// ※ 백그라운드 read 루프와 write 가 같은 포트를 쓰므로 모든 트랜잭션을 _io 락으로 직렬화한다.
    /// </summary>
    public sealed class DmdModbusRtuClient : IDisposable
    {
        private readonly DmdConfig _cfg;
        private readonly object _io = new object();
        private SerialPort? _port;
        private IModbusSerialMaster? _master;

        public DmdModbusRtuClient(DmdConfig cfg) => _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));

        public bool IsConnected => _master != null;

        /// <summary>시리얼 포트 열고 RTU 마스터 생성. (Create Serial Master)</summary>
        public void Connect()
        {
            Close();
            _port = new SerialPort(_cfg.ComPort, _cfg.BaudRate, _cfg.Parity, _cfg.DataBits, _cfg.StopBits)
            {
                ReadTimeout = _cfg.TimeoutMs,
                WriteTimeout = _cfg.TimeoutMs
            };
            _port.Open();

            var factory = new ModbusFactory();
            _master = factory.CreateRtuMaster(_port);

            // ★재시도 횟수를 설정으로 끌어낸다. NModbus 기본값은 3회 재시도 + 250ms 대기라,
            //   장비가 대답하지 않으면 한 번의 읽기가 (1000+250)×4 ≈ 5초를 잡아먹는다. 폴링은 200ms
            //   주기인데 한 바퀴가 5초씩 걸리고, 종료할 때도 그 대기를 고스란히 기다리게 된다
            //   (2026-09-16 10호기: DMD 무응답 상태에서 "종료 누르면 10초").
            //   장비가 정상일 때는 재시도가 필요 없다 — 한 번에 대답한다.
            _master.Transport.Retries = Math.Max(0, _cfg.Retries);
            _master.Transport.WaitToRetryMilliseconds = Math.Max(0, _cfg.RetryWaitMs);
            _master.Transport.ReadTimeout  = _cfg.TimeoutMs;
            _master.Transport.WriteTimeout = _cfg.TimeoutMs;
        }

        /// <summary>
        /// 레지스터 읽기. 기본은 홀딩(FC03)이고, 장비가 "그 주소 없음"(Illegal Data Address)으로
        /// 거절하면 입력 레지스터(FC04)로 한 번 더 두드려 본다.
        ///
        /// <para>전용 툴로는 읽히는데 우리만 못 읽는 흔한 이유가 <b>함수코드</b>다 — 같은 51번이라도
        /// 기종에 따라 FC03 이 아니라 FC04 에만 있다. 두 번째 시도가 성공하면 그 뒤로는 FC04 를
        /// 계속 쓰고, 설정에 적어 두라고 로그로 알린다(<see cref="DmdConfig.ReadInputRegisters"/>).</para>
        /// </summary>
        public ushort[] ReadHolding(ushort address, ushort count)
        {
            lock (_io)
            {
                EnsureConnected();
                if (_cfg.ReadInputRegisters)
                    return _master!.ReadInputRegisters(_cfg.UnitId, address, count);

                try
                {
                    return _master!.ReadHoldingRegisters(_cfg.UnitId, address, count);
                }
                catch (Exception ex) when (_fc04Untried && IsFunctionCodeSuspect(ex))
                {
                    // FC03 이 거절당했거나(주소/기능 없음) 아예 대답이 없다. 기종에 따라 읽기가
                    // 입력 레지스터(FC04)에만 있고, 모르는 함수코드에 예외 대신 <b>침묵</b>하는 장비도 있다
                    // — 그래서 타임아웃도 여기로 받는다. 연결당 한 번만 시도한다(매 폴링마다 두 배로
                    // 기다리면 화면이 멎는다).
                    _fc04Untried = false;
                    ushort[] r = _master!.ReadInputRegisters(_cfg.UnitId, address, count);
                    _cfg.ReadInputRegisters = true;
                    FunctionCodeSwitched?.Invoke(
                        $"홀딩 레지스터(FC03) 읽기가 실패해({ex.GetType().Name}) 입력 레지스터(FC04) 주소 {address} 로 읽었습니다 — 성공. " +
                        "MeniscusConfig.json 에 \"ReadInputRegisters\": true 를 넣어 두세요.");
                    return r;
                }
            }
        }

        /// <summary>FC03 → FC04 로 갈아탔을 때 한 번 알린다(로그용).</summary>
        public event Action<string>? FunctionCodeSwitched;

        // FC04 재시도는 연결당 한 번. 없는 장치라면 두 번째 시도도 타임아웃이라 폴링이 두 배로 느려진다.
        private bool _fc04Untried = true;

        private static bool IsFunctionCodeSuspect(Exception ex) =>
            ex is TimeoutException                                        // 모르는 함수코드에 침묵하는 장비
            || (ex is SlaveException se && se.SlaveExceptionCode is 1 or 2);   // 1=기능 없음, 2=주소 없음

        /// <summary>
        /// 읽기가 안 될 때 "무엇이 살아 있는지" 를 한 줄로 만든다. 읽기 전용이고 짧은 타임아웃을 쓴다.
        ///
        /// <para>현장에서 되돌아오는 말은 늘 "안 읽힌다" 한 줄이라, 포트가 문제인지 주소·함수코드가
        /// 문제인지 가릴 수가 없다. 세 주소(RUN·PV·SV)를 FC03/FC04 로 한 번씩 두드린 결과를 로그에
        /// 남기면, 사람이 현장에 가지 않고도 다음 한 수를 정할 수 있다.</para>
        /// </summary>
        public string Probe(ushort[]? addresses = null, int timeoutMs = 300)
        {
            addresses ??= new[] { _cfg.RunStateAddress, _cfg.PressureReadAddress, _cfg.ErrorStateAddress };

            lock (_io)
            {
                if (_master == null || _port == null) return "진단 불가 — 연결 안 됨";

                int keep = _port.ReadTimeout;
                _port.ReadTimeout = timeoutMs;
                try
                {
                    var parts = new List<string>();
                    foreach (ushort a in addresses)
                        parts.Add($"{a}: FC03 {One(() => _master!.ReadHoldingRegisters(_cfg.UnitId, a, 1))} · " +
                                  $"FC04 {One(() => _master!.ReadInputRegisters(_cfg.UnitId, a, 1))}");
                    return string.Join(" / ", parts);
                }
                finally { _port.ReadTimeout = keep; }
            }

            static string One(Func<ushort[]> read)
            {
                try { return read()[0].ToString(); }
                catch (SlaveException ex) { return $"예외{ex.SlaveExceptionCode}"; }
                catch (TimeoutException)  { return "무응답"; }
                catch (Exception ex)      { return ex.GetType().Name; }
            }
        }

        /// <summary>
        /// <b>쓰기 응답을 믿어도 되는 장비인지</b>를 가린다. 없는 주소에 0 을 한 번 써 보고
        /// 장비가 거절하는지 본다.
        ///
        /// <para>왜 필요한가: 우리는 RUN(0번)·SV(1번)이 write-only 라 되읽을 수 없어,
        /// "FC06 이 정상 응답했다" 만으로 "명령이 들어갔다" 고 믿어 왔다. 그런데 <b>없는 주소에
        /// 써도 정상 응답하는 장비가 있다</b>. 그러면 그 믿음은 근거가 없다.
        /// 10호기가 정확히 그 상태였다 — 읽기는 전부 검증됐는데(PV 가 움직인다) RUN 만 안 걸리고,
        /// 쓰기가 실제로 닿았는지 확인할 길이 없었다(2026-09-22).</para>
        ///
        /// <para>거절하면(Illegal Data Address) 이 장비는 주소를 검사하는 장비이므로,
        /// 0번이 받아들여졌다는 사실이 <b>0번이 실재하는 쓰기 레지스터</b>라는 증거가 된다
        /// → 원인은 장비 조건 쪽. 받아들이면 0번이 RUN 이라는 증거가 없는 것이다.</para>
        ///
        /// <para>★쓰는 값은 0 이고, 대상은 <b>읽기 스캔에서 없는 것으로 확인된 주소</b>여야 한다.
        /// 설정(<c>WriteProbeAddress</c>)이 0 이면 하지 않는다 — 기본값은 하지 않는 것이다.</para>
        /// </summary>
        public string ProbeWriteValidation(ushort probeAddress)
        {
            try { WriteSingle(probeAddress, 0); return "받아들임"; }
            catch (SlaveException se)  { return $"거절(예외{se.SlaveExceptionCode})"; }
            catch (Exception ex)       { return ex.GetType().Name; }
        }

        /// <summary>
        /// 단일 레지스터 쓰기 (FC06).
        ///
        /// <para>상세 로그가 켜져 있으면 <b>주소·값·결과</b>를 한 줄씩 남긴다. 쓰기 주소는 write-only 라
        /// 되읽을 수 없어서, 명령이 어떻게 오갔는지는 이 줄 말고는 확인할 길이 없다 — 9/22 에
        /// "RUN 이 안 걸린다" 를 가리느라 이 정보를 손으로 만들어 냈다.</para>
        /// </summary>
        public void WriteSingle(ushort address, ushort value)
        {
            lock (_io)
            {
                EnsureConnected();
                try
                {
                    _master!.WriteSingleRegister(_cfg.UnitId, address, value);
                    LoggerService.WriteVerbose(() => $"[MENISCUS] FC06 주소 {address} = {value} → 정상응답");
                }
                catch (Exception ex)
                {
                    LoggerService.WriteVerbose(() => $"[MENISCUS] FC06 주소 {address} = {value} → {Describe(ex)}");
                    throw;
                }
            }
        }

        private static string Describe(Exception ex) => ex switch
        {
            SlaveException se    => $"거절(Modbus 예외 {se.SlaveExceptionCode})",
            TimeoutException     => "무응답(timeout)",
            _                    => ex.GetType().Name
        };

        /// <summary>
        /// 마지막으로 읽은 PV 의 <b>원시 레지스터 값</b>.
        ///
        /// <para>스케일을 거친 표시값만으로는 "장비가 0 을 주는 것"과 "스케일이 작아 0 으로 보이는 것"을
        /// 가를 수 없다. 10호기에서 PV 가 계속 0.0Pa 이었는데 그게 어느 쪽인지 알 길이 없었다
        /// (2026-09-22). 스케일이 미확정인 동안에는 원시값이 유일하게 믿을 수 있는 숫자다.</para>
        /// </summary>
        public ushort LastRawPressure { get; private set; }

        /// <summary>메니스커스 압력 읽기 → 스케일 적용(kPa 등).</summary>
        public double ReadPressure()
        {
            ushort[] regs = ReadHolding(_cfg.PressureReadAddress, 1);
            LastRawPressure = regs[0];
            return _cfg.ToPressure(regs[0]);
        }

        /// <summary>
        /// 마지막으로 <b>내보낸</b> SV 의 원시 레지스터 값. 막혀서 못 내보냈으면 갱신하지 않는다.
        /// </summary>
        public ushort LastRawSetpoint { get; private set; }

        /// <summary>
        /// 메니스커스 목표 압력 설정. <b>상한을 넘거나 음수면 쓰지 않고</b> 사유와 함께 던진다.
        ///
        /// <para>스케일이 미확정인 동안 큰 raw 가 나가면 과도한 음압이 걸리고, 그러면 잉크 충전부터
        /// 다시 해야 한다. 판정은 <see cref="DmdConfig.TryMakeSetpointRaw"/> 가 한다 — 통신에서
        /// 떼어 두어야 장비 없이 시험할 수 있다.</para>
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">상한·범위에 걸려 보내지 않았을 때.</exception>
        public void WritePressureSetpoint(double pressure)
        {
            if (!_cfg.TryMakeSetpointRaw(pressure, out ushort raw, out string? reject))
                throw new ArgumentOutOfRangeException(nameof(pressure), reject);

            WriteSetpointRaw(raw);
        }

        /// <summary>
        /// SV 를 <b>raw 로 바로</b> 쓴다. 상한은 그대로 지킨다.
        ///
        /// <para>자가진단이 쓴다 — 스케일이 미확정이라 "몇 Pa" 로는 시험값을 정할 수 없고,
        /// 확실한 것은 raw 뿐이기 때문이다.</para>
        /// </summary>
        public void WriteSetpointRaw(ushort raw)
        {
            if (_cfg.MaxSetpointRaw > 0 && raw > _cfg.MaxSetpointRaw)
                throw new ArgumentOutOfRangeException(nameof(raw),
                    $"raw {raw} 는 상한 {_cfg.MaxSetpointRaw} 를 넘습니다.");

            WriteSingle(_cfg.PressureSetAddress, raw);
            LastRawSetpoint = raw;
        }

        /// <summary>압력 제어 on/off (제어 레지스터 쓰기).</summary>
        public void WriteControl(bool enabled)
            => WriteSingle(_cfg.ControlAddress, (ushort)(enabled ? 1 : 0));

        /// <summary>
        /// 지금 <b>실제로</b> RUN 인가(50번). 명령을 넣었다는 사실과 장비가 도는 것은 다르다 —
        /// 쓰기 주소 0 은 write-only 라 되읽을 수 없으므로, 확인할 길은 이 상태 레지스터뿐이다.
        /// </summary>
        public bool ReadRunning() => ReadHolding(_cfg.RunStateAddress, 1)[0] != 0;

        /// <summary>
        /// 장비 에러 상태(52번) — 에러=1, 정상=0.
        ///
        /// <para>RUN 중 15초 안에 SV 에 도달하지 못하면 장비가 세운다. 해제는 RUN 재전송.
        /// 예전에는 이 주소를 "SV 되읽기" 로 알고 확인에 썼다 — SV 는 write-only 라
        /// 되읽을 수 없다(0호기 랩뷰 분석, 2026-09-21).</para>
        /// </summary>
        public bool ReadDeviceAlarm() => ReadHolding(_cfg.ErrorStateAddress, 1)[0] != 0;

        private void EnsureConnected()
        {
            if (_master == null) throw new InvalidOperationException("연결 안 됨. Connect() 먼저 호출.");
        }

        public void Close()
        {
            lock (_io)
            {
                _master?.Dispose();
                _master = null;
                if (_port != null && _port.IsOpen) _port.Close();
                _port?.Dispose();
                _port = null;
            }
        }

        public void Dispose() => Close();
    }
}
