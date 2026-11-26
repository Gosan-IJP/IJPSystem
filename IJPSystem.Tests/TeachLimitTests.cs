using System.Collections.Generic;
using System.Linq;
using IJPSystem.Platform.Domain.Models.Motion;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 티칭 저장 범위 판정. T축을 좁은 범위로 묶는 근거가 이 판정이라, 경계 부호가 뒤집히면
    /// 범위 밖 좌표가 그대로 레시피에 굳는다.
    ///
    /// <para>아래 검사들이 쓰는 0~30 은 <b>판정 로직을 보려고 만든 값</b>이다.
    /// 실제 설정값은 맨 아래 MotorConfig 검사 하나가 지킨다.</para>
    /// </summary>
    public class TeachLimitTests
    {
        private static AxisDeviceInfo T(double? min, double? max) => new()
        {
            AxisNo = "T",
            Name = "T AXIS",
            Unit = "deg",
            TeachLimit = new TeachLimitConfig { Min = min, Max = max },
        };

        // 범위 안이면 통과
        [Theory]
        [InlineData(0)]      // 하한 경계는 포함
        [InlineData(15)]
        [InlineData(30)]     // 상한 경계는 포함
        public void InRange_Passes(double pos)
            => Assert.True(T(0, 30).IsWithinTeachLimit(pos));

        // 범위 밖이면 거부
        [Theory]
        [InlineData(-0.001)]
        [InlineData(-5)]
        [InlineData(30.001)]
        [InlineData(90)]
        public void OutOfRange_Rejected(double pos)
            => Assert.False(T(0, 30).IsWithinTeachLimit(pos));

        // 범위 미설정 축은 어디든 통과
        [Fact]
        public void NoRangeAxis_AlwaysPasses()
        {
            var axis = new AxisDeviceInfo { AxisNo = "X", Name = "X AXIS", Unit = "mm" };
            Assert.True(axis.IsWithinTeachLimit(-99999));
            Assert.True(axis.IsWithinTeachLimit(99999));
        }

        // 한쪽만 설정하면 그쪽만 막는다
        [Fact]
        public void OneSidedRange_BlocksOnlyThatSide()
        {
            var onlyMax = T(null, 30);
            Assert.True(onlyMax.IsWithinTeachLimit(-1000));   // 하한 없음
            Assert.False(onlyMax.IsWithinTeachLimit(31));

            var onlyMin = T(0, null);
            Assert.False(onlyMin.IsWithinTeachLimit(-1));
            Assert.True(onlyMin.IsWithinTeachLimit(1000));    // 상한 없음
        }

        // 표기는 단위까지 붙여 안내문에 그대로 쓴다
        [Fact]
        public void Text_IncludesUnitForMessage()
        {
            Assert.Equal("0~30deg", T(0, 30).TeachLimitText);
            Assert.Equal("-∞~30deg", T(null, 30).TeachLimitText);
            Assert.Equal("0~+∞deg", T(0, null).TeachLimitText);
            Assert.Equal("", new AxisDeviceInfo { Unit = "mm" }.TeachLimitText);
        }

        // ── 저장 직전 검사 ────────────────────────────────────────────────
        private static readonly AxisDeviceInfo X = new() { AxisNo = "X", Name = "X AXIS", Unit = "mm" };

        private static (string, IReadOnlyDictionary<string, double>, IReadOnlyDictionary<string, bool>?)
            Point(string name, double tDeg, bool tUsed = true) =>
            (name,
             new Dictionary<string, double> { ["X AXIS"] = 9999, ["T AXIS"] = tDeg },
             new Dictionary<string, bool>   { ["X AXIS"] = true, ["T AXIS"] = tUsed });

        // 범위 안이면 저장을 막지 않는다
        [Fact]
        public void InRange_DoesNotBlockSave()
        {
            var bad = TeachLimitCheck.Find(new[] { Point("PRINT", 30) }, new[] { X, T(0, 30) });
            Assert.Empty(bad);
        }

        // 범위 밖이면 어느 포인트의 어느 축인지 알려준다
        [Fact]
        public void OutOfRange_ReportsPointAndAxis()
        {
            var bad = TeachLimitCheck.Find(new[] { Point("PRINT", 45) }, new[] { X, T(0, 30) });

            var v = Assert.Single(bad);
            Assert.Equal("PRINT", v.PointName);
            Assert.Equal("T AXIS", v.Axis.Name);
            Assert.Equal(45, v.Value);
            Assert.Contains("0~30deg", v.ToString());
        }

        // 제한 없는 축은 아무리 커도 통과
        [Fact]
        public void UnlimitedAxis_AnyValuePasses()
        {
            // X 는 9999mm 지만 TeachLimit 이 없다 — 잡히면 안 된다.
            var bad = TeachLimitCheck.Find(new[] { Point("PRINT", 10) }, new[] { X, T(0, 30) });
            Assert.Empty(bad);
        }

        // 사용 안 함으로 꺼 둔 축은 검사하지 않는다
        [Fact]
        public void DisabledAxis_NotChecked()
        {
            var bad = TeachLimitCheck.Find(new[] { Point("PRINT", 45, tUsed: false) }, new[] { X, T(0, 30) });
            Assert.Empty(bad);
        }

        // 여러 포인트가 걸리면 전부 모은다
        [Fact]
        public void MultipleViolations_AllCollected()
        {
            var bad = TeachLimitCheck.Find(
                new[] { Point("HOME", -1), Point("PRINT", 45), Point("PURGE", 15) },
                new[] { X, T(0, 30) });

            Assert.Equal(2, bad.Count);
            Assert.Equal(new[] { "HOME", "PRINT" }, bad.Select(v => v.PointName));
        }

        // 안내문은 넘치면 나머지 건수로 접는다
        [Fact]
        public void Message_CollapsesOverflowIntoCount()
        {
            var points = Enumerable.Range(0, 10).Select(i => Point($"P{i}", 45));
            var bad = TeachLimitCheck.Find(points, new[] { T(0, 30) });

            string msg = TeachLimitCheck.Message(bad, english: false, maxLines: 3);
            Assert.Contains("P0", msg);
            Assert.Contains("… 외 7건", msg);
            Assert.DoesNotContain("P9", msg);
        }

        /// <summary>
        /// 실제 MotorConfig.json 의 T축 TeachLimit 이 <b>있고, 0 을 중심으로 대칭</b>인지.
        ///
        /// <para>정렬 보정은 양쪽으로 간다 — 한쪽만 허용하면 티칭 값을 0 에 둔 순간
        /// 음의 보정을 저장할 수 없게 된다(2026-08-25). 설정이 통째로 빠지면 제한 자체가 사라진다.</para>
        ///
        /// <para>★2026-11-24: 전에는 ±10 을 글자 그대로 못 박았는데, 실장에서 범위를 ±20 으로
        /// 넓히자 이 테스트가 깨졌다. 값 자체는 호기·기구에 따라 바뀌는 커미셔닝 수치지
        /// 코드가 지킬 불변식이 아니다 — 지켜야 할 것은 '있는가'와 '대칭인가'다.
        /// 터무니없는 값만 상한으로 거른다(회전 보정이 수십 도일 리 없다).</para>
        /// </summary>
        [Fact]
        public void MotorConfigTAxis_TeachLimitIsPresentAndSymmetric()
        {
            // bin 깊이를 세어 ".." 를 쌓으면 폴더 구조가 바뀔 때 조용히 건너뛰는 테스트가 된다.
            // 위로 훑어 찾고, 못 찾으면 실패시킨다.
            string? path = null;
            for (var d = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
                 d != null && path == null; d = d.Parent)
            {
                string c = System.IO.Path.Combine(d.FullName, "Config", "MotorConfig.json");
                if (System.IO.File.Exists(c)) path = c;
            }
            Assert.True(path != null, "Config/MotorConfig.json 을 찾지 못했습니다.");

            var root = System.Text.Json.JsonSerializer.Deserialize<MotionAxisRoot>(
                System.IO.File.ReadAllText(path!),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            var t = System.Linq.Enumerable.Single(root!.MotionAxisList, a => a.AxisNo == "T");
            Assert.True(t.TeachLimit != null, "T축에 TeachLimit 이 없습니다 — 제한이 사라집니다.");

            Assert.True(t.TeachLimit!.Min.HasValue && t.TeachLimit!.Max.HasValue,
                        "T축 TeachLimit 의 Min/Max 가 비어 있습니다 — 한쪽만 적으면 반대쪽 제한이 사라집니다.");

            double min = t.TeachLimit!.Min!.Value, max = t.TeachLimit!.Max!.Value;
            Assert.True(max > 0,          $"T축 TeachLimit.Max 가 {max} 입니다 — 양(+) 보정을 저장할 수 없습니다.");
            Assert.True(min < 0,          $"T축 TeachLimit.Min 이 {min} 입니다 — 음(-) 보정을 저장할 수 없습니다.");
            Assert.True(max == -min,      $"T축 TeachLimit 이 대칭이 아닙니다({min} ~ {max}) — 한쪽 보정만 막힙니다.");
            Assert.True(max <= 45,        $"T축 TeachLimit 이 ±{max}° 입니다 — 회전 보정 범위로는 너무 넓습니다. 오타가 아닌지 확인하세요.");
        }
    }
}
