using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Infrastructure.Vision;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 글라스 자동 정렬 시퀀스 — 순서와 멈추는 조건.
    ///
    /// <para>실제 카메라·모터는 <see cref="IGlassAlignService"/> 뒤에 있어 여기서는 가짜를 끼운다.
    /// 확인하려는 것은 "움직였나"가 아니라 <b>못 믿을 때 멈추는가</b>와 <b>순서가 맞는가</b>다 —
    /// 반쯤 움직인 뒤 멈추면 글라스를 다시 놔야 하고, 순서가 틀리면 엉뚱한 자리에서 찍는다.</para>
    /// </summary>
    public class GlassAlignSequenceTests
    {
        /// <summary>무엇이 어떤 순서로 불렸는지만 적는 가짜.</summary>
        private sealed class FakeAlign : IGlassAlignService
        {
            public List<string> Calls { get; } = new();
            public string? NotReadyReason { get; set; }
            public int MaxPasses { get; set; } = 3;
            public bool IsEnabled { get; set; } = true;

            /// <summary>몇 번째 검증부터 통과시킬지. 1 이면 첫 번째에 통과.</summary>
            public int VerifyOkFrom { get; set; } = 1;
            public int VerifyCount { get; private set; }

            /// <summary>Calls 에 넣지 않는다 — 그 목록은 "무엇이 움직이고 찍혔나"만 담는다.</summary>
            public int BeginRunCount { get; private set; }
            public void BeginRun() => BeginRunCount++;

            public Task<string> MoveToMark1Async(CancellationToken ct) => Say("MoveMark1");
            // 복귀는 이동과 <b>다른 이름</b>으로 적는다 — 둘을 같은 이름으로 적으면 회전 뒤 복귀가
            // 다시 절대 이동(T 포함)으로 돌아가도 시험이 통과해 버린다.
            public Task<string> ReturnToMark1Async(CancellationToken ct) => Say("ReturnMark1");
            public Task<string> MoveToMark2Async(CancellationToken ct) => Say("MoveMark2");
            public Task<string> MeasureAsync(int slot, CancellationToken ct) => Say("Measure" + slot);
            public Task<string> CorrectRotationAsync(CancellationToken ct) => Say("Rotate");
            public Task<string> CorrectShiftAsync(CancellationToken ct) => Say("Shift");

            /// <summary>몇 번째 회전 검증부터 통과시킬지.</summary>
            public int AngleOkFrom { get; set; } = 1;
            public int AngleVerifyCount { get; private set; }

            public Task<(bool Ok, string Message)> VerifyAngleAsync(CancellationToken ct)
            {
                Calls.Add("VerifyAngle");
                AngleVerifyCount++;
                bool ok = AngleVerifyCount >= AngleOkFrom;
                return Task.FromResult((ok, ok ? "회전 확인" : "회전 보정 뒤 더 기울었습니다"));
            }

            public Task<(bool Ok, string Message)> VerifyAsync(CancellationToken ct)
            {
                Calls.Add("Verify");
                VerifyCount++;
                bool ok = VerifyCount >= VerifyOkFrom;
                return Task.FromResult((ok, ok ? "정렬 완료" : "아직 벗어나 있습니다"));
            }

            private Task<string> Say(string what) { Calls.Add(what); return Task.FromResult(what); }
        }

        /// <summary>
        /// 인쇄 시퀀스와 <b>같은 한 벌</b>(마크1 이동 포함). 아래 번호 시험이 전부 이것을 본다.
        /// 글라스 화면 버튼은 마크1 이동을 빼는데, 그건 따로 시험한다.
        /// </summary>
        private static IReadOnlyList<SequenceStepDef> Steps(IGlassAlignService? align)
            => GlassAlignSequence.Build(null!, null!, align, moveToMark1First: true);

        /// <summary>모션 대기 단계는 장비가 필요하다 — 여기서는 정렬 서비스가 하는 단계만 돌린다.</summary>
        private static async Task RunAlignStepsAsync(IReadOnlyList<SequenceStepDef> steps, params int[] numbers)
        {
            foreach (int n in numbers)
                await steps.Single(s => s.Number == n).Action(CancellationToken.None);
        }

        // ── 순서 ─────────────────────────────────────────────────────────

        // 단계는 번호가 비지도 겹치지도 않는다
        [Fact]
        public void StepNumbers_NoGapsNoDuplicates()
        {
            var steps = Steps(new FakeAlign());

            Assert.Equal(Enumerable.Range(1, steps.Count), steps.Select(s => s.Number));
            Assert.Equal(steps.Count, steps.Select(s => s.Name).Distinct().Count());
        }

        // 마크는 이동한 뒤에 찍는다
        [Fact]
        public void Mark_GrabbedAfterMove()
        {
            // 찍고 나서 옮기면 두 장이 같은 자리가 되어 각도가 0 으로 나온다.
            var names = Steps(new FakeAlign()).Select(s => s.Name).ToList();

            Assert.True(names.IndexOf("Step_GlassAlign_Mark1MoveDone") < names.IndexOf("Step_GlassAlign_Mark1Find"));
            Assert.True(names.IndexOf("Step_GlassAlign_Mark1Find")    < names.IndexOf("Step_GlassAlign_Mark2Move"));
            Assert.True(names.IndexOf("Step_GlassAlign_Mark2MoveDone") < names.IndexOf("Step_GlassAlign_Mark2Find"));
        }

        // 회전을 고친 뒤에 마크1로 돌아가 평행이동을 고친다
        [Fact]
        public void AfterRotation_ReturnsToMark1ForTranslation()
        {
            // 이 순서라야 회전 때문에 딸려 나간 이동까지 함께 잡힌다 — 척 회전중심 교정이 필요 없어진다.
            var names = Steps(new FakeAlign()).Select(s => s.Name).ToList();

            Assert.True(names.IndexOf("Step_GlassAlign_Mark2Find")   < names.IndexOf("Step_GlassAlign_Rotate"));
            Assert.True(names.IndexOf("Step_GlassAlign_Rotate")      < names.IndexOf("Step_GlassAlign_Mark1Return"));
            Assert.True(names.IndexOf("Step_GlassAlign_Mark1Return") < names.IndexOf("Step_GlassAlign_Shift"));
            Assert.True(names.IndexOf("Step_GlassAlign_Shift")       < names.IndexOf("Step_GlassAlign_Verify"));
        }

        // 측정 순서가 마크1 마크2다
        [Fact]
        public async Task MeasureOrder_Mark1ThenMark2()
        {
            var fake = new FakeAlign();
            var steps = Steps(fake);

            await RunAlignStepsAsync(steps, 1, 2, 4, 5, 7);

            Assert.Equal(new[] { "MoveMark1", "Measure1", "MoveMark2", "Measure2" }, fake.Calls);
        }

        // 화면 버튼은 마크1로 옮기지 않고 촬상부터 한다
        [Fact]
        public void ScreenButton_GrabsWithoutMovingToMark1()
        {
            // 화면에서 누르는 사람은 이미 조그로 마크를 렌즈 밑에 놓았다. 거기서 다시
            // GLASS ALIGN 절대 이동을 내면 맞춰 놓은 자리를 티칭값으로 덮어쓴다.
            var screen = GlassAlignSequence.Build(null!, null!, new FakeAlign());
            var names  = screen.Select(s => s.Name).ToList();

            Assert.DoesNotContain("Step_GlassAlign_Mark1Move", names);
            Assert.DoesNotContain("Step_GlassAlign_Mark1MoveDone", names);

            // 나머지는 그대로다 — 준비 확인으로 시작해 마크1 촬상으로 이어진다.
            Assert.Equal("Step_GlassAlign_Ready", names[0]);
            Assert.Equal("Step_GlassAlign_Mark1Find", names[1]);
            Assert.Equal(Enumerable.Range(1, screen.Count), screen.Select(s => s.Number));
        }

        // 인쇄 시퀀스는 마크1로 옮기는 단계를 그대로 둔다
        [Fact]
        public void PrintSequence_KeepsMoveToMark1()
        {
            // 여기서는 사람이 자리를 잡아 주지 않는다 — 스스로 가야 한다.
            var names = GlassAlignSequence.Embedded(null!, new FakeAlign { IsEnabled = true }, 4)
                                          .Select(s => s.Name).ToList();

            Assert.Contains("Step_GlassAlign_Mark1Move", names);
            Assert.Contains("Step_GlassAlign_Mark1MoveDone", names);
        }

        // 판을 시작할 때 앞 판의 오차를 지운다
        [Fact]
        public async Task NewPlate_ClearsPreviousError()
        {
            // 안 지우면 새 글라스의 첫 측정을 앞 글라스의 오차와 견준다.
            var fake = new FakeAlign();
            var steps = Steps(fake);

            await steps[0].Action(CancellationToken.None);

            Assert.Equal(1, fake.BeginRunCount);
        }

        // ── 멈추는 조건 ──────────────────────────────────────────────────

        // 준비가 안 됐으면 움직이기 전에 멈춘다
        [Fact]
        public async Task NotReady_StopsBeforeMoving()
        {
            // 반쯤 움직인 뒤 멈추면 글라스를 다시 놔야 한다.
            var fake = new FakeAlign { NotReadyReason = "µm/px 교정이 없습니다" };
            var steps = Steps(fake);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => steps[0].Action(CancellationToken.None));

            Assert.Contains("교정", ex.Message);
            Assert.Empty(fake.Calls);          // 아무것도 움직이지 않았다
        }

        // 서비스가 안 꽂혀 있으면 그 사실을 말한다
        [Fact]
        public async Task NoService_SaysSo()
        {
            // 조용히 아무것도 안 하면 "정렬했다"로 읽힌다.
            var steps = Steps(null);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => steps[0].Action(CancellationToken.None));

            Assert.Contains("연결되지 않았습니다", ex.Message);
        }

        // 허용 오차 안이면 검증이 통과한다
        [Fact]
        public async Task WithinTolerance_VerifyPasses()
        {
            var fake = new FakeAlign { VerifyOkFrom = 1 };
            var steps = Steps(fake);

            await steps.Single(s => s.Name == "Step_GlassAlign_Verify").Action(CancellationToken.None);

            Assert.Equal(1, fake.VerifyCount);
        }

        // 끝내 못 맞추면 실패로 세운다
        [Fact]
        public async Task NeverAligned_Fails()
        {
            // 못 맞춘 글라스를 맞춘 것으로 알고 인쇄하면 안 된다.
            var fake = new FakeAlign { VerifyOkFrom = 99 };
            var steps = Steps(fake);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => steps.Single(s => s.Name == "Step_GlassAlign_Verify").Action(CancellationToken.None));

            Assert.Contains("벗어나", ex.Message);
        }


        // 마지막에 마크2로 다시 가서 각도를 잰다
        [Fact]
        public void Finally_RemeasuresAngleAtMark2()
        {
            // X·Y 는 기울어진 채로도 맞출 수 있다 — 마크1 만 보고 끝내면
            // T 를 반대로 돌려 두 배로 기울어진 글라스가 "완료"로 나간다.
            var names = Steps(new FakeAlign()).Select(s => s.Name).ToList();

            Assert.True(names.IndexOf("Step_GlassAlign_Verify")           < names.IndexOf("Step_GlassAlign_Mark2Recheck"));
            Assert.True(names.IndexOf("Step_GlassAlign_Mark2Recheck")     < names.IndexOf("Step_GlassAlign_Mark2RecheckDone"));
            Assert.True(names.IndexOf("Step_GlassAlign_Mark2RecheckDone") < names.IndexOf("Step_GlassAlign_VerifyAngle"));

            // 회전 검증이 마지막이다 — 뒤에 이동이 더 있으면 잰 값이 의미를 잃는다.
            Assert.Equal("Step_GlassAlign_VerifyAngle", names[^1]);
        }

        // 회전이 안 펴졌으면 실패로 세운다
        [Fact]
        public async Task RotationNotCorrected_Fails()
        {
            var fake = new FakeAlign { AngleOkFrom = 99 };
            var steps = Steps(fake);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => steps.Single(s => s.Name == "Step_GlassAlign_VerifyAngle").Action(CancellationToken.None));

            Assert.Contains("기울", ex.Message);
        }

        // 회전 검증은 찍기 전에 마크2로 옮긴다
        [Fact]
        public async Task RotationVerify_MovesToMark2BeforeGrab()
        {
            var fake = new FakeAlign();
            var steps = Steps(fake);

            await RunAlignStepsAsync(steps, 14, 16);

            Assert.Equal(new[] { "MoveMark2", "VerifyAngle" }, fake.Calls);
        }

        // ── 인쇄 시퀀스에 끼워 넣기 ──────────────────────────────────────

        // 미사용이면 인쇄 시퀀스에 정렬 단계가 생기지 않는다
        [Fact]
        public void Disabled_NoAlignStepsInPrintSequence()
        {
            // 단계를 내 놓고 안에서 건너뛰면 화면에는 정렬하는 것처럼 보인다.
            var fake = new FakeAlign { IsEnabled = false };

            Assert.Empty(GlassAlignSequence.Embedded(null!, fake, 4));
        }

        // 서비스가 없으면 정렬 단계를 만들지 않는다
        [Fact]
        public void NoService_BuildsNoAlignSteps()
        {
            // 레시피 설정을 읽을 길이 없어 켜져 있는지조차 말할 수 없다.
            Assert.Empty(GlassAlignSequence.Embedded(null!, null, 4));
        }

        // 사용이면 번호를 이어받아 단계가 붙는다
        [Fact]
        public void Enabled_StepsAppendedContinuingNumbers()
        {
            var fake = new FakeAlign { IsEnabled = true };

            var embedded = GlassAlignSequence.Embedded(null!, fake, 4);
            var whole = Steps(fake);

            Assert.Equal(whole.Count, embedded.Count);
            Assert.Equal(whole.Select(s => s.Name), embedded.Select(s => s.Name));
            // 번호가 끊기면 화면의 진행 표시가 어긋난다.
            Assert.Equal(Enumerable.Range(4, embedded.Count), embedded.Select(s => s.Number));
        }

        // 오토프린트는 진공 안정화 다음에 정렬한다
        [Fact]
        public void AutoPrint_AlignsAfterVacuumSettle()
        {
            // 진공으로 붙들기 전에 맞추면 글라스가 밀린다.
            GlassAlignServices.Current = new FakeAlign { IsEnabled = true };
            try
            {
                var names = AutoPrintSequence.Build(null!, null!).Select(s => s.Name).ToList();

                int vac   = names.IndexOf("Step_AutoPrint_VacuumStabilize");
                int align = names.IndexOf("Step_GlassAlign_Ready");
                int start = names.IndexOf("Step_AutoPrint_MoveStart");

                Assert.True(vac >= 0 && align >= 0 && start >= 0);
                Assert.Equal(vac + 1, align);       // 바로 다음 단계
                Assert.True(names.IndexOf("Step_GlassAlign_VerifyAngle") < start);
            }
            finally { GlassAlignServices.Current = null; }
        }

        /// <summary>
        /// 패턴 인쇄는 <b>정렬하지 않는다</b>(2026-09-09 결정).
        ///
        /// <para>티칭해 둔 인쇄 원점에 그대로 찍어 보는 시험 인쇄라 피듀셜 마크를 찾을 이유가 없다.
        /// 마크에 맞춰 찍는 것은 오토프린트의 일이다 — 두 시퀀스의 <b>유일한 차이</b>가 이것이라,
        /// 여기가 깨지면 둘이 같아졌거나 플래그가 뒤집힌 것이다.</para>
        /// </summary>
        // 패턴프린트는 정렬하지 않는다
        [Fact]
        public void PatternPrint_DoesNotAlign()
        {
            GlassAlignServices.Current = new FakeAlign { IsEnabled = true };   // 레시피가 켜 놓아도
            try
            {
                var names = PatternPrintSequence.Build(null!, null!).Select(s => s.Name).ToList();
                Assert.DoesNotContain(names, n => n.StartsWith("Step_GlassAlign_"));
            }
            finally { GlassAlignServices.Current = null; }
        }

        /// <summary>오토프린트는 인쇄 시작 위치로 가기 <b>전에</b> 정렬한다 — 뒤에 두면 맞춘 자리를 덮어쓴다.</summary>
        // 오토프린트는 인쇄 시작 위치 이동 앞에서 정렬한다
        [Fact]
        public void AutoPrint_AlignsBeforeMoveToPrintStart()
        {
            GlassAlignServices.Current = new FakeAlign { IsEnabled = true };
            try
            {
                var names = AutoPrintSequence.Build(null!, null!).Select(s => s.Name).ToList();

                Assert.True(names.IndexOf("Step_GlassAlign_VerifyAngle")
                          < names.IndexOf("Step_AutoPrint_MoveStart"));
            }
            finally { GlassAlignServices.Current = null; }
        }

        // 미사용이면 인쇄 시퀀스 번호가 비지 않는다
        [Fact]
        public void Disabled_PrintStepNumbersHaveNoGaps()
        {
            GlassAlignServices.Current = new FakeAlign { IsEnabled = false };
            try
            {
                foreach (var steps in new[]
                {
                    AutoPrintSequence.Build(null!, null!),
                    PatternPrintSequence.Build(null!, null!),
                })
                {
                    Assert.Equal(Enumerable.Range(1, steps.Count), steps.Select(s => s.Number));
                    Assert.DoesNotContain(steps, s => s.Name.StartsWith("Step_GlassAlign_"));
                }
            }
            finally { GlassAlignServices.Current = null; }
        }

        // 사용이어도 인쇄 시퀀스 번호가 이어진다
        [Fact]
        public void Enabled_PrintStepNumbersContinuous()
        {
            GlassAlignServices.Current = new FakeAlign { IsEnabled = true };
            try
            {
                foreach (var steps in new[]
                {
                    AutoPrintSequence.Build(null!, null!),
                    PatternPrintSequence.Build(null!, null!),
                })
                    Assert.Equal(Enumerable.Range(1, steps.Count), steps.Select(s => s.Number));
            }
            finally { GlassAlignServices.Current = null; }
        }

        // 애니메이션 기준 스텝은 이름으로 찾을 수 있다
        [Fact]
        public void AnimationReferenceStep_FoundByName()
        {
            // 대시보드는 "8번이 인쇄" 같은 상수로 돌아갔다. 정렬 16단계를 앞에 넣자 통째로 밀렸다.
            // 이름으로 찾으면 어떤 구성에서도 맞는다 — 그 이름들이 실제로 있는지 여기서 건다.
            string[] anchors =
            {
                "Step_AutoPrint_MoveStart",
                "Step_AutoPrint_HeadDown",
                "Step_Print_Scan",
                "Step_AutoPrint_HeadUpAndMoveReady",
            };

            foreach (bool aligning in new[] { false, true })
            {
                GlassAlignServices.Current = new FakeAlign { IsEnabled = aligning };
                try
                {
                    foreach (int swath in new[] { 1, 2, 3 })
                    foreach (bool bidi in new[] { true, false })
                    {
                        var steps = AutoPrintSequence.Build(null!, null!, swath, 120.0, bidi);
                        var names = steps.Select(s => s.Name).ToList();

                        foreach (string a in anchors)
                            Assert.True(names.Contains(a), $"{a} 없음 (swath={swath}, 양방향={bidi})");

                        // 헤드업은 패스 루프 뒤에 하나뿐이어야 한다 — 여러 개면 이름으로 못 고른다.
                        Assert.Equal(1, names.Count(n => n == "Step_AutoPrint_HeadUpAndMoveReady"));
                        Assert.Equal(1, names.Count(n => n == "Step_AutoPrint_MoveStart"));
                        Assert.Equal(1, names.Count(n => n == "Step_AutoPrint_HeadDown"));

                        // 순서: 시작이동 → 헤드다운 → 인쇄 → 헤드업.
                        Assert.True(names.IndexOf("Step_AutoPrint_MoveStart")
                                  < names.IndexOf("Step_AutoPrint_HeadDown"));
                        Assert.True(names.IndexOf("Step_AutoPrint_HeadDown")
                                  < names.IndexOf("Step_Print_Scan"));
                        Assert.True(names.LastIndexOf("Step_Print_Scan")
                                  < names.IndexOf("Step_AutoPrint_HeadUpAndMoveReady"));
                    }
                }
                finally { GlassAlignServices.Current = null; }
            }
        }

        // 정렬을 켜면 인쇄 스텝 번호가 밀린다
        [Fact]
        public void EnablingAlign_ShiftsPrintStepNumbers()
        {
            // 밀리는 것 자체가 정상이다 — 그래서 화면이 번호를 코드에 박으면 안 된다.
            int Print(bool aligning)
            {
                GlassAlignServices.Current = new FakeAlign { IsEnabled = aligning };
                try
                {
                    return AutoPrintSequence.Build(null!, null!, 1, 0, true)
                        .Single(s => s.Name == "Step_Print_Scan").Number;
                }
                finally { GlassAlignServices.Current = null; }
            }

            Assert.True(Print(true) > Print(false));
        }

        /// <summary>
        /// 회전 보정 뒤 복귀는 <b>MoveToMark1 이 아니다</b>.
        ///
        /// <para>GLASS ALIGN 티칭 포인트에는 T 가 들어 있어서, 복귀를 절대 이동으로 하면 방금 준
        /// 회전 보정이 지워진다. 실장에서 T 를 -0.031° 돌린 65ms 뒤에 절대 이동이 T 를 티칭 값으로
        /// 되돌렸고, 그래서 몇 판을 돌려도 측정 각도가 -0.031° 에서 꿈쩍하지 않았다(2026-08-27).</para>
        ///
        /// <para>되돌리기 쉬운 한 줄이라(둘 다 "마크1 자리로 간다"로 읽힌다) 규약을 못으로 박아 둔다.</para>
        /// </summary>
        // 회전 보정 뒤 복귀는 T를 되돌리지 않는다
        [Fact]
        public async Task ReturnAfterRotation_DoesNotRevertT()
        {
            var fake  = new FakeAlign();
            var steps = Steps(fake);

            await steps.Single(s => s.Name == "Step_GlassAlign_Mark1Return")
                       .Action(CancellationToken.None);

            Assert.Equal(new[] { "ReturnMark1" }, fake.Calls);
        }

        // 스테이지가 Y로 움직이는 단계는 넷이다
        [Fact]
        public async Task StageYMoveSteps_AreFour()
        {
            // 대시보드 애니메이션이 실측 Y 를 그리는 구간이다. 여기 없는 단계에서 그림이 움직이면
            // 거짓말이고, 여기 있는 단계에서 안 움직이면 멈춘 것처럼 보인다.
            var fake = new FakeAlign();
            var steps = Steps(fake);

            var movers = new[]
            {
                "Step_GlassAlign_Mark1Move",     // 정렬 자리로
                "Step_GlassAlign_Mark2Move",     // +피듀셜 간격
                "Step_GlassAlign_Mark1Return",   // -피듀셜 간격
                "Step_GlassAlign_Mark2Recheck",  // +피듀셜 간격(재확인)
            };

            // 마크1 복귀는 이동(MoveMark1)이 아니라 복귀(ReturnMark1)로 부른다 — T 를 빼야 해서다.
            static bool MovesStage(string call) => call is "MoveMark1" or "MoveMark2" or "ReturnMark1";

            foreach (var name in movers)
            {
                fake.Calls.Clear();
                await steps.Single(s => s.Name == name).Action(CancellationToken.None);
                Assert.True(fake.Calls.Count == 1 && MovesStage(fake.Calls[0]),
                            $"{name} 가 스테이지를 움직이지 않는다");
            }

            // 나머지 정렬 단계는 찍거나 돌리거나 판정만 한다 — Y 는 가만히 있다.
            foreach (var s in steps.Where(x => x.Name.StartsWith("Step_GlassAlign_")
                                            && !movers.Contains(x.Name)))
            {
                fake.Calls.Clear();
                try { await s.Action(CancellationToken.None); } catch { /* 판정 실패는 여기 관심 밖 */ }
                Assert.DoesNotContain(fake.Calls, MovesStage);
            }
        }

        // 자동 인쇄에서 Y 이동 단계의 자리
        [Fact]
        public void AutoPrint_YMoveStepPositions()
        {
            // 번호는 참고용이다(구성이 바뀌면 바뀐다) — 확인하려는 것은 <b>순서</b>다:
            // 정렬 자리 → 마크2 → 마크1 복귀 → 마크2 재확인 → 인쇄 시작 위치.
            GlassAlignServices.Current = new FakeAlign { IsEnabled = true };
            try
            {
                var names = AutoPrintSequence.Build(null!, null!, 1, 0, true)
                    .Select(s => s.Name).ToList();

                var order = new[]
                {
                    "Step_GlassAlign_Mark1Move",
                    "Step_GlassAlign_Mark2Move",
                    "Step_GlassAlign_Mark1Return",
                    "Step_GlassAlign_Mark2Recheck",
                    "Step_AutoPrint_MoveStart",
                };

                var idx = order.Select(n => names.IndexOf(n)).ToList();
                Assert.DoesNotContain(-1, idx);
                Assert.Equal(idx.OrderBy(i => i), idx);   // 적힌 순서 그대로여야 한다
            }
            finally { GlassAlignServices.Current = null; }
        }

        // 대시보드 기본 스텝번호는 정렬 미사용 구성과 같다
        [Fact]
        public void DashboardDefaultStepNumbers_MatchAlignDisabled()
        {
            // 화면은 스텝 이름으로 번호를 찾지만, 못 찾으면 코드에 적힌 기본값으로 떨어진다.
            // 그 기본값이 실제 구성과 어긋나면 애니메이션이 조용히 멈춘다 — 실제로 그랬다.
            string view = File.ReadAllText(FindUp(@"IJPSystem.Platform.HMI\Views\Main\MainDashboardView.xaml.cs"));

            int Fallback(string field)
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    view, @"private int " + field + @"\s*=\s*(\d+)\s*;");
                Assert.True(m.Success, $"{field} 기본값을 못 찾았다");
                return int.Parse(m.Groups[1].Value);
            }

            GlassAlignServices.Current = new FakeAlign { IsEnabled = false };
            try
            {
                var steps = AutoPrintSequence.Build(null!, null!, 1, 0, true);
                int Number(string name) => steps.Single(s => s.Name == name).Number;

                Assert.Equal(Number("Step_AutoPrint_MoveStart"),          Fallback("_moveStartStepNo"));
                Assert.Equal(Number("Step_AutoPrint_HeadDown"),           Fallback("_headDownStepNo"));
                Assert.Equal(Number("Step_Print_Scan"),              Fallback("_printScanStepNo"));
                Assert.Equal(Number("Step_AutoPrint_HeadUpAndMoveReady"), Fallback("_headUpStepNo"));
            }
            finally { GlassAlignServices.Current = null; }
        }
        // ── 시퀀스 목록 ──────────────────────────────────────────────────

        // 시퀀스 목록에 올라가 있다
        [Fact]
        public void RegisteredInSequenceList()
        {
            var def = SequenceRegistry.GetAll().SingleOrDefault(d => d.Id == "GLASS_ALIGN");

            Assert.NotNull(def);
            Assert.Equal("Seq_GlassAlign_Name", def!.NameKey);
            Assert.NotEmpty(def.BuildSteps(null!, null!));
        }

        // 모든 단계 이름이 번역 파일에 있다
        [Fact]
        public void AllStepNames_InTranslationFiles()
        {
            // 키가 빠지면 화면에 키 이름이 그대로 뜬다.
            string ko = File.ReadAllText(FindUp(@"IJPSystem.Platform.HMI\Common\Resources\Languages\ko-KR.xaml"));

            foreach (var s in Steps(new FakeAlign()))
                Assert.Contains($"x:Key=\"{s.Name}\"", ko);

            Assert.Contains("x:Key=\"Seq_GlassAlign_Name\"", ko);
            Assert.Contains("x:Key=\"Seq_GlassAlign_Desc\"", ko);
        }

        private static string FindUp(string relative)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                string p = Path.Combine(d.FullName, relative);
                if (File.Exists(p)) return p;
            }
            throw new FileNotFoundException(relative);
        }
    }

    /// <summary>µm/px 교정값 보관 — 없으면 정렬이 아무것도 움직이면 안 된다.</summary>
    public class AlignCalibrationStoreTests : IDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), "ijp_align_cal_" + Guid.NewGuid().ToString("N") + ".json");

        public void Dispose() { try { File.Delete(_path); } catch { } }

        private static PixelToStage Cam1125() =>
            PixelToStage.FromMoves(10.0, 10000.0 / 1.125, 0, 10.0, 0, 10000.0 / 1.125)!;

        // 저장한 것을 그대로 읽는다
        [Fact]
        public void Saved_ReadsBackUnchanged()
        {
            var k = Cam1125();
            AlignCalibrationStore.Save(
                AlignCalibration.From(k, 10, 10, new DateTime(2026, 8, 25, 17, 0, 0)), _path);

            var back = AlignCalibrationStore.Load(_path)!;

            Assert.Equal(1.125, back.ToMatrix().MicronPerPxX, 6);
            Assert.Equal(1.125, back.ToMatrix().MicronPerPxY, 6);
            Assert.Equal(new DateTime(2026, 8, 25, 17, 0, 0), back.MeasuredAt);
            Assert.Contains("µm/px", back.Note);
        }

        // 파일이 없으면 교정 전이다
        [Fact]
        public void MissingFile_Uncalibrated()
        {
            // null 이어야 정렬이 "교정 없음"으로 막힌다. 빈 값을 돌려주면 0 배율로 계산해 버린다.
            Assert.Null(AlignCalibrationStore.Load(_path));
        }

        // 깨진 파일도 교정 전으로 본다
        [Fact]
        public void BrokenFile_Uncalibrated()
        {
            File.WriteAllText(_path, "{ 이건 json 이 아니다");

            Assert.Null(AlignCalibrationStore.Load(_path));
        }

        // 값이 0이면 교정 전으로 본다
        [Fact]
        public void ZeroValues_Uncalibrated()
        {
            File.WriteAllText(_path, "{\"Kxu\":0,\"Kxv\":0,\"Kyu\":0,\"Kyv\":0}");

            Assert.Null(AlignCalibrationStore.Load(_path));
        }

        // 임시파일을 남기지 않는다
        [Fact]
        public void Save_LeavesNoTempFile()
        {
            AlignCalibrationStore.Save(AlignCalibration.From(Cam1125(), 10, 10, DateTime.Now), _path);

            Assert.False(File.Exists(_path + ".tmp"));
        }
    }
}
