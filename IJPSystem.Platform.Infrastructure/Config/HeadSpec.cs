using System;
using System.Collections.Generic;

namespace IJPSystem.Platform.Infrastructure.Config
{
    /// <summary>
    /// 프린트 헤드의 노즐 사양. 화면·파서·패턴 생성이 <b>모두 여기 하나</b>를 봐야 한다.
    ///
    /// <para>
    /// 예전에는 같은 값이 세 군데 따로 박혀 있었다 — AppConstants 는 128, DXF Rasterizer 는
    /// 400×2=800, 패턴 미리보기는 798. 노즐 선택 화면에서 129번 이상이 조용히 무시되는데
    /// 다른 화면은 800개를 그리고 있었다(2026-08-09). 값이 갈리면 어느 화면이 맞는지 알 수 없다.
    /// </para>
    /// <para>
    /// 값은 장비 설정(<see cref="MachineSettings"/>, MachineData.db)에서 읽고, 없으면 아래
    /// 기본값을 쓴다. 헤드가 바뀌면 레시피 화면의 [노즐 정보]에서 고치면 되고 코드는 그대로다.
    /// </para>
    /// </summary>
    public static class HeadSpec
    {
        // S800 기준 기본값 — 2열 × 400. 실제 헤드 사양이 확인되면 장비 설정에 넣어 덮는다.
        // (사용자 결정 2026-08-09: 우선 800 으로 두고 헤드 정보에 따라 바꿀 수 있게 한다)
        public const int DefaultCount = 800;
        public const int DefaultRows  = 2;

        /// <summary>노즐 번호 시작값. 화면·레시피·파서 모두 1번부터 센다(0번 없음).</summary>
        public const int FirstNozzle = 1;

        // 매번 DB 를 읽으면 화면 갱신마다 질의가 나간다 — 한 번 읽고 들고 있다가
        // 설정이 바뀌면 Reload 로 버린다.
        private static int? _count, _rows;

        /// <summary>헤드 전체 노즐 수.</summary>
        public static int Count => _count ??= ReadInt(MachineSettingsStore.Keys.NozzleCount, DefaultCount);

        /// <summary>노즐 열 수.</summary>
        public static int Rows => _rows ??= ReadInt(MachineSettingsStore.Keys.NozzleRows, DefaultRows);

        /// <summary>마지막 노즐 번호.</summary>
        public static int LastNozzle => FirstNozzle + Count - 1;

        /// <summary>한 열의 노즐 수. 나누어떨어지지 않으면 올림 — 뒤쪽 노즐이 빠지지 않게.</summary>
        public static int NozzlesPerRow => (int)Math.Ceiling(Count / (double)Math.Max(1, Rows));

        // ── 물리 배치 ─────────────────────────────────────────────────────────
        // 화면(노즐 선택 막대·빠른 버튼)과 인쇄(패턴·POS.dat)가 <b>같은 배치</b>를 봐야 한다.
        // 두 곳이 따로 계산하던 시절 [A열] 버튼은 1~400 을 집고 패턴 생성은 홀수를 A열로 읽어,
        // A열만 쓴다고 하고도 노즐 간격 42.35µm 짜리 POS.dat 이 나왔다(2026-09-18).

        /// <summary>
        /// 한 열 안 노즐 간격 [µm]. 장비 설정에 값이 없을 때만 쓴다.
        ///
        /// <para>S800 = 84.7µm(300npi). 2열이 절반씩 엇갈려 <b>실효 42.35µm(600npi)</b> 가 되고,
        /// 이것이 PCC 설정의 <c>Xdpi = 600</c> 과 맞는다. (예전 기본값 254.1 은 3열짜리 다른
        /// 헤드 값이었다 — 설정을 못 읽는 PC 에서 노즐 간격이 3배로 벌어진 채 조용히 변환됐다.)</para>
        /// </summary>
        public const double DefaultInRowPitchUm = 84.7;

        private static double? _inRowPitch;

        /// <summary>한 열 안 노즐 간격 [µm]. 실효 간격은 이 값 ÷ <see cref="Rows"/> 다.</summary>
        public static double InRowPitchUm =>
            _inRowPitch ??= ReadDouble(MachineSettingsStore.Keys.NozzlePitchUm, DefaultInRowPitchUm);

        private static Print.NozzleLayout? _plainLayout;

        /// <summary>
        /// 칩 없는 헤드(S800)의 노즐 배치. 번호는 <b>열을 번갈아</b> 센다 —
        /// 홀수가 A열, 짝수가 B열이고, 번호가 1 늘면 X 로 실효 간격만큼 옆이다.
        /// </summary>
        public static Print.NozzleLayout PlainLayout =>
            _plainLayout ??= new Print.NozzleLayout(
                rows:              Rows,
                nozzlesPerRow:     NozzlesPerRow,
                inRowPitchUm:      InRowPitchUm,
                rowOffsetUm:       InRowPitchUm / Math.Max(1, Rows),
                firstNozzleNumber: FirstNozzle);

        /// <summary>
        /// <b>지금 물린 헤드의 배치</b>. 칩이 있으면 칩 배치, 없으면 S800 배치다.
        ///
        /// <para>RIP·노즐 선택·미리보기가 모두 이것을 받아야 한다. 구상 타입
        /// (<see cref="PlainLayout"/>)을 직접 받으면 칩 수를 4 로 넣어도 패턴은 2열 3,200개로
        /// 나가, 화면은 칩 배치인데 인쇄는 아닌 상태가 된다.</para>
        /// </summary>
        public static Print.INozzleLayout Layout =>
            Shape == HeadCatalog.Geometry.ChippedOverlap ? ChipLayout! : PlainLayout;

        private static string? _headType;

        /// <summary>
        /// 지금 물린 헤드의 이름(<c>EPSON_S3200</c> 등). 레시피가 들고 있고, 비어 있을 수 있다.
        /// </summary>
        public static string HeadType => _headType ??= ReadString(MachineSettingsStore.Keys.HeadType);

        /// <summary>
        /// 노즐이 놓인 모양 — <b>배치 모델을 고르는 기준</b>.
        ///
        /// <para>헤드 이름을 알면 이름으로 정한다. 이름이 비었거나 목록에 없으면 <b>칩 수로</b>
        /// 판단한다 — 이 칸이 없던 옛 레시피가 지금까지와 똑같이 돌아야 한다.</para>
        /// </summary>
        public static HeadCatalog.Geometry Shape => HeadCatalog.ShapeOf(HeadType, ChipCount);

        /// <summary>
        /// 번호 순 전체 노즐 위치. 칩이 있든 없든 <b>여기 하나</b>를 보면 된다 —
        /// 부르는 쪽이 <see cref="HasChips"/> 를 따져 배치를 직접 만들면 또 갈린다.
        /// </summary>
        public static IEnumerable<Print.NozzlePosition> AllPositions() => Layout.All();

        // ── 칩이 엇갈린 헤드 (Epson S3200) ────────────────────────────────────
        // 칩 수가 1 이면 지금까지의 헤드(S800)와 완전히 같게 동작한다 — 설정을 넣지 않은
        // 장비는 아무 영향을 받지 않는다. 값을 넣는 순간부터 칩 배치가 쓰인다.

        private static int? _chipCount;

        /// <summary>헤드 안의 칩 수. 1 이면 칩 없는 헤드.</summary>
        public static int ChipCount => _chipCount ??= ReadInt(MachineSettingsStore.Keys.HeadChipCount, 1);

        /// <summary>
        /// 칩이 엇갈린 헤드인가 — 이게 true 라야 <see cref="ChipLayout"/> 이 의미를 갖는다.
        /// <b>헤드 이름이 먼저</b>고, 이름을 모를 때만 칩 수를 본다(<see cref="Shape"/>).
        /// </summary>
        public static bool HasChips => Shape == HeadCatalog.Geometry.ChippedOverlap;

        private static int? _nozzlesPerChipRow;

        /// <summary>
        /// <b>칩 하나의 한 열</b> 노즐 수. 설정이 없으면 전체를 칩·열로 나눠 되돌린다
        /// (칩 없는 헤드에서는 <see cref="NozzlesPerRow"/> 와 같은 값이 된다).
        /// </summary>
        public static int NozzlesPerChipRow =>
            _nozzlesPerChipRow ??= ReadInt(
                MachineSettingsStore.Keys.HeadNozzlesPerRow,
                (int)Math.Ceiling(Count / (double)Math.Max(1, ChipCount * Rows)));

        /// <summary>
        /// 노즐 선택 막대가 그릴 <b>줄 수</b> = 칩 수 × 열 수.
        ///
        /// <para>S3200 은 4칩 × 2열이라 <b>8줄</b>이 된다. 전체를 2줄로만 그리면 한 줄에 1,600개가
        /// 들어가 칩 경계가 안 보이고, 겹치는 60개가 어디인지도 짚을 수 없다. 화면이 헤드 생김새와
        /// 같아야 "칩3 A열만 끄기" 같은 조작이 눈으로 된다.</para>
        /// </summary>
        public static int SelectionRows => Math.Max(1, ChipCount * Rows);

        /// <summary>
        /// 선택 막대 한 줄에 들어가는 노즐 수. 줄 수로 나눈 값이라
        /// <see cref="SelectionRows"/> 와 곱하면 전체를 덮는다.
        /// </summary>
        public static int NozzlesPerSelectionRow =>
            (int)Math.Ceiling(Count / (double)SelectionRows);

        /// <summary>
        /// 칩 배치. <see cref="HasChips"/> 가 false 면 null — 칩 없는 헤드에 억지로 칩 모델을
        /// 씌우면 좌표가 조용히 달라진다(겹침 0, 칩 1개짜리도 "칩 헤드"로 보이게 된다).
        ///
        /// <para>값이 하나라도 빠져 있으면 S3200 도면값으로 채운다 — 지금 도입하는 헤드가
        /// 그것뿐이라, 부분 입력이 엉뚱한 폭으로 조용히 굳는 것보다 낫다.</para>
        /// </summary>
        public static Print.ChipHeadLayout? ChipLayout
        {
            get
            {
                if (!HasChips) return null;
                return _chipLayout ??= BuildChipLayout();
            }
        }

        private static Print.ChipHeadLayout? _chipLayout;

        /// <summary>
        /// 칩 배치를 만들 때 쓸 칩 수.
        ///
        /// <para>헤드 이름은 S3200 인데 칩 수 칸이 비어 1 로 읽히는 경우가 있다(옛 레시피에 이름만
        /// 채워 넣은 경우). 그대로 쓰면 "칩 하나짜리 칩 헤드" 라는 없는 물건이 만들어져 폭이
        /// 1/4 로 나온다 — 이름이 아는 헤드면 <b>도면값으로 받쳐 준다</b>.</para>
        /// </summary>
        private static int ChipCountForLayout
        {
            get
            {
                int n = ChipCount;
                if (n > 1) return n;

                var entry = HeadCatalog.Find(HeadType);
                return entry != null && entry.ChipCount > 1
                     ? entry.ChipCount
                     : Print.ChipHeadLayout.S3200ChipCount;
            }
        }

        private static Print.ChipHeadLayout BuildChipLayout()
        {
            var order = ParseNumbering(ReadString(MachineSettingsStore.Keys.HeadNozzleNumbering));

            return new Print.ChipHeadLayout(
                chipCount:        ChipCountForLayout,
                nozzlesPerRow:    ReadInt(MachineSettingsStore.Keys.HeadNozzlesPerRow,
                                          Print.ChipHeadLayout.S3200NozzlesPerRow),
                overlapNozzles:   ReadInt(MachineSettingsStore.Keys.HeadOverlapNozzles,
                                          Print.ChipHeadLayout.S3200OverlapNozzles),
                effectivePitchUm: ReadDouble(MachineSettingsStore.Keys.HeadPitchUm,
                                             Print.ChipHeadLayout.S3200EffectivePitchUm),
                rowGapUm:         ReadDouble(MachineSettingsStore.Keys.HeadRowGapUm,
                                             Print.ChipHeadLayout.S3200RowGapUm),
                chipGapUm:        ReadDouble(MachineSettingsStore.Keys.HeadChipGapUm,
                                             Print.ChipHeadLayout.S3200ChipGapUm),
                order:            order,
                firstNozzleNumber: FirstNozzle);
        }

        /// <summary>
        /// 번호 규약 문자열 해석. <b>모르는 값이면 기본값으로 조용히 넘어가지 않는다</b> —
        /// 오타 하나로 패턴이 통째로 재배치되는데 화면에는 아무 표시가 없다.
        /// </summary>
        public static Print.ChipHeadLayout.Numbering ParseNumbering(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Print.ChipHeadLayout.Numbering.ChipRowBlock;
            if (Enum.TryParse<Print.ChipHeadLayout.Numbering>(value.Trim(), ignoreCase: true, out var parsed))
                return parsed;

            throw new ArgumentException(
                $"알 수 없는 노즐 번호 규약 '{value}'. " +
                $"{string.Join(" / ", Enum.GetNames(typeof(Print.ChipHeadLayout.Numbering)))} 중 하나여야 합니다.");
        }

        // ── 칩 헤드 RIP 정책 ──────────────────────────────────────────────────
        // 실장에서 바꿔 봐야 정해지는 값이라 설정으로 뺀다. 코드를 다시 빌드해 넣으려면
        // 확인 한 번에 반나절이 든다 — 현장에서 한 줄 찍어 보고 바로 바꿀 수 있어야 한다.

        private static Print.ChipSeamMode?     _chipSeam;
        private static Print.ScanStaggerMode?  _scanStagger;

        /// <summary>칩 겹침 처리. 칩 없는 헤드에서는 겹치는 쌍이 없어 <b>어느 값이든 결과가 같다</b>.</summary>
        public static Print.ChipSeamMode ChipSeam =>
            _chipSeam ??= ReadEnum(MachineSettingsStore.Keys.HeadChipSeam, Print.ChipSeamMode.DropLater);

        /// <summary>칩 스캔방향 어긋남 보상 주체. S800 은 어긋남이 0 이라 차이가 없다.</summary>
        public static Print.ScanStaggerMode ScanStagger =>
            _scanStagger ??= ReadEnum(MachineSettingsStore.Keys.HeadScanStagger,
                                      Print.ScanStaggerMode.EngineCompensates);

        /// <summary>장비 설정을 고친 뒤 부른다. 다음 접근에서 다시 읽는다.</summary>
        public static void Reload()
        {
            _count = null; _rows = null;
            _chipCount = null; _chipLayout = null; _nozzlesPerChipRow = null;
            _inRowPitch = null; _plainLayout = null;
            _chipSeam = null; _scanStagger = null;
            _headType = null; _meteorConfigPath = null;
        }

        // ── 헤드마다 다른 PCC 설정 ────────────────────────────────────────────

        private static string? _meteorConfigPath;

        /// <summary>
        /// 이 헤드가 쓸 PCC 엔진 설정(.cfg) 경로. 비어 있으면 <c>AppConfig.json</c> 값을 쓴다.
        ///
        /// <para><b>왜 레시피에 두나</b>: cfg 안의 <c>HeadType</c>·파형 목록·bpp 는 <b>헤드의 것</b>인데
        /// 지금까지 장비 전체 설정(AppConfig)에 있었다. 그래서 헤드를 바꾸려면 설정 파일을 손으로
        /// 고쳐야 했고, 어느 레시피가 어떤 cfg 로 찍었는지 기록도 남지 않았다.</para>
        ///
        /// <para>★엔진은 cfg 를 <b>뜰 때 한 번</b> 읽는다. 그래서 이 값을 바꾸면 앱을 다시 띄워야
        /// 실제로 적용된다(운전 중 교체는 별건이다 — PiStopPrintEngine 경로가 아직 없다).</para>
        /// </summary>
        public static string MeteorConfigPath =>
            _meteorConfigPath ??= ReadString(MachineSettingsStore.Keys.HeadMeteorConfigPath);

        /// <summary>
        /// 레시피 값이 있으면 그것을, 없으면 <paramref name="appConfigValue"/> 를 돌려준다.
        /// <b>부르는 쪽마다 따로 판단하면 화면과 엔진이 다른 파일을 가리키게 된다</b> —
        /// 우선순위를 여기 한 곳에만 둔다.
        /// </summary>
        public static string? ResolveMeteorConfig(string? appConfigValue)
        {
            string fromRecipe = MeteorConfigPath;
            return string.IsNullOrWhiteSpace(fromRecipe) ? appConfigValue : fromRecipe;
        }

        /// <summary>
        /// 열거형 설정 읽기. <b>모르는 값이면 기본값으로 조용히 넘어간다</b> — 번호 규약
        /// (<see cref="ParseNumbering"/>)과 달리 이쪽은 틀려도 그림이 재배치되지 않고 농도·이음새만
        /// 달라지므로, 오타 하나로 앱이 못 뜨는 편이 더 나쁘다.
        /// </summary>
        private static T ReadEnum<T>(string key, T fallback) where T : struct, Enum
        {
            string raw = ReadString(key);
            return Enum.TryParse<T>(raw, ignoreCase: true, out var parsed) ? parsed : fallback;
        }

        private static double ReadDouble(string key, double fallback)
        {
            if (!MachineSettings.IsReady) return fallback;
            try
            {
                double v = MachineSettings.Current.GetDouble(key, fallback);
                return v > 0 ? v : fallback;
            }
            catch { return fallback; }
        }

        private static string ReadString(string key)
        {
            if (!MachineSettings.IsReady) return "";
            try { return MachineSettings.Current.GetString(key, ""); }
            catch { return ""; }
        }

        private static int ReadInt(string key, int fallback)
        {
            if (!MachineSettings.IsReady) return fallback;
            try
            {
                int v = MachineSettings.Current.GetInt(key, fallback);
                return v > 0 ? v : fallback;      // 0·음수가 들어 있으면 기본값 — 화면이 비어 버린다
            }
            catch { return fallback; }
        }
    }
}
