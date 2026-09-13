using IJPSystem.Platform.Domain.Interfaces;

namespace IJPSystem.Machines.Pulse
{
    // ※ 인터락(CanOperate/CanStartSequence)과 CurrentState 는 뺐다(2026-09-13).
    //   부르는 곳이 없었고 CurrentState 는 한 번도 바뀌지 않아, 있는 것만 보고 "인터락이 걸려 있다" 로
    //   오해하기 쉬웠다. 오토런 사전 체크는 사용자 요청(2026-07)대로 원점복귀 완료만 보며
    //   MainDashboardViewModel.CheckPrerequisites 에 있다. 운전 중 EMO 는 같은 화면의 센서 폴링이 잡는다.
    public class PulseController
    {
        private readonly IMachine _machine;

        public PulseController(IMachine machine)
        {
            _machine = machine;
        }

        public IMachine GetMachine() => _machine;
    }
}
