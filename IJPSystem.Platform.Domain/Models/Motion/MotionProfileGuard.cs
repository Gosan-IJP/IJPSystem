namespace IJPSystem.Platform.Domain.Models.Motion
{
    /// <summary>
    /// 이동 프로파일 안전장치 — 속도·가감속 중 하나라도 0 이하면 안전 최소값으로 채운다.
    ///
    /// <para><b>왜 필요한가</b>: 속도/가감속이 0 이면 드라이브가 모션을 시작하지 않는다. 명령은 나갔는데
    /// 실제로 안 움직이고 InPosition(=!IsMoving)이 즉시 통과해, 시퀀스가 '미이동 상태로 완료'된다
    /// (실장 재현: 레시피 모터 속도 미설정 → X 미이동·초기화 완료). MotorConfig.json 에도 Move 프로파일이
    /// 없어 fallback 이 0 이 되는 구조라 여기서 막는다.</para>
    ///
    /// <para>축 화면의 이동과 자동 운전의 이동이 <b>같은 규칙</b>을 써야 해서 한 곳에 둔다(2026-09-14) —
    /// 예전에는 AxisViewModel 안에만 있었고, 자동 운전도 그 화면 객체를 거쳐서만 이 규칙을 탔다.</para>
    /// </summary>
    public static class MotionProfileGuard
    {
        public const double DefaultVelocity = 20.0;
        public const double DefaultAccel    = 200.0;

        /// <summary>
        /// 쓸 수 있는 프로파일을 돌려준다. 보정했으면 <paramref name="corrected"/> 가 true 다(경고를 남길 것).
        /// </summary>
        /// <param name="profile">쓰려던 프로파일.</param>
        /// <param name="fallbackVelocity">속도가 0 일 때 먼저 볼 값(축의 Move 속도). 이것도 0 이면 <see cref="DefaultVelocity"/>.</param>
        public static Profile EnsureUsable(Profile profile, double fallbackVelocity, out bool corrected)
        {
            corrected = profile.Velocity <= 0 || profile.Acceleration <= 0 || profile.Deceleration <= 0;
            if (!corrected) return profile;

            return new Profile
            {
                Velocity     = profile.Velocity > 0 ? profile.Velocity
                             : fallbackVelocity > 0 ? fallbackVelocity : DefaultVelocity,
                Acceleration = profile.Acceleration > 0 ? profile.Acceleration : DefaultAccel,
                Deceleration = profile.Deceleration > 0 ? profile.Deceleration : DefaultAccel,
            };
        }
    }
}
