using Dapper;
using IJPSystem.Platform.Application.Sequences;
using IJPSystem.Platform.Domain.Models.Motion;
using IJPSystem.Platform.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace IJPSystem.Tests
{
    /// <summary>
    /// 레시피 DB 저장소. 레시피는 인쇄 좌표·속도·헤드 사양의 원본이라, 여기서 값이 새거나 섞이면
    /// 장비가 엉뚱한 자리·속도로 움직인다. 예전에는 화면 코드 안에 SQL 이 흩어져 있어 시험을
    /// 붙일 수 없었다 — 저장·복사·부분 수정·마이그레이션 규칙을 여기서 고정한다.
    /// </summary>
    public class RecipeRepositoryTests : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"ijp_recipe_{Guid.NewGuid():N}.db");
        private readonly RecipeRepository _repo;

        public RecipeRepositoryTests()
        {
            _repo = new RecipeRepository(_path);
            _repo.EnsureSchema();
        }

        public void Dispose()
        {
            try { SqliteConnection.ClearAllPools(); } catch { }
            try { File.Delete(_path); } catch { /* 임시파일 — 남아도 무해 */ }
        }

        private static RecipeMotor Motor(string axis, double moveVel, double printVel = 0) => new(axis, new MotionDetailConfig
        {
            Move     = new Profile { Velocity = moveVel, Acceleration = 100, Deceleration = 100 },
            Jog      = new Profile { Velocity = 10,      Acceleration = 50,  Deceleration = 50 },
            Printing = new Profile { Velocity = printVel, Acceleration = 200, Deceleration = 200 },
        });

        private static RecipeHeader Header(int swath = 3, string head = "S800") => new()
        {
            PurgeTime = 5, Swath = swath, HeadLength = 33.9, PrintDirection = 0, AutoAlign = 1, RunMode = 1,
            GlassWidthMm = 100, GlassHeightMm = 80, GlassThicknessMm = 0.7, GlassOriginXMm = 1, GlassOriginYMm = 2,
            FiducialPitchXMm = 90, FiducialPitchYMm = 70, PatternMinScore = 0.8,
            AlignToleranceDeg = 0.02, AlignToleranceXUm = 15, AlignToleranceYUm = 15,
            HeadName = head, HeadWidthMm = 12, NozzlePitchUm = 84.7, NozzleRows = 2, NozzleRowPitchUm = 42.35,
            HeadChipCount = 1, HeadNozzlesPerRow = 400, HeadWaveform = "Middle", NozzleCount = 800,
            HeadType = "EPSON_S800", MeteorConfigPath = "PccE/DefaultEpsonS800_PccE.cfg",
            HeadChipSeam = "DropLater", HeadScanStaggerBy = "EngineCompensates",
        };

        private SqliteConnection Db()
        {
            var db = new SqliteConnection(_repo.ConnectionString);
            db.Open();
            return db;
        }

        // 스키마는 여러 번 올려도 안전하고 복사 대상 열이 모두 있다
        [Fact]
        public void Schema_IdempotentAndHasAllCopyColumns()
        {
            Assert.Empty(_repo.EnsureSchema());
            Assert.Empty(_repo.EnsureSchema());
        }

        /// <summary>Infrastructure 는 Application 을 못 봐서 이름을 따로 적는다 — 둘이 갈라지면 원점 티칭값을 잃는다.</summary>
        // 인쇄 원점 이름이 PointNames 와 같다
        [Fact]
        public void PrintOriginName_MatchesPointNames()
            => Assert.Equal(PointNames.PrintOrigin, RecipeRepository.PrintOriginPointName);

        // 옛 PRINT START 포인트는 PRINT ORIGIN 으로 옮긴다
        [Fact]
        public void LegacyPrintStart_MigratedToPrintOrigin()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            using (var db = Db())
                db.Execute(@"INSERT INTO RecipeDetails_Position (RecipeId, PointName, AxisName, PosValue, IsUsed)
                             SELECT Id, 'PRINT START', 'X', 12.5, 1 FROM Recipes WHERE Name='A'");

            _repo.EnsureSchema();

            var p = Assert.Single(_repo.GetPoints("A"));
            Assert.Equal(PointNames.PrintOrigin, p.PointName);
            Assert.Equal(12.5, p.PosValue);
        }

        // 생성한 레시피는 맨 뒤에 붙고 모션값이 그대로 읽힌다
        [Fact]
        public void Create_AppendsLast_MotionValuesReadBack()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.Create("B", new[] { Motor("X", 200, printVel: 50), Motor("Y", 150) });

            Assert.Equal(new[] { "A", "B" }, _repo.ListNames());

            var motors = _repo.GetMotors("B").ToDictionary(m => m.AxisNo);
            Assert.Equal(200, motors["X"].Config.Move.Velocity);
            Assert.Equal(50,  motors["X"].Config.Printing.Velocity);
            Assert.Equal(150, motors["Y"].Config.Move.Velocity);
        }

        /// <summary>새로 만든 레시피는 헤드 사양이 비어 있다 — 화면이 장비 설정 값으로 채울 수 있게 null 로 넘겨야 한다.</summary>
        // 값이 없는 칸은 null 로 읽는다
        [Fact]
        public void EmptyCells_ReadAsNull()
        {
            _repo.Create("A", new[] { Motor("X", 100) });

            var h = _repo.GetHeader("A")!;
            Assert.Null(h.HeadName);
            Assert.Null(h.HeadWaveform);

            // 헤드 종류·cfg 도 비어 있어야 한다 — 비면 "칩 수로 판단 · AppConfig 의 cfg" 로
            // 떨어지는 것이 옛 레시피의 동작이다. 여기에 기본값을 넣으면 그 길이 막힌다.
            Assert.Null(h.HeadType);
            Assert.Null(h.MeteorConfigPath);
            Assert.Null(h.HeadChipSeam);
            Assert.Null(h.HeadScanStaggerBy);
            Assert.Equal(1, h.Swath);        // 열 기본값은 그대로 읽힌다
            Assert.Equal(0, h.RunMode);      // ★기본 Dry Run
            Assert.Null(_repo.GetHeader("없는레시피"));
        }

        // 저장하면 모든 값이 남고 변경 이력에 수행자와 목록이 적힌다
        [Fact]
        public void Save_PersistsAll_HistoryHasUserAndChanges()
        {
            _repo.Create("A", new[] { Motor("X", 100) });

            var changes = _repo.Save("A", Header(), new[] { Motor("X", 120) },
                new[] { new RecipePoint("READY", "X", 10, true), new RecipePoint("READY", "Z", 5, false) },
                "Engineer");

            var h = _repo.GetHeader("A")!;
            Assert.Equal(3, h.Swath);
            Assert.Equal(1, h.RunMode);
            Assert.Equal("S800", h.HeadName);
            Assert.Equal(84.7, h.NozzlePitchUm);
            Assert.Equal(400, h.HeadNozzlesPerRow);

            // 헤드 종류와 그에 딸린 것 — 이것이 안 남으면 레시피를 다시 열 때 헤드가 바뀐다.
            Assert.Equal("EPSON_S800", h.HeadType);
            Assert.Equal("PccE/DefaultEpsonS800_PccE.cfg", h.MeteorConfigPath);
            Assert.Equal("DropLater", h.HeadChipSeam);
            Assert.Equal("EngineCompensates", h.HeadScanStaggerBy);
            Assert.Equal(120, _repo.GetMotors("A").Single().Config.Move.Velocity);
            Assert.Contains(_repo.GetPoints("A"), p => p is { PointName: "READY", AxisName: "Z", IsUsed: false });

            Assert.Contains(changes, c => c.StartsWith("Motor[X].MoveVel 100→120"));
            Assert.Contains(changes, c => c.StartsWith("Swath 1→3"));

            using var db = Db();
            var log = db.QuerySingle<(string User, string Details)>(
                "SELECT User, Details FROM RecipeChangeLogs WHERE RecipeName='A'");
            Assert.Equal("Engineer", log.User);
            Assert.Contains("Swath 1→3", log.Details);
        }

        // 같은 값으로 다시 저장하면 변경 없음이다
        [Fact]
        public void SaveSameValues_NoChange()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            var points = new[] { new RecipePoint("READY", "X", 10, true) };
            _repo.Save("A", Header(), new[] { Motor("X", 100) }, points, "Engineer");

            var changes = _repo.Save("A", Header(), new[] { Motor("X", 100) }, points, "");

            Assert.Empty(changes);
            using var db = Db();
            var last = db.QuerySingle<(string User, string Details)>(
                "SELECT User, Details FROM RecipeChangeLogs ORDER BY Id DESC LIMIT 1");
            Assert.Equal("Unknown", last.User);
            Assert.Equal("변경 없음", last.Details);
        }

        // 포인트를 주지 않으면 티칭값은 그대로 둔다
        [Fact]
        public void NoPoints_KeepsTeachingValues()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.ReplacePoints("A", new[] { new RecipePoint("READY", "X", 10, true) });

            _repo.Save("A", Header(), new[] { Motor("X", 100) }, points: null, "Engineer");

            Assert.Equal(10, Assert.Single(_repo.GetPoints("A")).PosValue);
        }

        /// <summary>한 트랜잭션이다 — 실패하면 반만 쓴 레시피가 남으면 안 된다.</summary>
        // 없는 레시피 저장은 예외이고 아무것도 남기지 않는다
        [Fact]
        public void SaveMissingRecipe_ThrowsAndWritesNothing()
        {
            Assert.ThrowsAny<InvalidOperationException>(
                () => _repo.Save("없음", Header(), new[] { Motor("X", 1) }, null, "Engineer"));

            using var db = Db();
            Assert.Equal(0, db.ExecuteScalar<int>("SELECT COUNT(*) FROM RecipeChangeLogs"));
            Assert.Equal(0, db.ExecuteScalar<int>("SELECT COUNT(*) FROM RecipeDetails_Motor"));
        }

        // 복사본에는 모션 조건 사양 티칭이 모두 따라온다
        [Fact]
        public void Copy_IncludesMotionConditionsSpecsTeaching()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.Save("A", Header(swath: 7, head: "S3200"), new[] { Motor("X", 130) },
                       new[] { new RecipePoint("READY", "X", 10, false) }, "Engineer");

            _repo.Copy("A", "A_복사");

            Assert.Equal(new[] { "A", "A_복사" }, _repo.ListNames());
            var h = _repo.GetHeader("A_복사")!;
            Assert.Equal(7, h.Swath);
            Assert.Equal("S3200", h.HeadName);
            Assert.Equal(800, h.NozzleCount);
            Assert.Equal(130, _repo.GetMotors("A_복사").Single().Config.Move.Velocity);
            Assert.Equal(new RecipePoint("READY", "X", 10, false), Assert.Single(_repo.GetPoints("A_복사")));
        }

        // 부분 수정은 준 축만 고치고 나머지와 사용 여부는 둔다
        [Fact]
        public void PartialUpdate_ChangesOnlyGivenAxes()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.ReplacePoints("A", new[]
            {
                new RecipePoint("GLASS ALIGN", "X", 1, true),
                new RecipePoint("GLASS ALIGN", "Z", 3, false),
            });

            int? changed = _repo.UpdatePointAxes("A", "GLASS ALIGN",
                new Dictionary<string, double> { ["X"] = 11, ["Y"] = 22 }, insertMissing: false);

            Assert.Equal(1, changed);   // Y 행은 없어서 만들지 않았다
            var pts = _repo.GetPoints("A").ToDictionary(p => p.AxisName);
            Assert.Equal(11, pts["X"].PosValue);
            Assert.False(pts.ContainsKey("Y"));
            Assert.Equal(new RecipePoint("GLASS ALIGN", "Z", 3, false), pts["Z"]);
        }

        // 부분 수정에서 없는 축을 만들 수 있고 없는 레시피는 null 이다
        [Fact]
        public void PartialUpdate_CreatesMissingAxis_MissingRecipeReturnsNull()
        {
            _repo.Create("A", new[] { Motor("X", 100) });

            int? changed = _repo.UpdatePointAxes("A", PointNames.PrintOrigin,
                new Dictionary<string, double> { ["X"] = 5, ["Y"] = 6 }, insertMissing: true);

            Assert.Equal(2, changed);
            Assert.All(_repo.GetPoints("A"), p => Assert.True(p.IsUsed));
            Assert.Null(_repo.UpdatePointAxes("없음", PointNames.PrintOrigin,
                new Dictionary<string, double> { ["X"] = 1 }, insertMissing: true));
        }

        // 티칭 통째 저장은 없는 레시피면 false 다
        [Fact]
        public void SaveAllTeaching_MissingRecipe_ReturnsFalse()
            => Assert.False(_repo.ReplacePoints("없음", new[] { new RecipePoint("READY", "X", 1, true) }));

        // 활성 레시피 이름을 바꾸면 활성 설정도 따라간다
        [Fact]
        public void RenameActiveRecipe_ActiveSettingFollows()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.Create("B", new[] { Motor("X", 100) });
            _repo.SetActiveName("A");

            _repo.Rename("B", "B2");
            Assert.Equal("A", _repo.GetActiveName());

            _repo.Rename("A", "A2");
            Assert.Equal("A2", _repo.GetActiveName());
            Assert.Equal(new[] { "A2", "B2" }, _repo.ListNames());
        }

        /// <summary>순서값이 겹친 옛 DB 에서도 자리 바꾸기가 먹어야 한다.</summary>
        // 순서값이 같아도 자리를 맞바꾼다
        [Fact]
        public void Swap_WorksWithEqualOrderValues()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.Create("B", new[] { Motor("X", 100) });
            _repo.Create("C", new[] { Motor("X", 100) });
            using (var db = Db()) db.Execute("UPDATE Recipes SET SortOrder = 1");

            _repo.SwapOrder("B", "C");

            var names = _repo.ListNames();
            Assert.True(names.IndexOf("C") < names.IndexOf("B"));
        }

        // 삭제하면 목록에서 사라진다
        [Fact]
        public void Delete_RemovesFromList()
        {
            _repo.Create("A", new[] { Motor("X", 100) });
            _repo.Create("B", new[] { Motor("X", 100) });

            _repo.Delete("A");

            Assert.Equal(new[] { "B" }, _repo.ListNames());
            Assert.Empty(_repo.GetMotors("A"));
        }
    }
}
