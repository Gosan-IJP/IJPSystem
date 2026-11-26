using IJPSystem.Platform.Domain.Enums;
using IJPSystem.Platform.Domain.Models.Motion;

namespace IJPSystem.Platform.Domain.Interfaces
{
    public interface IMachine
    {
        IIODriver IO { get; }
        IMotionDriver Motion { get; }
        IVisionDriver Vision { get; }
        MotionAxisRoot Config { get; set; }
        string MachineName { get; }

        void Initialize();
        void Terminate();

        // 시스템 상태 (램프)
        void SetSystemStatus(MachineState state);

        /// <summary>
        /// 부저만 따로 켜고 끈다. 경광등·상태는 건드리지 않는다.
        ///
        /// <para>알람 창을 닫으면 부저는 멎어야 한다 — 알람을 해제했는지(RESET)와는 별개다.
        /// 확인만 하고 닫은 경우(ACK)에도 알람은 남고 적색등도 켜져 있지만, 소리는 그칠 수 있어야
        /// 사람이 조치를 할 수 있다. <see cref="SetSystemStatus"/> 는 상태가 바뀔 때만 불리므로
        /// 부저만 끄는 경로가 따로 필요하다.</para>
        /// </summary>
        void SetBuzzer(bool on);

        // 도어
        void OpenDoor();
        void CloseDoor();
        bool IsDoorLocked();

        // Vacuum
        void VacuumOn();
        void VacuumOff();

        // 센서
        bool IsGlassDetected();
        bool IsEmoActive();
        bool IsPressureOk(int swNo);

        // 온도 알람 (2호기 X008/X009 — 1호기는 미배선이라 항상 false)
        bool IsTempLowAlarm();
        bool IsTempHighAlarm();

        // 드레인 밸브 (2호기 Y011 — 1호기는 미배선이라 no-op)
        void SetDrainValve(bool on);

        // 시뮬레이션 전용 (가상 드라이버에서만 의미 있음)
        void SimulateDoorLockAfter(int delayMs);
    }
}