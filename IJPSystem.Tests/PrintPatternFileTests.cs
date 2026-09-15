using System;
using System.IO;
using System.Linq;
using IJPSystem.Platform.Infrastructure.Print;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 토출 패턴 저장/복원.
    ///
    /// <para>
    /// RIP 결과는 인쇄 직전에 다시 만들 것이 아니라 <b>확인하고 재현할 수 있어야</b> 한다.
    /// 같은 DXF 를 두 번 변환해 다른 결과가 나오면 인쇄 사고의 원인을 찾을 수 없다.
    /// 여기서는 "저장한 것이 그대로 돌아온다"와 "깨진 파일은 조용히 넘어가지 않는다"를 고정한다.
    /// </para>
    /// </summary>
    public class PrintPatternFileTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ptn_{Guid.NewGuid():N}");

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }

        private static PrintPattern Sample(int steps = 5, int cols = 4)
        {
            var levels = new byte[steps, cols];
            for (int s = 0; s < steps; s++)
                for (int c = 0; c < cols; c++)
                    levels[s, c] = (byte)((s * cols + c) % 4);   // 0~3 단계

            var columns = Enumerable.Range(0, cols)
                .Select(i => new NozzlePosition(number: i + 1, head: 0, row: i % 2,
                                                indexInRow: i / 2, xUm: i * 42.35))
                .ToList();

            return new PrintPattern { Levels = levels, Columns = columns, ScanStepUm = 42.35 };
        }

        /// <summary>
        /// 스와스 수는 <b>생성 때만</b> 셀 수 있다 — 저장되는 WidthMm 은 노즐 X 범위라
        /// 원본이 얼마나 넓었는지는 파일에서 되찾을 수 없다. 그래서 메타에 실어 두는 것이고,
        /// 이 왕복이 깨지면 넓은 그림이 다시 조용히 잘린다.
        /// </summary>
        // 스와스 정보가 메타에 남는다
        [Fact]
        public void SwathInfo_StoredInMeta()
        {
            // 스와스 3개면 그림도 3장이다 — 폭마다 다른 그림이라 한 장으로는 못 찍는다.
            var images = new[] { Sample(), Sample(), Sample() };
            PrintPatternFile.Save(_dir, images, new PrintPatternFile.PatternMeta
            {
                DropLevels    = 4,
                SwathCount    = 3,
                SwathPitchUm  = 120184.0,
                SourceWidthMm = 355.0,
            });

            var (_, meta) = PrintPatternFile.Load(_dir);

            Assert.Equal(3, meta.SwathCount);
            Assert.Equal(1, meta.PassCount);
            Assert.Equal(120184.0, meta.SwathPitchUm, 3);
            Assert.Equal(355.0, meta.SourceWidthMm, 3);
        }

        /// <summary>스와스를 안 적은 옛 패턴은 1로 읽힌다 — 0이면 루프가 아예 안 돈다.</summary>
        // 스와스가 없는 옛 패턴은 1이다
        [Fact]
        public void LegacyPatternWithoutSwath_IsOne()
        {
            PrintPatternFile.Save(_dir, Sample(), new PrintPatternFile.PatternMeta { DropLevels = 2 });

            var (_, meta) = PrintPatternFile.Load(_dir);

            Assert.Equal(1, meta.SwathCount);
            Assert.Equal(0, meta.SwathPitchUm);
        }

        // 저장한 패턴이 그대로 돌아온다
        [Fact]
        public void SavedPattern_RoundTrips()
        {
            var p = Sample();
            PrintPatternFile.Save(_dir, p, new PrintPatternFile.PatternMeta { DropLevels = 4 });

            var (loaded, meta) = PrintPatternFile.Load(_dir);

            Assert.Equal(p.Steps,   loaded.Steps);
            Assert.Equal(p.Nozzles, loaded.Nozzles);
            Assert.Equal(p.ScanStepUm, loaded.ScanStepUm, 6);
            Assert.Equal(4, meta.DropLevels);

            for (int s = 0; s < p.Steps; s++)
                for (int c = 0; c < p.Nozzles; c++)
                    Assert.Equal(p.Levels[s, c], loaded.Levels[s, c]);
        }

        // 노즐 번호와 X 위치가 보존된다
        [Fact]
        public void NozzleNumbersAndX_Preserved()
        {
            // 이게 틀리면 패턴은 맞는데 엉뚱한 노즐이 쏜다 — 그림이 통째로 밀린다.
            var p = Sample();
            PrintPatternFile.Save(_dir, p, new PrintPatternFile.PatternMeta());

            var (loaded, _) = PrintPatternFile.Load(_dir);

            Assert.Equal(p.Columns.Select(c => c.Number), loaded.Columns.Select(c => c.Number));
            Assert.Equal(p.Columns.Select(c => c.Row),    loaded.Columns.Select(c => c.Row));
            for (int i = 0; i < p.Columns.Count; i++)
                Assert.Equal(p.Columns[i].XUm, loaded.Columns[i].XUm, 6);
        }

        // 버려진 노즐 번호가 메타에 남는다
        [Fact]
        public void DroppedNozzleNumbers_StoredInMeta()
        {
            // 조용히 빠지면 번호 기준(0/1 시작) 오류를 인쇄 결과를 보고서야 알게 된다.
            PrintPatternFile.Save(_dir, Sample(), new PrintPatternFile.PatternMeta
            {
                IgnoredNozzles = new[] { 801, 802 },
                SourceImage    = @"C:\out\BMP_260811.png",
            });

            var (_, meta) = PrintPatternFile.Load(_dir);

            Assert.Equal(new[] { 801, 802 }, meta.IgnoredNozzles);
            Assert.Equal(@"C:\out\BMP_260811.png", meta.SourceImage);
        }

        // 데이터 크기가 메타와 다르면 실패한다
        [Fact]
        public void DataSizeMismatch_Fails()
        {
            PrintPatternFile.Save(_dir, Sample(), new PrintPatternFile.PatternMeta());

            // 저장이 중간에 끊긴 상황 — 조용히 읽으면 패턴이 밀린 채로 인쇄된다.
            string data = Path.Combine(_dir, PrintPatternFile.DataFileName);
            var bytes = File.ReadAllBytes(data);
            File.WriteAllBytes(data, bytes.Take(bytes.Length - 3).ToArray());

            var ex = Assert.Throws<InvalidDataException>(() => PrintPatternFile.Load(_dir));
            Assert.Contains("크기", ex.Message);
        }

        // 폴더가 비어 있으면 실패한다
        [Fact]
        public void EmptyFolder_Fails()
        {
            Directory.CreateDirectory(_dir);
            Assert.Throws<FileNotFoundException>(() => PrintPatternFile.Load(_dir));
        }

        // 패스마다 본체 파일이 따로 남는다
        [Fact]
        public void EachPass_SeparateDataFile()
        {
            // Interval ½ = 헤드를 반 피치 옮겨 두 번 지나간다. 두 패스가 한 파일에 섞이면
            // 인쇄기는 어느 쪽을 언제 쏠지 알 수 없다.
            var p0 = Sample();
            var p1 = Sample();
            p1.Levels[0, 0] = 3;                     // 패스별로 다른 내용

            PrintPatternFile.Save(_dir, new[] { p0, p1 },
                new PrintPatternFile.PatternMeta { PassOffsetXUm = 63.525 });

            Assert.True(File.Exists(Path.Combine(_dir, PrintPatternFile.PassFileName(0))));
            Assert.True(File.Exists(Path.Combine(_dir, PrintPatternFile.PassFileName(1))));

            var (passes, meta) = PrintPatternFile.LoadAll(_dir);

            Assert.Equal(2, passes.Count);
            Assert.Equal(2, meta.PassCount);
            Assert.Equal(63.525, meta.PassOffsetXUm, 6);
            Assert.Equal(p0.Levels[0, 0], passes[0].Levels[0, 0]);
            Assert.Equal(3,               passes[1].Levels[0, 0]);
        }

        // 한 패스만 저장하면 예전 파일명 그대로다
        [Fact]
        public void SinglePass_KeepsLegacyFileName()
        {
            // pattern.bin 이 pattern.p0.bin 으로 바뀌면 이미 만들어 둔 패턴을 못 읽는다.
            PrintPatternFile.Save(_dir, Sample(), new PrintPatternFile.PatternMeta());

            Assert.True(File.Exists(Path.Combine(_dir, PrintPatternFile.DataFileName)));
            Assert.Equal(1, PrintPatternFile.Load(_dir).Meta.PassCount);
        }

        // 패스 크기가 서로 다르면 저장을 거부한다
        [Fact]
        public void PassSizeMismatch_SaveRejected()
        {
            // 헤드는 X 로만 옮겨 다닌다 — 노즐 구성이 달라졌다면 만든 쪽이 틀린 것이고,
            // 그대로 저장하면 메타(한 벌)와 본체(제각각)가 어긋난 폴더가 남는다.
            var ex = Assert.Throws<ArgumentException>(() => PrintPatternFile.Save(
                _dir, new[] { Sample(steps: 5), Sample(steps: 6) }, new PrintPatternFile.PatternMeta()));

            Assert.Contains("패턴 1", ex.Message);
        }

        // 패스 파일이 빠지면 실패한다
        [Fact]
        public void MissingPassFile_Fails()
        {
            PrintPatternFile.Save(_dir, new[] { Sample(), Sample() }, new PrintPatternFile.PatternMeta());
            File.Delete(Path.Combine(_dir, PrintPatternFile.PassFileName(1)));

            // 조용히 1패스로 읽으면 그림의 절반이 빠진 채 인쇄된다.
            Assert.Throws<FileNotFoundException>(() => PrintPatternFile.LoadAll(_dir));
        }

        // 파일 크기는 스텝곱하기노즐 바이트다
        [Fact]
        public void FileSize_IsStepsTimesNozzlesBytes()
        {
            var p = Sample(steps: 7, cols: 9);
            PrintPatternFile.Save(_dir, p, new PrintPatternFile.PatternMeta());

            var info = new FileInfo(Path.Combine(_dir, PrintPatternFile.DataFileName));
            Assert.Equal(7 * 9, info.Length);
        }
    }
}
