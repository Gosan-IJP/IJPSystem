using System.Collections.Generic;
using System.Linq;

namespace IJPSystem.Platform.Domain.Models.Motion
{
    /// <summary>
    /// 축별 속도·가감속 상한(JSON). 넣지 않은 항목은 <see cref="SpeedLimitConfig.Fallback"/> 값을 쓴다.
    ///
    /// <para>
    /// 축마다 따로 두는 이유: 같은 숫자라도 축이 받는 실제 속도가 다르다. 논리단위 1 에 필요한 펄스 수
    /// (<see cref="AxisDeviceInfo.EncoderPulsePerUnit"/>)가 X 2000 / T 10370 / DW-Y 16000 으로 8배까지
    /// 차이 나고, 단위도 mm 와 deg 가 섞여 있다. 전 축 공통 숫자 하나로는 어느 축에는 헐겁고 어느
    /// 축에는 빡빡하다.
    /// </para>
    /// </summary>
    public class SpeedLimitConfig
    {
        /// <summary>일반 이동(Move) 최대 속도. null 이면 <see cref="Fallback"/>.</summary>
        public double? MaxVelocity { get; set; }

        /// <summary>조그 최대 속도. null 이면 <see cref="MaxVelocity"/>, 그것도 없으면 <see cref="Fallback"/>.</summary>
        public double? MaxJogVelocity { get; set; }

        /// <summary>인쇄 스캔 최대 속도. null 이면 <see cref="MaxVelocity"/>, 그것도 없으면 <see cref="Fallback"/>.</summary>
        public double? MaxPrintVelocity { get; set; }

        /// <summary>가속도·감속도 최대값(세 프로파일 공통). null 이면 <see cref="Fallback"/>.</summary>
        public double? MaxAcceleration { get; set; }

        /// <summary>
        /// 설정에 값이 없는 축에 쓰는 상한.
        ///
        /// <para>처음에는 예전 레시피 저장 코드에 박혀 있던 숫자를 그대로 옮겨 두었으나(조그 5000 ·
        /// 인쇄 5000 · 가감속 50000), 실제 장비가 쓰는 범위와 자리수가 달라 오타를 걸러내지 못했다.
        /// 2026-09-21 에 실제 범위에 맞춰 조였다.</para>
        ///
        /// <para>★<c>MotorConfig.json</c> 에 축별 <c>SpeedLimit</c> 을 넣지 않은 현장은 이 숫자가
        /// 상한이 된다 — 즉 <b>설정을 안 넣으면 더 빡빡해진다</b>. 10호기 MotorConfig 가 의도한
        /// 가감속은 3000 인데 여기 기본값은 2000 이라, 설정이 빠진 축은 2000 에서 걸린다.
        /// 값을 조일 때는 현장 MotorConfig 에 SpeedLimit 이 들어가 있는지 함께 확인할 것.</para>
        /// </summary>
        public static class Fallback
        {
            public const double MoveVelocity  = 2000;
            public const double JogVelocity   = 1000;
            public const double PrintVelocity = 500;
            public const double Acceleration  = 2000;
        }

        /// <summary>그 프로파일 종류의 최대 속도.</summary>
        public double MaxVelocityOf(MotionProfileKind kind) => kind switch
        {
            MotionProfileKind.Jog      => MaxJogVelocity   ?? MaxVelocity ?? Fallback.JogVelocity,
            MotionProfileKind.Printing => MaxPrintVelocity ?? MaxVelocity ?? Fallback.PrintVelocity,
            _                          => MaxVelocity      ?? Fallback.MoveVelocity,
        };

        /// <summary>가속도·감속도 최대값.</summary>
        public double MaxAccel => MaxAcceleration ?? Fallback.Acceleration;
    }

    /// <summary>
    /// 모터 속도·가감속 범위 검사.
    ///
    /// <para>
    /// <b>왜 필요한가</b>: 화면의 속도·가감속 칸은 자유 입력이라 자리수를 하나 더 치면(200 → 2000)
    /// 그대로 드라이브에 내려간다. <see cref="MotionProfileGuard"/> 는 0 방어(하한)만 하고 상한은 보지
    /// 않는다. 레시피 저장 때 코드에 박힌 숫자로 일부만 걸렀는데, Move 가감속과 조그 가감속은
    /// 그 검사에서 빠져 있었다.
    /// </para>
    /// <para>
    /// <b>막는 지점</b>: 저장(레시피)과 명령(이동·조그·인쇄) 양쪽이다. 티칭 좌표와 달리 속도는 저장하지
    /// 않은 편집값이 그대로 수동 이동에 쓰이므로, 저장만 막으면 화면에서 친 값으로 축이 달린다.
    /// 값을 조용히 깎지 않는다 — 친 값과 실제 값이 다르면 그 뒤의 판단이 전부 틀어진다.
    /// </para>
    /// </summary>
    public static class SpeedLimitCheck
    {
        /// <summary>범위를 벗어난 항목 하나.</summary>
        public readonly struct Violation
        {
            public Violation(string axisName, MotionProfileKind kind, string field, double value, double max)
            {
                AxisName = axisName;
                Kind = kind;
                Field = field;
                Value = value;
                Max = max;
            }

            public string AxisName { get; }
            public MotionProfileKind Kind { get; }
            /// <summary>"속도" · "가속도" · "감속도".</summary>
            public string Field { get; }
            public double Value { get; }
            public double Max { get; }

            public string KindText => Kind switch
            {
                MotionProfileKind.Jog      => "조그",
                MotionProfileKind.Printing => "인쇄",
                _                          => "이동",
            };

            public override string ToString() =>
                $"{AxisName} · {KindText} {Field} = {Value:0.###}  (허용 0~{Max:0.###})";
        }

        /// <summary>축 하나의 한 프로파일을 검사한다. 명령 직전(이동·조그·인쇄)에 쓴다.</summary>
        public static IReadOnlyList<Violation> Find(AxisDeviceInfo axis, MotionProfileKind kind, Profile profile)
        {
            var bad = new List<Violation>();
            if (axis == null || profile == null) return bad;

            var limit = axis.SpeedLimit ?? new SpeedLimitConfig();
            double maxVel = limit.MaxVelocityOf(kind);
            double maxAcc = limit.MaxAccel;

            Check(bad, axis.Name, kind, "속도",   profile.Velocity,     maxVel);
            Check(bad, axis.Name, kind, "가속도", profile.Acceleration, maxAcc);
            Check(bad, axis.Name, kind, "감속도", profile.Deceleration, maxAcc);
            return bad;
        }

        /// <summary>축들의 Move·Jog·인쇄 프로파일을 모두 검사한다. 레시피 저장 직전에 쓴다.</summary>
        public static IReadOnlyList<Violation> Find(IEnumerable<AxisDeviceInfo> axes)
        {
            var bad = new List<Violation>();
            foreach (var axis in axes)
            {
                if (axis?.MotionConfig == null) continue;
                bad.AddRange(Find(axis, MotionProfileKind.Move,     axis.MotionConfig.Move));
                bad.AddRange(Find(axis, MotionProfileKind.Jog,      axis.MotionConfig.Jog));
                bad.AddRange(Find(axis, MotionProfileKind.Printing, axis.MotionConfig.Printing));
            }
            return bad;
        }

        // 0 이하는 여기서 막지 않는다 — MotionProfileGuard 가 안전 최소값으로 채워 '안 움직이는 명령'을
        // 막고 있고, 미설정(0)까지 저장을 막으면 축을 등록만 해 둔 레시피를 저장할 수 없다.
        // 다만 음수는 방향을 뒤집는 값이라 걸러 낸다.
        private static void Check(List<Violation> bad, string axisName, MotionProfileKind kind,
                                  string field, double value, double max)
        {
            if (value < 0 || value > max)
                bad.Add(new Violation(axisName, kind, field, value, max));
        }

        /// <summary>경고창·로그에 띄울 문구. 항목이 많아도 창이 화면을 넘지 않게 앞부분만 적는다.</summary>
        public static string Message(IReadOnlyList<Violation> violations, bool english, int maxLines = 8)
        {
            string head = english
                ? "The following motor speed values are out of the allowed range:"
                : "아래 모터 속도 설정이 허용 범위를 벗어났습니다:";

            string body = string.Join("\n", violations.Take(maxLines).Select(v => "  • " + Line(v, english)));
            if (violations.Count > maxLines)
                body += english
                    ? $"\n  … and {violations.Count - maxLines} more"
                    : $"\n  … 외 {violations.Count - maxLines}건";

            string tail = english
                ? "\n\nLimits come from SpeedLimit in MotorConfig.json."
                : "\n\n허용 범위는 MotorConfig.json 의 축별 SpeedLimit 이 정합니다.";

            return head + "\n\n" + body + tail;
        }

        private static string Line(Violation v, bool english)
        {
            if (!english) return v.ToString();

            string kind = v.Kind switch
            {
                MotionProfileKind.Jog      => "Jog",
                MotionProfileKind.Printing => "Print",
                _                          => "Move",
            };
            string field = v.Field switch
            {
                "가속도" => "acceleration",
                "감속도" => "deceleration",
                _        => "velocity",
            };
            return $"{v.AxisName} · {kind} {field} = {v.Value:0.###}  (allowed 0~{v.Max:0.###})";
        }
    }
}
