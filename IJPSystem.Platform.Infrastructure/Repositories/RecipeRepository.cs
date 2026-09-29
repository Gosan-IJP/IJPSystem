using Dapper;
using IJPSystem.Platform.Common.Utilities;
using IJPSystem.Platform.Domain.Models.Motion;
using IJPSystem.Platform.Infrastructure.Config;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace IJPSystem.Platform.Infrastructure.Repositories
{
    /// <summary>티칭 포인트 한 칸 — 포인트 × 축.</summary>
    public sealed record RecipePoint(string PointName, string AxisName, double PosValue, bool IsUsed);

    /// <summary>축 하나의 모션 프로파일(Move/Jog/Printing).</summary>
    public sealed record RecipeMotor(string AxisNo, MotionDetailConfig Config);

    /// <summary>
    /// <c>Recipes</c> 한 줄의 인쇄 조건·글라스·헤드 사양.
    ///
    /// <para><b>모두 null 을 허용한다</b> — DB 에 값이 없다(옛 레시피)는 사실을 그대로 넘긴다.
    /// 무엇으로 채울지는 읽는 쪽이 정한다: 화면은 장비 설정에 남은 헤드 값으로 채우고,
    /// 시퀀스 스냅샷은 안전한 기본(Dry Run 등)으로 채운다. 여기서 0 으로 메우면 그 구분이 사라진다.</para>
    /// </summary>
    public sealed class RecipeHeader
    {
        public int?    PurgeTime         { get; set; }
        public int?    Swath             { get; set; }
        public double? HeadLength        { get; set; }
        public int?    PrintDirection    { get; set; }
        public int?    AutoAlign         { get; set; }
        public int?    RunMode           { get; set; }

        public double? GlassWidthMm      { get; set; }
        public double? GlassHeightMm     { get; set; }
        public double? GlassThicknessMm  { get; set; }
        public double? GlassOriginXMm    { get; set; }
        public double? GlassOriginYMm    { get; set; }
        public double? FiducialPitchXMm  { get; set; }
        public double? FiducialPitchYMm  { get; set; }
        public double? PatternMinScore   { get; set; }
        public double? AlignToleranceDeg { get; set; }
        public double? AlignToleranceXUm { get; set; }
        public double? AlignToleranceYUm { get; set; }

        public string? HeadName          { get; set; }
        public string? HeadType          { get; set; }
        public string? MeteorConfigPath  { get; set; }
        public string? HeadChipSeam      { get; set; }
        public string? HeadScanStaggerBy { get; set; }
        public double? HeadWidthMm       { get; set; }
        public double? NozzlePitchUm     { get; set; }
        public int?    NozzleRows        { get; set; }
        public double? NozzleRowPitchUm  { get; set; }
        public int?    HeadChipCount     { get; set; }
        public int?    HeadNozzlesPerRow { get; set; }
        public string? HeadWaveform      { get; set; }
        public int?    NozzleCount       { get; set; }
    }

    /// <summary>
    /// 레시피 DB(<c>RecipeData.db</c>)의 <b>유일한 출입구</b>.
    ///
    /// <para><b>왜 한 곳에 모았나</b>(2026-09-13): 예전에는 레시피·티칭·글라스·레시피 비교 화면이
    /// 각자 SQL 을 들고 같은 표를 읽고 썼다. 칸 하나를 늘리면 여러 화면을 같이 고쳐야 했고,
    /// 화면 코드라 시험도 붙일 수 없었다. 스키마·마이그레이션·저장 규칙은 여기만 본다.</para>
    ///
    /// <para>레시피는 <b>이름</b>으로 가리킨다 — 화면이 이름으로 다룬다. 없는 이름을 쓰면
    /// 읽기는 빈 값을, 쓰기는 메서드마다 적힌 방식(false/null/예외)으로 알린다.</para>
    /// </summary>
    public sealed class RecipeRepository
    {
        public const string DefaultFileName = "RecipeData.db";

        /// <summary>
        /// 인쇄 원점 포인트 이름. <c>PointNames.PrintOrigin</c>(Application)과 같아야 한다 —
        /// 이 계층은 Application 을 참조할 수 없어 값을 따로 적고, 시험이 둘을 대조한다.
        /// </summary>
        public const string PrintOriginPointName = "PRINT ORIGIN";

        public string ConnectionString { get; }

        public RecipeRepository(string dbFilePath)
        {
            ConnectionString = $"Data Source={dbFilePath}";
        }

        /// <summary>Config 폴더의 레시피 DB.</summary>
        public static RecipeRepository CreateDefault()
            => new(PathUtils.GetConfigPath(DefaultFileName));

        private SqliteConnection Open()
        {
            var db = new SqliteConnection(ConnectionString);
            db.Open();
            return db;
        }

        // ── 스키마 ────────────────────────────────────────────────────────────

        /// <summary>
        /// 표를 만들고 옛 DB 를 올린다. 여러 번 불러도 안전하다.
        /// </summary>
        /// <returns>
        /// 복사 목록(<see cref="RecipeColumns.Copyable"/>)에 있는데 표에 없는 열. 비어 있어야 정상이다 —
        /// 있으면 마이그레이션 목록에 열을 빠뜨렸다는 뜻이고, 레시피 복사가 통째로 실패한다.
        /// </returns>
        public IReadOnlyList<string> EnsureSchema()
        {
            using var db = Open();
            db.Execute(@"
                CREATE TABLE IF NOT EXISTS Recipes (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT UNIQUE NOT NULL
                );

                CREATE TABLE IF NOT EXISTS RecipeDetails_Motor (
                    RecipeId INTEGER,
                    AxisNo TEXT,
                    MoveVel REAL, MoveAcc REAL, MoveDec REAL,
                    JogVel REAL, JogAcc REAL, JogDec REAL,
                    PrintVel REAL DEFAULT 0, PrintAcc REAL DEFAULT 0, PrintDec REAL DEFAULT 0,
                    FOREIGN KEY(RecipeId) REFERENCES Recipes(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS SystemSettings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT
                );

                CREATE TABLE IF NOT EXISTS RecipeChangeLogs (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    LogTime TEXT NOT NULL,
                    RecipeName TEXT NOT NULL,
                    ActionType TEXT NOT NULL,  -- SAVE, CREATE, DELETE, RENAME 등
                    Details TEXT,              -- 변경 상세 정보
                    User TEXT                  -- 변경 수행자
                );

                CREATE TABLE IF NOT EXISTS RecipeDetails_Position (
                    RecipeId INTEGER,
                    PointName TEXT,
                    AxisName TEXT,
                    PosValue REAL,
                    IsUsed INTEGER DEFAULT 1,
                    FOREIGN KEY(RecipeId) REFERENCES Recipes(Id) ON DELETE CASCADE,

                    UNIQUE(RecipeId, PointName, AxisName)
                );
                INSERT OR IGNORE INTO SystemSettings (Key, Value) VALUES ('ActiveRecipe', 'Default');");

            // 이미 있는 열을 다시 만들면 예외가 난다 — 그게 "이미 올라가 있다" 는 뜻이라 삼킨다.
            void TryExec(string sql, object? param = null)
            {
                try { db.Execute(sql, param); } catch { /* 이미 존재 */ }
            }

            // 기존 DB에 PRINT 컬럼이 없을 경우 추가
            foreach (var col in new[] { "PrintVel", "PrintAcc", "PrintDec" })
                TryExec($"ALTER TABLE RecipeDetails_Motor ADD COLUMN {col} REAL DEFAULT 0");

            // 기존 DB에 IsUsed 컬럼이 없을 경우 추가
            TryExec("ALTER TABLE RecipeDetails_Position ADD COLUMN IsUsed INTEGER DEFAULT 1");

            // AxisNo 이름 변경 (JSON에서 AxisNo가 바뀐 경우 DB 동기화)
            foreach (var (oldNo, newNo) in new[] { ("GY1", "Y") })
                TryExec("UPDATE RecipeDetails_Motor SET AxisNo=@newNo WHERE AxisNo=@oldNo", new { newNo, oldNo });

            // 웨이브폼 경로 — 2026-09-04 부터 아무도 읽지 않는다(옛 레시피 호환으로 열만 둔다).
            TryExec("ALTER TABLE Recipes ADD COLUMN WaveformBasePath TEXT");

            TryExec("ALTER TABLE Recipes ADD COLUMN SortOrder INTEGER");
            db.Execute("UPDATE Recipes SET SortOrder = Id WHERE SortOrder IS NULL");

            TryExec("ALTER TABLE Recipes ADD COLUMN PurgeTime INTEGER DEFAULT 0");

            // Swath(프린팅수) / HeadLength(head 길이 mm)
            TryExec("ALTER TABLE Recipes ADD COLUMN Swath INTEGER DEFAULT 1");
            TryExec("ALTER TABLE Recipes ADD COLUMN HeadLength REAL DEFAULT 0");

            // PrintDirection(0=단방향, 1=양방향). 기본 1 — 이 열이 없던 레시피의 현행 동작(양방향).
            TryExec("ALTER TABLE Recipes ADD COLUMN PrintDirection INTEGER DEFAULT 1");

            // AutoAlign(0=사용, 1=미사용). 기본 0 — 이 열이 없던 레시피의 현행 동작.
            TryExec("ALTER TABLE Recipes ADD COLUMN AutoAlign INTEGER DEFAULT 0");

            // RunMode(0=Dry Run, 1=Print Run).
            // ★기본 0(Dry Run) — 이 열이 없던 레시피의 현행 동작이 곧 드라이런이다
            //   (그때까지 오토런에 인쇄 동작 자체가 없었다). 기본을 Print Run 으로 두면
            //   업데이트만 했을 뿐인데 다음 운전에서 잉크가 나간다.
            TryExec("ALTER TABLE Recipes ADD COLUMN RunMode INTEGER DEFAULT 0");

            // 티칭 포인트 이름 변경: PRINT START → PRINT ORIGIN (2026-08-26).
            // ★ 옮기지 않으면 티칭값을 잃는다 — 화면은 PointNames.All 에 없는 행을
            //   걸러 내므로, 옛 PRINT START 행은 사라지고 0 짜리 PRINT ORIGIN 이
            //   새로 생긴다. 그 상태로 인쇄하면 원점 0 에서 시작한다.
            TryExec("UPDATE RecipeDetails_Position SET PointName = @to WHERE PointName = @from",
                    new { to = PrintOriginPointName, from = "PRINT START" });

            // 글라스 정보(2026-08-07)와 노즐 헤드 사양(2026-08-13). 기본 0 = 미입력.
            //
            // 헤드 사양이 레시피에 있는 이유: 장비 하나로 <b>여러 헤드를 갈아 쓰는</b> 운용이다 —
            // 장비 설정에만 두면 헤드를 바꿀 때마다 손으로 고쳐야 했고, 어느 레시피가 어떤 헤드로
            // 찍은 것인지 기록이 남지 않았다. 레시피 DB 를 못 보는 쪽(SpitService 등)을 위해
            // 활성 레시피의 헤드는 화면이 MachineSettings 로 비춰 준다.
            foreach (string col in new[]
            {
                "GlassWidthMm REAL DEFAULT 0",
                "GlassHeightMm REAL DEFAULT 0",
                "GlassThicknessMm REAL DEFAULT 0",
                "GlassOriginXMm REAL DEFAULT 0",     // 글라스 기준점 오프셋
                "GlassOriginYMm REAL DEFAULT 0",
                "FiducialPitchXMm REAL DEFAULT 0",   // 피듀셜 마크 간격 — 정렬 각도·거리 계산용
                "FiducialPitchYMm REAL DEFAULT 0",
                "PatternMinScore REAL DEFAULT 0.7",    // 정렬 패턴 합격 점수
                "AlignToleranceDeg REAL DEFAULT 0.01", // 정렬 허용 오차 — 이 안이면 보정하지 않는다
                "AlignToleranceXUm REAL DEFAULT 20",
                "AlignToleranceYUm REAL DEFAULT 20",

                "HeadName TEXT",                     // 헤드 이름 — 어느 헤드로 찍은 레시피인지

                // ── 헤드 종류와 그에 딸린 것들 (2026-09-29) ──────────────────
                // 장비 하나로 헤드를 갈아 쓰므로 이 넷은 장비가 아니라 <b>레시피</b>의 것이다.
                // 비어 있으면 종전 동작 — HeadType 이 없으면 칩 수로 배치를 판단하고,
                // MeteorConfigPath 가 없으면 AppConfig.json 값을 쓴다.
                "HeadType TEXT",                     // EPSON_S800 / EPSON_S3200 …
                "MeteorConfigPath TEXT",             // 이 헤드가 쓸 PCC 엔진 설정(.cfg)
                "HeadChipSeam TEXT",                 // 칩 겹침 처리 DropLater/Blend/Both
                "HeadScanStaggerBy TEXT",            // 칩 스태거 보상 EngineCompensates/Software

                "HeadWidthMm REAL DEFAULT 0",        // 헤드 폭(스캔 방향). 길이는 HeadLength
                "NozzlePitchUm REAL DEFAULT 0",
                "NozzleRows INTEGER DEFAULT 0",
                "NozzleRowPitchUm REAL DEFAULT 0",
                "HeadChipCount INTEGER DEFAULT 1",
                "HeadNozzlesPerRow INTEGER DEFAULT 0",
                "HeadWaveform TEXT",
                "NozzleCount INTEGER DEFAULT 0",
            })
                TryExec($"ALTER TABLE Recipes ADD COLUMN {col}");

            // 복사 목록에 있는 열이 실제 표에 다 있는지 — 없으면 복사 SQL 이 통째로 실패한다.
            try
            {
                var actual = db.Query<string>("SELECT name FROM pragma_table_info('Recipes')")
                               .ToHashSet(StringComparer.OrdinalIgnoreCase);
                return RecipeColumns.Copyable.Where(c => !actual.Contains(c)).ToList();
            }
            catch { return Array.Empty<string>(); }   // pragma 미지원 등 — 진단이라 실패해도 계속 돈다
        }

        // ── 목록·활성 레시피 ──────────────────────────────────────────────────

        /// <summary>화면 순서(SortOrder)대로.</summary>
        public List<string> ListNames()
        {
            using var db = Open();
            return db.Query<string>("SELECT Name FROM Recipes ORDER BY SortOrder, Id").ToList();
        }

        /// <summary>이름 순 — 레시피 비교 창의 선택 목록.</summary>
        public List<string> ListNamesByName()
        {
            using var db = Open();
            return db.Query<string>("SELECT Name FROM Recipes ORDER BY Name").ToList();
        }

        public string? GetActiveName()
        {
            using var db = Open();
            return db.QueryFirstOrDefault<string>("SELECT Value FROM SystemSettings WHERE Key = 'ActiveRecipe'");
        }

        public void SetActiveName(string name)
        {
            using var db = Open();
            db.Execute("INSERT OR REPLACE INTO SystemSettings (Key, Value) VALUES ('ActiveRecipe', @name)", new { name });
        }

        // ── 읽기 ──────────────────────────────────────────────────────────────

        /// <summary>인쇄 조건·글라스·헤드 사양. 레시피가 없으면 null.</summary>
        public RecipeHeader? GetHeader(string name)
        {
            using var db = Open();
            if (db.QueryFirstOrDefault("SELECT * FROM Recipes WHERE Name=@name", new { name })
                is not IDictionary<string, object> r)
                return null;

            return new RecipeHeader
            {
                PurgeTime         = Int(r, "PurgeTime"),
                Swath             = Int(r, "Swath"),
                HeadLength        = Dbl(r, "HeadLength"),
                PrintDirection    = Int(r, "PrintDirection"),
                AutoAlign         = Int(r, "AutoAlign"),
                RunMode           = Int(r, "RunMode"),

                GlassWidthMm      = Dbl(r, "GlassWidthMm"),
                GlassHeightMm     = Dbl(r, "GlassHeightMm"),
                GlassThicknessMm  = Dbl(r, "GlassThicknessMm"),
                GlassOriginXMm    = Dbl(r, "GlassOriginXMm"),
                GlassOriginYMm    = Dbl(r, "GlassOriginYMm"),
                FiducialPitchXMm  = Dbl(r, "FiducialPitchXMm"),
                FiducialPitchYMm  = Dbl(r, "FiducialPitchYMm"),
                PatternMinScore   = Dbl(r, "PatternMinScore"),
                AlignToleranceDeg = Dbl(r, "AlignToleranceDeg"),
                AlignToleranceXUm = Dbl(r, "AlignToleranceXUm"),
                AlignToleranceYUm = Dbl(r, "AlignToleranceYUm"),

                HeadName          = Str(r, "HeadName"),
                HeadType          = Str(r, "HeadType"),
                MeteorConfigPath  = Str(r, "MeteorConfigPath"),
                HeadChipSeam      = Str(r, "HeadChipSeam"),
                HeadScanStaggerBy = Str(r, "HeadScanStaggerBy"),
                HeadWidthMm       = Dbl(r, "HeadWidthMm"),
                NozzlePitchUm     = Dbl(r, "NozzlePitchUm"),
                NozzleRows        = Int(r, "NozzleRows"),
                NozzleRowPitchUm  = Dbl(r, "NozzleRowPitchUm"),
                HeadChipCount     = Int(r, "HeadChipCount"),
                HeadNozzlesPerRow = Int(r, "HeadNozzlesPerRow"),
                HeadWaveform      = Str(r, "HeadWaveform"),
                NozzleCount       = Int(r, "NozzleCount"),
            };
        }

        /// <summary>축별 모션 프로파일. 값이 비어 있는 칸은 0.</summary>
        public List<RecipeMotor> GetMotors(string name)
        {
            using var db = Open();
            var list = new List<RecipeMotor>();
            foreach (var row in db.Query(@"
                SELECT d.* FROM RecipeDetails_Motor d
                JOIN Recipes r ON d.RecipeId = r.Id
                WHERE r.Name = @name", new { name }))
            {
                if (row is not IDictionary<string, object> d) continue;
                double V(string col) => Dbl(d, col) ?? 0;
                list.Add(new RecipeMotor(Str(d, "AxisNo") ?? "", new MotionDetailConfig
                {
                    Move     = new Profile { Velocity = V("MoveVel"),  Acceleration = V("MoveAcc"),  Deceleration = V("MoveDec") },
                    Jog      = new Profile { Velocity = V("JogVel"),   Acceleration = V("JogAcc"),   Deceleration = V("JogDec") },
                    Printing = new Profile { Velocity = V("PrintVel"), Acceleration = V("PrintAcc"), Deceleration = V("PrintDec") },
                }));
            }
            return list;
        }

        /// <summary>티칭 포인트 칸 전부. <paramref name="usedOnly"/> 면 사용(IsUsed=1) 축만.</summary>
        public List<RecipePoint> GetPoints(string name, bool usedOnly = false)
        {
            using var db = Open();
            string sql = @"
                SELECT p.PointName, p.AxisName, p.PosValue, p.IsUsed FROM RecipeDetails_Position p
                JOIN Recipes r ON p.RecipeId = r.Id
                WHERE r.Name = @name" + (usedOnly ? " AND p.IsUsed = 1" : "");

            var list = new List<RecipePoint>();
            foreach (var row in db.Query(sql, new { name }))
            {
                if (row is not IDictionary<string, object> p) continue;
                list.Add(new RecipePoint(
                    Str(p, "PointName") ?? "",
                    Str(p, "AxisName") ?? "",
                    Dbl(p, "PosValue") ?? 0,
                    (Int(p, "IsUsed") ?? 1) != 0));   // 비어 있으면 사용 — 열의 기본값과 같다
            }
            return list;
        }

        // ── 쓰기 ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 레시피 화면의 [저장]. 모션·조건·사양을 쓰고, 앞뒤를 견준 변경 목록을 이력(RecipeChangeLogs)에
        /// 남긴다 — 모두 한 트랜잭션이라 실패하면 아무것도 바뀌지 않는다.
        /// </summary>
        /// <param name="points">null 이면 티칭 포인트는 건드리지 않는다.</param>
        /// <param name="user">이력에 적을 수행자. 비어 있으면 "Unknown".</param>
        /// <returns>바뀐 칸 목록(<see cref="RecipeChangeSet.Diff"/> 형식).</returns>
        /// <exception cref="InvalidOperationException">레시피가 없을 때.</exception>
        public List<string> Save(string name, RecipeHeader h, IEnumerable<RecipeMotor> motors,
                                 IEnumerable<RecipePoint>? points, string? user)
        {
            using var db = Open();
            using var trans = db.BeginTransaction();

            int recipeId = db.QuerySingle<int>("SELECT Id FROM Recipes WHERE Name = @name", new { name }, trans);

            // 쓰기 전 값 — 쓴 뒤 다시 읽어 견준다(무엇이 바뀌었나를 로그·이력에 남기려고).
            var before = RecipeChangeSet.Read(db, trans, recipeId);

            // DELETE + INSERT: AxisNo가 JSON 설정에서 변경되어도 항상 최신 상태로 저장
            db.Execute("DELETE FROM RecipeDetails_Motor WHERE RecipeId=@recipeId", new { recipeId }, trans);
            InsertMotors(db, trans, recipeId, motors);

            db.Execute(@"UPDATE Recipes SET
                             PurgeTime=@PurgeTime, Swath=@Swath, HeadLength=@HeadLength, PrintDirection=@PrintDirection, AutoAlign=@AutoAlign, RunMode=@RunMode,
                             GlassWidthMm=@GlassWidthMm, GlassHeightMm=@GlassHeightMm, GlassThicknessMm=@GlassThicknessMm,
                             GlassOriginXMm=@GlassOriginXMm, GlassOriginYMm=@GlassOriginYMm, FiducialPitchXMm=@FiducialPitchXMm, FiducialPitchYMm=@FiducialPitchYMm,
                             PatternMinScore=@PatternMinScore, AlignToleranceDeg=@AlignToleranceDeg, AlignToleranceXUm=@AlignToleranceXUm, AlignToleranceYUm=@AlignToleranceYUm,
                             HeadName=@HeadName, HeadWidthMm=@HeadWidthMm, NozzlePitchUm=@NozzlePitchUm, NozzleRows=@NozzleRows,
                             NozzleRowPitchUm=@NozzleRowPitchUm, HeadChipCount=@HeadChipCount,
                             HeadNozzlesPerRow=@HeadNozzlesPerRow, HeadWaveform=@HeadWaveform, NozzleCount=@NozzleCount,
                             HeadType=@HeadType, MeteorConfigPath=@MeteorConfigPath,
                             HeadChipSeam=@HeadChipSeam, HeadScanStaggerBy=@HeadScanStaggerBy
                         WHERE Id=@RecipeId",
                new
                {
                    h.PurgeTime, h.Swath, h.HeadLength, h.PrintDirection, h.AutoAlign, h.RunMode,
                    h.GlassWidthMm, h.GlassHeightMm, h.GlassThicknessMm,
                    h.GlassOriginXMm, h.GlassOriginYMm, h.FiducialPitchXMm, h.FiducialPitchYMm,
                    h.PatternMinScore, h.AlignToleranceDeg, h.AlignToleranceXUm, h.AlignToleranceYUm,
                    h.HeadName, h.HeadWidthMm, h.NozzlePitchUm, h.NozzleRows,
                    h.NozzleRowPitchUm, h.HeadChipCount,
                    h.HeadNozzlesPerRow, h.HeadWaveform, h.NozzleCount,
                    h.HeadType, h.MeteorConfigPath, h.HeadChipSeam, h.HeadScanStaggerBy,
                    RecipeId = recipeId,
                }, trans);

            if (points != null)
            {
                db.Execute("DELETE FROM RecipeDetails_Position WHERE RecipeId=@recipeId", new { recipeId }, trans);
                InsertPoints(db, trans, recipeId, points);
            }

            // 쓴 뒤 값과 견준다 — 같은 트랜잭션 안이라 아직 커밋 전 값이 읽힌다.
            var changes = RecipeChangeSet.Diff(before, RecipeChangeSet.Read(db, trans, recipeId));

            db.Execute(@"INSERT INTO RecipeChangeLogs (LogTime, RecipeName, ActionType, Details, User)
                         VALUES (@time, @name, 'SAVE', @details, @user)",
                new
                {
                    time    = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    name,
                    details = changes.Count == 0 ? "변경 없음" : string.Join(" · ", changes),
                    user    = string.IsNullOrEmpty(user) ? "Unknown" : user,
                }, trans);

            trans.Commit();
            return changes;
        }

        /// <summary>
        /// 티칭 포인트를 통째로 바꾼다(티칭 화면의 저장 — 지우고 다시 쓴다). 레시피가 없으면 false.
        /// </summary>
        public bool ReplacePoints(string name, IEnumerable<RecipePoint> points)
        {
            using var db = Open();
            int recipeId = GetId(db, null, name);
            if (recipeId == 0) return false;

            using var trans = db.BeginTransaction();
            db.Execute("DELETE FROM RecipeDetails_Position WHERE RecipeId = @recipeId", new { recipeId }, trans);
            InsertPoints(db, trans, recipeId, points);
            trans.Commit();
            return true;
        }

        /// <summary>
        /// 포인트 하나의 <b>준 축만</b> 고친다 — 나머지 축과 사용 여부는 그대로 둔다.
        /// </summary>
        /// <param name="insertMissing">
        /// 행이 없는 축을 새로 만들지(사용=1). false 면 있는 행만 고친다 — 포인트가 아직 없으면
        /// 0 이 돌아와 "티칭에서 먼저 만드세요" 를 알릴 수 있다.
        /// </param>
        /// <returns>고친(또는 만든) 축 수. 레시피가 없으면 null.</returns>
        public int? UpdatePointAxes(string name, string pointName,
                                    IReadOnlyDictionary<string, double> axes, bool insertMissing)
        {
            using var db = Open();
            int recipeId = GetId(db, null, name);
            if (recipeId == 0) return null;

            using var trans = db.BeginTransaction();
            int changed = 0;
            foreach (var (axis, value) in axes)
            {
                int n = db.Execute(
                    @"UPDATE RecipeDetails_Position SET PosValue=@value
                      WHERE RecipeId=@recipeId AND PointName=@pointName AND AxisName=@axis",
                    new { value, recipeId, pointName, axis }, trans);

                // 행이 없을 수도 있다(축을 나중에 늘린 레시피) — 원하면 만들어 준다.
                if (n == 0 && insertMissing)
                    n = db.Execute(
                        @"INSERT INTO RecipeDetails_Position (RecipeId, PointName, AxisName, PosValue, IsUsed)
                          VALUES (@recipeId, @pointName, @axis, @value, 1)",
                        new { recipeId, pointName, axis, value }, trans);

                changed += n;
            }
            trans.Commit();
            return changed;
        }

        /// <summary>새 레시피 — 맨 뒤 순서로, 축별 모션 프로파일만 넣는다.</summary>
        public void Create(string name, IEnumerable<RecipeMotor> motors)
        {
            using var db = Open();
            using var trans = db.BeginTransaction();

            int id = InsertRecipeRow(db, trans, name);
            InsertMotors(db, trans, id, motors);

            trans.Commit();
        }

        /// <summary>
        /// 원본의 모션·조건·사양·티칭을 새 이름으로 복사한다.
        ///
        /// <para>★ Recipes 에 열을 새로 만들면 <see cref="RecipeColumns"/> 에도 넣을 것 — 빠뜨리면
        /// 복사본이 그 항목만 비어 있는데 화면은 멀쩡히 열려 한참 뒤 발견된다(2026-08-13).</para>
        /// </summary>
        public void Copy(string sourceName, string newName)
        {
            using var db = Open();
            using var trans = db.BeginTransaction();

            int newId = InsertRecipeRow(db, trans, newName);

            db.Execute(@"
                INSERT INTO RecipeDetails_Motor (RecipeId, AxisNo, MoveVel, MoveAcc, MoveDec, JogVel, JogAcc, JogDec, PrintVel, PrintAcc, PrintDec)
                SELECT @newId, AxisNo, MoveVel, MoveAcc, MoveDec, JogVel, JogAcc, JogDec, PrintVel, PrintAcc, PrintDec
                FROM RecipeDetails_Motor
                WHERE RecipeId = (SELECT Id FROM Recipes WHERE Name = @oldName)",
                new { newId, oldName = sourceName }, trans);

            db.Execute(
                $"UPDATE Recipes SET\n{RecipeColumns.BuildCopySetClause()}\nWHERE Id=@newId",
                new { oldName = sourceName, newId }, trans);

            db.Execute(@"
                INSERT INTO RecipeDetails_Position (RecipeId, PointName, AxisName, PosValue, IsUsed)
                SELECT @newId, PointName, AxisName, PosValue, IsUsed
                FROM RecipeDetails_Position
                WHERE RecipeId = (SELECT Id FROM Recipes WHERE Name = @oldName)",
                new { newId, oldName = sourceName }, trans);

            trans.Commit();
        }

        /// <summary>이름을 바꾼다. 활성 레시피 이름이 <paramref name="oldName"/> 이면 그것도 같이 바꾼다.</summary>
        public void Rename(string oldName, string newName)
        {
            using var db = Open();
            using var trans = db.BeginTransaction();

            db.Execute("UPDATE Recipes SET Name = @newName WHERE Name = @oldName", new { newName, oldName }, trans);
            db.Execute("UPDATE SystemSettings SET Value = @newName WHERE Key = 'ActiveRecipe' AND Value = @oldName",
                       new { newName, oldName }, trans);

            trans.Commit();
        }

        /// <summary>
        /// 레시피 행을 지운다.
        ///
        /// <para>※ 딸린 모션·티칭 행은 남는다 — 외래키 CASCADE 가 적혀 있지만 SQLite 는
        /// <c>PRAGMA foreign_keys</c> 를 켜야 동작하는데 켜 본 적이 없다. 예전 동작 그대로 둔다
        /// (남은 행은 이름으로 찾을 수 없어 읽히지 않는다).</para>
        /// </summary>
        public void Delete(string name)
        {
            using var db = Open();
            db.Execute("DELETE FROM Recipes WHERE Name = @name", new { name });
        }

        /// <summary>목록에서 두 레시피의 자리를 맞바꾼다.</summary>
        public void SwapOrder(string nameA, string nameB)
        {
            using var db = Open();
            using var trans = db.BeginTransaction();

            int OrderOf(string n) =>
                db.QuerySingle<int>("SELECT SortOrder FROM Recipes WHERE Name=@n", new { n }, trans);

            int orderA = OrderOf(nameA);
            int orderB = OrderOf(nameB);

            // 순서값이 같으면 맞바꿔도 그대로다 — 전체를 10 간격으로 다시 매긴다.
            if (orderA == orderB)
            {
                var all = db.Query<string>("SELECT Name FROM Recipes ORDER BY SortOrder, Id", transaction: trans).ToList();
                for (int i = 0; i < all.Count; i++)
                    db.Execute("UPDATE Recipes SET SortOrder=@order WHERE Name=@name",
                               new { order = (i + 1) * 10, name = all[i] }, trans);
                orderA = OrderOf(nameA);
                orderB = OrderOf(nameB);
            }

            db.Execute("UPDATE Recipes SET SortOrder=@order WHERE Name=@name", new { order = orderB, name = nameA }, trans);
            db.Execute("UPDATE Recipes SET SortOrder=@order WHERE Name=@name", new { order = orderA, name = nameB }, trans);

            trans.Commit();
        }

        // ── 내부 ──────────────────────────────────────────────────────────────

        private static int GetId(SqliteConnection db, SqliteTransaction? trans, string name)
            => db.QueryFirstOrDefault<int>("SELECT Id FROM Recipes WHERE Name=@name", new { name }, trans);

        private static int InsertRecipeRow(SqliteConnection db, SqliteTransaction trans, string name)
        {
            int nextOrder = db.QuerySingleOrDefault<int?>("SELECT MAX(SortOrder) FROM Recipes", transaction: trans) ?? 0;
            return db.QuerySingle<int>(
                "INSERT INTO Recipes (Name, SortOrder) VALUES (@name, @order); SELECT last_insert_rowid();",
                new { name, order = nextOrder + 1 }, trans);
        }

        private static void InsertMotors(SqliteConnection db, SqliteTransaction trans, int recipeId, IEnumerable<RecipeMotor> motors)
        {
            foreach (var m in motors)
            {
                var c = m.Config;
                db.Execute(@"INSERT INTO RecipeDetails_Motor
                                 (RecipeId, AxisNo, MoveVel, MoveAcc, MoveDec, JogVel, JogAcc, JogDec, PrintVel, PrintAcc, PrintDec)
                             VALUES (@recipeId, @AxisNo, @vel, @acc, @dec, @jvel, @jacc, @jdec, @pvel, @pacc, @pdec)",
                    new
                    {
                        recipeId,
                        m.AxisNo,
                        vel  = c.Move.Velocity,     acc  = c.Move.Acceleration,     dec  = c.Move.Deceleration,
                        jvel = c.Jog.Velocity,      jacc = c.Jog.Acceleration,      jdec = c.Jog.Deceleration,
                        pvel = c.Printing.Velocity, pacc = c.Printing.Acceleration, pdec = c.Printing.Deceleration,
                    }, trans);
            }
        }

        private static void InsertPoints(SqliteConnection db, SqliteTransaction trans, int recipeId, IEnumerable<RecipePoint> points)
        {
            foreach (var p in points)
                db.Execute(
                    "INSERT INTO RecipeDetails_Position (RecipeId, PointName, AxisName, PosValue, IsUsed) VALUES (@recipeId, @pName, @aName, @val, @used)",
                    new { recipeId, pName = p.PointName, aName = p.AxisName, val = p.PosValue, used = p.IsUsed ? 1 : 0 }, trans);
        }

        private static object? Raw(IDictionary<string, object> row, string col)
            => row.TryGetValue(col, out var v) && v is not (null or DBNull) ? v : null;

        private static int? Int(IDictionary<string, object> row, string col)
            => Raw(row, col) is { } v ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : null;

        private static double? Dbl(IDictionary<string, object> row, string col)
            => Raw(row, col) is { } v ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;

        private static string? Str(IDictionary<string, object> row, string col)
            => Raw(row, col) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
    }
}
