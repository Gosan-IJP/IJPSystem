; ============================================================================
;  IJPSystem HMI  —  Inno Setup 설치 스크립트
;  build-installer.ps1 이 먼저 self-contained publish 후 이 스크립트를 컴파일한다.
;  산출물: Installer\dist\IJPSystem_Setup_<버전>.exe
; ============================================================================

#define MyAppName      "IJPSystem HMI"
; 담는 것이 달라지면 반드시 올릴 것 — 같은 번호로 다른 내용이 나가면 현장에서 무엇이 깔려
; 있는지 알 길이 없다. 1.0.29: Meteor 네이티브(PrinterInterface/PrintEngine) 동봉 시작.
; 1.0.30: 인쇄 편집 화면 — 픽셀 편집(선·도형), Fill 해상도, 눈금 하한, 닫기 확인.
; 1.0.31: Meteor SDK 4.7.33387.75 → 4.9.33800.14 (제어PC 설치본과 일치). 관리 어셈블리
;         (PrinterInterfaceCLS/MeteorCLS)가 함께 바뀌므로 <b>DLL 핫픽스로는 못 나간다</b> —
;         반드시 이 설치 파일로 배포할 것. 그 밖에 글라스 정렬·대시보드 시각화 개선 다수.
; 1.0.32: 실행 파일에 LARGE_ADDRESS_AWARE 를 세워 주소공간 천장을 2GB → 4GB 로 올렸다.
;         2026-09-03 오토런 중 WPF 네이티브 할당 실패(0x80070008 in GlyphTypeface.GlyphMetrics)
;         → 렌더 스레드 사망(UCEERR_RENDERTHREADFAILURE)의 원인이 이 2GB 천장이었다.
;         ★고친 곳이 <b>.exe 헤더</b>라 DLL 핫픽스로는 못 나간다 — 반드시 이 설치 파일로.
;         함께: 주소공간 감시 로그([MEM]), 부족하면 대형객체힙 압축으로 회수 시도
;         (운전 중에는 하지 않음), 같은 예외 반복 로그 억제.
; 1.0.33: Meteor PCC 펌웨어(SocApp · PccE_ES800.rbx · HDC_ES800.rbx) 동봉. 지금까지는 호기마다
;         Meteor 설치 폴더에서 손으로 복사해야 PCC 가 붙었다 — 안 하면 34초마다 접속/절단만
;         반복하고 PccsAttached 가 0 에 머문다(2026-09-04 11호기). 이제 설치만으로 끝난다.
; 1.0.34: 헤드 파형 14쌍(.ComA/.ComB) 동봉 + 앱이 보는 Meteor cfg 를 S3200 샘플에서 S800 튜닝본으로
;         바로잡았다. 지금까지 벤더 샘플(TestS800_Waveform 하나)을 보고 있어서 파형을 못 찾았다.
;         튜닝본에는 파형 13개·WaveformFileIdx=13(ETM_BUT_T1)·Invert=1(엔코더 방향)·FireOut=1
;         (토출 동기 출력 = 드랍와처 트리거의 출발점)이 들어 있다.
;         ★기존 설치본은 Config 를 보존하므로 AppConfig.json 의 MeteorConfigPath 가 <b>안 바뀐다</b> —
;          현장에서 Config\_reference\AppConfig.json 과 비교해 손으로 고칠 것.
;         ★호기마다 cfg 의 [Ethernet] Adapter1 과 [System] PccType 은 여전히 손봐야 한다.
; 1.0.35: 운전 모션(MotionService)·글라스 정렬·EMO 감시(백그라운드 에지 감지)를 화면 객체에서 분리,
;         레시피 DB 출입 일원화(RecipeRepository), 안 쓰는 코드 정리. ★실장 검증 전 첫 배포.
;         EMO 알람은 이제 에지 1회(예전엔 매 틱 반복) — 이상 시 이 변경부터 의심할 것.
; 1.0.36: 10호기 S3200 커미셔닝분 일괄 반영(1.0.35 이후 36 커밋 · 3주). ★실장 검증 전.
;         · 헤드 전원 — 인쇄 개시가 스스로 올리고 기다린다. PCC-E 화면에 [전원 ON/OFF](정비 권한).
;         · 스핏 — S3200 에서 걸리게(계조 클램프 · 미등록 파라미터 건너뜀 · 노즐 목록 길이 가드).
;         · 레시피 — 헤드 종류를 고르고, cfg 와 다르면 경고(막지는 않는다).
;         · 음압(DMD) — SV 상한 가드. ★스케일 미확정 상태라 통상값 1,600Pa 가 막힐 수 있다.
;           막히면 "보내지 않았습니다 + 사유" 로 로그에 남는다. 실제 압력계로 대조해
;           PressureScale 을 확정한 뒤 MeniscusConfig.json 의 MaxSetpointRaw 를 올릴 것.
;           패턴 인쇄 화면에 [DMD 자가진단](관리자 권한) — 통신·주소·RUN 을 한 번에 가린다.
;           쓰기를 내보내는 진단이라 운전 중에 눌리지 않게 관리자로 묶었다.
;         · 드랍와처 트리거 체인이 뜬다(DAQmx 최소 펄스 폭). ★펄스가 안 들어오는 것은 미해결 —
;           PFI0~15 전 단자 0, 하드웨어(PL3 배선·FireOut 핀) 조사 대기.
;         · 상세 로그 — 로그 화면 [상세 로그] 로 30분간 DMD·드랍와처·PCC 상세 줄을 남긴다.
;           시한이 지나면 스스로 꺼지고 그 사실도 기록된다.
;         · 메인 화면 애니메이션 끊김 — 모터 읽기를 프레임 콜백 밖으로, 파티클 재사용.
;           기동 시 [DASH] WPF 렌더 티어 한 줄이 남는다. ★티어 0 이면 그래픽 가속이 없는 PC 다.
;         · 메인 화면 인쇄 표시 — 두 번째 패스부터 밴드가 주행 시작과 동시에 꽉 차던 것(스텝
;           묶음 산수)과, 배너가 인쇄 중에 "RETURN TO READY" 로 뜨던 것을 고쳤다. 그리고
;           인쇄 영역을 실제 주행 거리(패턴 길이)까지만 칠한다 — 예전에는 티칭 구간
;           전체를 칠해 안 찍은 자리가 찍힌 것처럼 보였다.
;           ★세로(크로스스캔) 밴드는 아직 글라스 폭 전체를 덮는 것으로 그린다(보류).
;         · 축 상태 주기 기록(C:\Logs\State-*.csv) · 정렬 실패 순간 화면 저장 · 로그 HTML 리포트.
;         ★설정 파일은 보존된다. 새 키(MaxSetpointRaw 등)는 코드 기본값이 있어 안 넣어도 동작하며,
;          설명은 Config\_reference 에서 볼 것.
; 1.0.37: ★1.0.36 은 exe 를 다시 굽지 않아, 위 1.0.36 항목의 "메인 화면 인쇄 표시" 수정은
;          실제로는 이 버전에서 처음 나간다(1.0.36.exe 는 그 수정 전인 10/06 빌드).
;         · 인쇄 데이터 — 목록에서 고르는 것과 엔진에 올리는 것을 갈랐다. 예전에는 콤보를
;           고르기만 해도 바로 올라가서, 키보드로 훑는 동안 엉뚱한 것이 올라갔다. 이제
;           [Load Print data] 를 눌러야 올라가고, 고른 것이 아직 안 올라갔으면 주황색으로 뜬다.
;         · 여러 폭(스와스) 인쇄 — 폭마다 BMP 를 따로 내보내고, 미리보기에서 넘겨 본다.
;           예전에는 첫 폭 그림 하나뿐이라 나머지를 눈으로 확인할 방법이 없었다.
;           ※인쇄 자체는 전부터 모든 폭을 찍고 있었다. 사람이 보는 그림만 하나였던 것.
;         · 패턴 미리보기의 [이미지 열기] 가 IMG_TEMP 에서 시작한다(한 번 연 뒤에는 그 폴더).
;         · 언어 — 드랍와처·글라스뷰·PccE 를 비롯해 남아 있던 모든 화면이 언어를 따라간다.
;           한국어를 골랐는데 직전 언어가 그대로 남던 것(사전 교체 순서)도 고쳤다.
;           로그는 선택 언어와 무관하게 계속 한국어로 남는다.
;         · 인쇄 원점 — [Reset Origin to Default] 도 묻고 나서 적는다. 이 버튼은 화면 값만
;           바꾸는 것이 아니라 레시피 티칭의 PRINT ORIGIN 을 덮어쓰며 되돌릴 수 없다.
;         · 기동 로그 첫 줄에 올라가 있는 빌드가 찍힌다 — 현장에서 무엇이 깔렸는지 가리는 용도.
;         ★드랍와처는 아직 실장 검증 전이다. Config\VisionConfig.json 의 CAM_DW TriggerSource
;          가 비어 있으면 카메라가 자유 실행해 속도값을 믿을 수 없다(로그에 경고가 남는다).
; 1.0.38: 10호기 제어 PC 가 백업 없이 교체되어(디스크 포맷) 복원용으로 굽는다. 담는 코드는
;          1.0.37 과 같고, 달라진 것은 Config\RecipeData.db 하나다.
;         ★1.0.37 에 들어간 RecipeData.db 는 개발 PC 사본이라 티칭이 개발값이었다
;          (PRINT ORIGIN 100/50, PRINT HEAD DOWN Z=10). 그대로 깔면 헤드가 박힌다.
;          2026-09-03 장비 백업본으로 바꿨다 — PRINT ORIGIN 150/120, PRINT END 150/270,
;          PRINT HEAD DOWN Z=25, GLASS ALIGN 213.860/266.649/29.120/-9.242.
;         ★이 DB 만으로는 복원이 끝나지 않는다. 축 배선(SwapLimitSensors·Home.Direction),
;          정렬 교정(AlignCalibration.json), 등록 패턴(Patterns\GlassMark), 장비에만 있던
;          파형 19개는 저장소에 없다 — 복원 키트의 Config 를 설치 후 덮어쓸 것.
#define MyAppVersion   "1.0.38"
#define MyAppPublisher "GosanTech"                      ; ← 회사명으로 수정
#define MyAppExeName   "IJPSystem.Platform.HMI.exe"
#define PublishDir     "publish"                        ; build-installer.ps1 의 publish 출력

[Setup]
; AppId 는 업그레이드 식별용 고정 GUID — 절대 바꾸지 말 것
AppId={{8B5E2A10-3C4D-4E6F-9A1B-7D2C5F8E9A00}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\IJPSystem
DefaultGroupName=IJPSystem
DisableProgramGroupPage=yes
OutputDir=dist
OutputBaseFilename=IJPSystem_Setup_{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
; ※ 앱을 x86(win-x86)으로 빌드하므로 32비트 모드로 설치한다(→ Program Files (x86)).
;   Comizoa ComiEcatSdk.dll 이 32비트라 앱도 x86 이어야 로드된다.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=
PrivilegesRequired=admin
CloseApplications=yes
WizardStyle=modern

[Languages]
Name: "korean";  MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 1) 프로그램 본체(self-contained publish 전체)
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

; 2) Config/데이터 — 기존 파일이 있으면 보존(사이트 설정·레시피·DB 를 덮어쓰지 않음)
Source: "..\Config\*"; DestDir: "{app}\Config"; Flags: recursesubdirs createallsubdirs onlyifdoesntexist

; 2-1) 설정 파일 원본 사본 — 위(2)가 기존 파일을 건드리지 않으므로, 새 버전에서 <b>추가된 키</b>가
;      현장 설정에는 들어가지 않는다. 그 차이를 현장에서 눈으로 비교할 수 있도록 항상 최신본을
;      따로 깔아 둔다(앱은 이 폴더를 읽지 않는다 — 순수 참고용).
;      예: FieldOfViewXUm 을 새로 넣었는데 기존 DropWatcherConfig.json 에는 없어 적용이 안 되던 건.
Source: "..\Config\*.json"; DestDir: "{app}\Config\_reference"; Flags: ignoreversion

; 2-2) 운용 스크립트 — DLL 핫픽스 적용(Apply-Hotfix)과 기동 진단(Check-HmiStartup).
;      탐색기로 DLL 을 직접 복사하면 설치본이 두 군데이거나 UAC 가상화·파일 잠금 때문에
;      "복사는 성공했는데 예전 버전이 실행"되는 일이 반복된다. 그 도구를 장비에 같이 둔다.
Source: "..\Tools\Deploy\*.ps1"; DestDir: "{app}\Tools"; Flags: ignoreversion
Source: "..\Tools\Diag\*.ps1";   DestDir: "{app}\Tools"; Flags: ignoreversion

; 3) 벤더 네이티브 DLL(ComiEcatSdk.dll, niimaqdx 등) — native\ 폴더에 넣어두면 포함, 없으면 건너뜀
Source: "native\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion skipifsourcedoesntexist

; 4) Meteor PCC 펌웨어 — PCC-E 는 전원만으로 부팅하지 못하고 PC 에서 SoC 앱과 FPGA 이미지를
;    내려받아야 살아난다. 없으면 PCC 가 34초마다 붙었다 끊기기만 하고 PccsAttached 는 0 에 머문다.
;    (2026-09-04 11호기 브링업에서 반나절을 쓴 자리 — 자세한 사연은 meteor\README.txt)
;    ※ ignoreversion 으로 항상 최신본을 덮는다. 사람이 편집하는 파일이 아니라 벤더 바이너리다.
Source: "meteor\ApplicationImages\*"; DestDir: "{app}\Config\ApplicationImages"; Flags: recursesubdirs createallsubdirs ignoreversion skipifsourcedoesntexist
;    Rbf 는 엔진이 찾는 기준이 둘로 갈려 두 군데에 깐다. 어느 쪽을 읽는지 확정되면 한 줄 지울 것.
Source: "meteor\Rbf\*";              DestDir: "{app}\Rbf";                      Flags: recursesubdirs createallsubdirs ignoreversion skipifsourcedoesntexist
Source: "meteor\Rbf\*";              DestDir: "{app}\Config\Rbf";               Flags: recursesubdirs createallsubdirs ignoreversion skipifsourcedoesntexist

; 5) 헤드 파형(.ComA/.ComB) — cfg 의 Waveform1~13 이 "Waveform\이름.ComA" 로 가리킨다.
;    위 (2)가 Config\PccE\Waveform 으로 이미 깔지만, 엔진이 cfg 폴더 기준인지 Config 루트 기준인지
;    확정하지 못했다(SocApp 은 Config 루트, Rbf 는 앱 루트였다 — 기준이 하나가 아니다).
;    83KB 밖에 안 되니 루트에도 깔아 둔다. 파형이 없으면 전압 파형이 안 실려 노즐이 움직이지 않는다.
Source: "..\Config\PccE\Waveform\*"; DestDir: "{app}\Config\Waveform"; Flags: recursesubdirs createallsubdirs ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\{#MyAppName}";                         Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}";   Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}";                   Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
