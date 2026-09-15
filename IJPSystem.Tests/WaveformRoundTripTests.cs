using IJPSystem.Platform.Infrastructure.Print.Waveform;
using System;
using System.IO;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 파형 저장 → 다시 읽기. 쓰는 쪽(EpsonWaveformWriter)과 읽는 쪽(WaveformParser·WaveformDocumentBuilder)이
    /// 예전에는 다른 프로젝트에 있어(읽기는 HMI) 둘을 맞대 볼 수 없었다. 저장한 파형을 다시 열었을 때
    /// 값이 달라지면, 화면에서 본 파형과 헤드가 쏘는 파형이 조용히 갈라진다.
    /// </summary>
    public class WaveformRoundTripTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "IJP_WaveRT_" + Guid.NewGuid().ToString("N"));

        public WaveformRoundTripTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private EpsonWaveformDocument SaveAndReload(EpsonWaveformDocument doc)
        {
            string basePath = Path.Combine(_dir, "wave");
            EpsonWaveformWriter.Save(doc, basePath);

            var comA = WaveformParser.Parse(basePath + ".ComA");
            var comB = File.Exists(basePath + ".ComB") ? WaveformParser.Parse(basePath + ".ComB") : null;
            return WaveformDocumentBuilder.Build(comA, comB, "wave");
        }

        // 저장한 세그먼트를 그대로 다시 읽는다
        [Fact]
        public void SavedSegments_ReadBackUnchanged()
        {
            var doc = EpsonWaveformDocument.CreateDefault(vst: 24.0, pulseCount: 2);
            doc.ComA.Pulses[1].Segments[1].HoldVoltage = 7.5;
            doc.ComA.Pulses[1].Segments[1].HoldTimeUs  = 1.5;

            var back = SaveAndReload(doc);   // Save 가 doc 을 먼저 풀어 두므로 비교 기준도 풀린 값이다

            Assert.Equal(doc.Vst, back.Vst, 6);
            Assert.Equal(doc.ComA.Pulses.Count, back.ComA.Pulses.Count);
            for (int p = 0; p < doc.ComA.Pulses.Count; p++)
            {
                var a = doc.ComA.Pulses[p].Segments;
                var b = back.ComA.Pulses[p].Segments;
                Assert.Equal(a.Count, b.Count);
                for (int s = 0; s < a.Count; s++)
                {
                    Assert.Equal(a[s].HoldVoltage, b[s].HoldVoltage, 3);
                    Assert.Equal(a[s].HoldTimeUs,  b[s].HoldTimeUs,  3);
                    Assert.Equal(a[s].Slew,        b[s].Slew,        3);
                }
            }
        }

        // 헤드 종류와 온도 보상 마스크가 따라온다
        [Fact]
        public void HeadTypeAndTempCompMask_RoundTrip()
        {
            var doc = EpsonWaveformDocument.CreateDefault(vst: 24.0, pulseCount: 1);
            doc.HeadType = "EPSON_S3200";
            doc.ComA.Pulses[0].TempCompMask = 0b101;

            var back = SaveAndReload(doc);

            Assert.Equal("EPSON_S3200", back.HeadType);
            Assert.Equal(0b101, back.ComA.Pulses[0].TempCompMask);
        }

        // 그레이 레벨 배정이 따라온다
        [Fact]
        public void GrayLevelAssignment_RoundTrips()
        {
            var doc = EpsonWaveformDocument.CreateDefault(vst: 24.0, pulseCount: 2);
            doc.GreyLevels[3, 1] = GreyLevelAssign.ComA;
            doc.GreyLevels[2, 0] = GreyLevelAssign.ComB;

            var back = SaveAndReload(doc);

            for (int g = 0; g < GreyLevelMatrix.Levels; g++)
                for (int p = 0; p < 2; p++)
                    Assert.True(doc.GreyLevels[g, p] == back.GreyLevels[g, p], $"GL{g} 펄스{p}: {doc.GreyLevels[g, p]} → {back.GreyLevels[g, p]}");
        }
    }
}
