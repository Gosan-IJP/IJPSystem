using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Timers;
using IJPSystem.Platform.Domain.Interfaces;
using IJPSystem.Platform.Domain.Models.Motion;

namespace IJPSystem.Drivers.Motion
{
    public class VirtualMotionDriver : IMotionDriver
    {
        private readonly Dictionary<string, AxisStatus> _axisStates = new();
        private System.Timers.Timer? _statusTimer;

        public bool IsConnected { get; private set; } = false;

        public bool Connect()
        {
            IsConnected = true;
            return true;
        }

        public void Disconnect()
        {
            IsConnected = false;
            _statusTimer?.Stop();
            _statusTimer?.Dispose();
            _statusTimer = null;
        }

        public void Initialize(List<AxisDeviceInfo> axisConfigs)
        {
            if (axisConfigs == null) return;

            _axisStates.Clear();

            foreach (var config in axisConfigs)
            {
                if (string.IsNullOrEmpty(config.AxisNo)) continue;

                _axisStates[config.AxisNo] = new AxisStatus
                {
                    AxisNo = config.AxisNo,
                    Name = config.Name ?? "Unknown Axis",
                    Unit = config.Unit ?? "mm",
                    CurrentPos = 0.0,
                    IsServoOn = false,
                    IsAlarm = false,
                    IsMoving = false,
                    IsHomeDone = false
                };
            }

            //Connect();

            // 가상 좌표 업데이트 타이머 (50ms 마다 실행하여 더 부드럽게 시뮬레이션)
            _statusTimer = new System.Timers.Timer(50);
            _statusTimer.Elapsed += (s, e) => UpdateSimulation();
            _statusTimer.AutoReset = true;
            _statusTimer.Start();

        }

        // 마지막 시뮬레이션 갱신 시각. 걸음 크기를 <b>실제 흐른 시간</b>으로 잡고, 읽는 쪽이
        // 걸음 사이를 메울 수 있게 한다.
        private long _simStamp;

        private static double SecondsSince(long stamp) =>
            stamp == 0 ? 0 : (System.Diagnostics.Stopwatch.GetTimestamp() - stamp)
                             / (double)System.Diagnostics.Stopwatch.Frequency;

        private void UpdateSimulation()
        {
            // 타이머가 정확히 50ms 마다 오지 않는다(윈도우 타이머 분해능은 ~15.6ms). 50ms 를
            // 가정하고 더하면 걸음이 들쭉날쭉해져, 화면에서 이송이 끊겨 보인다.
            double dt = _simStamp == 0 ? 0.05 : SecondsSince(_simStamp);
            _simStamp = System.Diagnostics.Stopwatch.GetTimestamp();
            dt = Math.Clamp(dt, 0.0, 0.25);      // 앱이 멈췄다 깨어난 경우 한 번에 날아가지 않게

            foreach (var state in _axisStates.Values.ToList())
            {
                if (state.IsMoving && state.IsServoOn)
                {
                    double step = state.CurrentVel * dt;
                    double distance = state.TargetPos - state.CurrentPos;

                    if (Math.Abs(distance) <= step || step <= 0)
                    {
                        state.CurrentPos  = state.TargetPos;
                        state.IsMoving    = false;
                        state.CurrentVel  = 0;
                        state.IsInPosition = true;  // WaitHelper.ForMotionDone / MotionService 폴링용
                    }
                    else
                    {
                        state.CurrentPos += (distance > 0) ? step : -step;
                    }
                }
            }
        }

        public AxisStatus GetStatus(string axisNo)
        {
            return _axisStates.TryGetValue(axisNo, out var status) ? status : new AxisStatus { AxisNo = axisNo };
        }

        public List<AxisStatus> GetAllStatus()
        {
            return _axisStates.Values.OrderBy(x => x.AxisNo).ToList();
        }

        /// <summary>
        /// 축 위치[mm 또는 deg]. <b>이동 중에는 걸음 사이를 시간으로 메워</b> 돌려준다.
        ///
        /// <para>시뮬레이션은 50ms 마다 한 걸음씩 위치를 옮긴다. 60fps 화면이 이 값을 그대로 그리면
        /// 같은 자리에 3프레임 머물다 한 번에 튀어 이송이 계단처럼 끊겨 보인다(2026-09-20).
        /// 실장비의 위치는 연속이므로, 가상에서만 나는 이 계단은 시뮬레이션의 한계이지
        /// 화면의 문제가 아니다 — 여기서 메워 실장비와 같은 모양으로 보이게 한다.</para>
        ///
        /// <para>메우는 양은 목표를 넘지 않고, 한 걸음(0.1초)까지만이다. 멈춘 축과 완료 위치는
        /// 손대지 않으므로 <c>IsInPosition</c> 판정·시퀀스 동작은 그대로다.</para>
        /// </summary>
        public double GetActualPosition(string axisNo)
        {
            var s = GetStatus(axisNo);
            if (!s.IsMoving || !s.IsServoOn || s.CurrentVel <= 0) return s.CurrentPos;

            double distance = s.TargetPos - s.CurrentPos;
            if (Math.Abs(distance) < 1e-9) return s.CurrentPos;

            double ahead = Math.Clamp(SecondsSince(_simStamp), 0.0, 0.1);
            double moved = Math.Min(Math.Abs(distance), s.CurrentVel * ahead);
            return s.CurrentPos + Math.Sign(distance) * moved;
        }

        public Task<bool> ServoOn(string axisNo, bool isOn)
        {
            if (_axisStates.TryGetValue(axisNo, out var state))
            {
                state.IsServoOn = isOn;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        // ★ MoveAbs: acc, dec 매개변수 추가
        public Task<bool> MoveAbs(string axisNo, double pos, double vel, double acc, double dec)
        {
            var state = GetStatus(axisNo);
            if (!state.IsServoOn)
                return Task.FromResult(false);

            if (_axisStates.TryGetValue(axisNo, out state))
            {
                state.IsMoving     = true;
                state.IsInPosition = false;
                state.TargetPos    = pos;
                state.CurrentVel   = vel;

                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        // ★ MoveRel: acc, dec 매개변수 추가
        public Task<bool> MoveRel(string axisNo, double distance, double vel, double acc, double dec)
        {
            var state = GetStatus(axisNo);
            if (!state.IsServoOn)
                return Task.FromResult(false);

            if (_axisStates.TryGetValue(axisNo, out state))
            {
                state.IsMoving     = true;
                state.IsInPosition = false;
                state.TargetPos    = state.CurrentPos + distance;
                state.CurrentVel   = vel;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        // ★ MoveJog: acc, dec 매개변수 추가
        public Task<bool> MoveJog(string axisNo, bool isForward, double vel, double acc, double dec)
        {
            var state = GetStatus(axisNo);
            if (!state.IsServoOn)
                return Task.FromResult(false);

            if (_axisStates.TryGetValue(axisNo, out state))
            {
                state.IsMoving = true;
                state.CurrentVel = vel;
                // Jog는 목적지가 없으므로 아주 먼 곳으로 설정하거나 시뮬레이션 로직 분리 필요
                state.TargetPos = isForward ? 999999 : -999999;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task<bool> Stop(string axisNo)
        {
            if (_axisStates.TryGetValue(axisNo, out var state))
            {
                state.IsMoving = false;
                state.CurrentVel = 0;
                state.TargetPos = state.CurrentPos; // 현재 위치에서 멈춤
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        // 원점복귀 시뮬레이션 속도(mm/s) — 50ms 주기에서 가시적으로 보이는 수준
        private const double HomingVelocity = 30.0;

        public async Task<bool> Home(string axisNo)
        {
            var state = GetStatus(axisNo);
            if (!state.IsServoOn)
                return false;

            if (!_axisStates.TryGetValue(axisNo, out state))
                return false;

            // 이미 원점인 경우에도 한 번 더 스냅하고 종료
            if (Math.Abs(state.CurrentPos) < 1e-6)
            {
                state.CurrentPos = 0;
                state.IsHomeDone = true;
                state.IsMoving = false;
                state.CurrentVel = 0;
                state.TargetPos = 0;
                state.IsInPosition = true;
                return true;
            }

            // 실제 장비의 home seek 동작 흉내 — 0을 향해 일정 속도로 이동
            state.IsHomeDone   = false;
            state.IsInPosition = false;
            state.TargetPos    = 0.0;
            state.CurrentVel   = HomingVelocity;
            state.IsMoving     = true;

            // UpdateSimulation이 50ms 주기로 CurrentPos를 0에 수렴시킴
            while (state.IsMoving)
                await Task.Delay(20).ConfigureAwait(false);

            state.IsHomeDone = true;
            return true;
        }

        public Task<bool> ResetAlarm(string axisNo) => Task.FromResult(true);
    }
}