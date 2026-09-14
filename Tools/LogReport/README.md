# LogReport — 앱 로그를 HTML 리포트 한 장으로 (읽기 전용)

현장에서 받은 로그를 줄마다 읽지 않아도 되게 정리한다. 결과 HTML 은 외부 파일·인터넷 없이 혼자 열린다.

**같은 리포트를 두 곳에서 만든다.** 분석 코드는 `IJPSystem.Platform.Infrastructure/Diagnostics/LogReport`
한 벌이고, 이 도구는 그 소스를 링크해 빌드한다.

| 어디서 | 어떻게 | 누가 |
|---|---|---|
| 제어 PC (HMI) | LOG 창 → **[리포트 (오늘)] / [리포트 (7일)]** → 브라우저로 열림, `C:\Logs\Report` 에 저장 | Engineer 이상, 운전 중 불가 |
| 개발 PC | 이 도구 — 받은 txt · 로그 폴더 · **[로그 압축] zip** | .NET SDK 필요 |

## 개발 PC 에서 실행

**끌어다 놓기**: 받은 로그 파일(`2026-09-14.txt`), 로그 폴더, 또는 HMI [로그 압축] 으로 받은 zip 을
`Tools\LogReport\LogReport.bat` 위에 놓는다. 리포트가 **입력 옆에** `LogReport_2026-09-14.html`
로 저장되고 브라우저로 열린다. 첫 실행은 빌드하느라 몇 초 더 걸린다.

명령으로:

```bat
Tools\LogReport\LogReport.bat D:\받은로그\2026-09-14.txt
Tools\LogReport\LogReport.bat D:\받은로그\IJPSystem_10_로그_20260914_1830.zip --days 7
Tools\LogReport\LogReport.bat C:\Logs --days 7
```

| 인자 | 뜻 |
|---|---|
| `<폴더>` · `<zip>` | `yyyy-MM-dd*.txt` 중 최근 `--days` 일(기본 1일) |
| `<파일>...` | 파일 지정 — 날짜와 상관없이 다 읽는다. 이름에 날짜가 없으면 파일 수정일을 날짜로 본다 |
| `-o` | 출력 파일(기본: 첫 입력 옆 `LogReport_<날짜>.html`) |
| `--no-open` | 만든 뒤 브라우저로 열지 않는다 |

리포트가 안 열리면 입력이 있는 폴더에서 `LogReport_*.html` 을 더블클릭하면 된다.

## 리포트에 담기는 것

- **점검** — DLL 빌드 섞임(2분 규칙, 앱과 같음) · Meteor cfg 기본 파형이 튜닝본과 다름(S800=13, 모르는 헤드는 판정 안 함) ·
  당일 수정된 설정 파일 · 부팅 잔류 서보 폴트 · 메니스커스 RUN 실패 · 메모리 여유 · 운전 결과
- **추이** — `[MEM]` 사용/최대연속 · `[MENISCUS] 추이` PV/SV/RUN · 정렬 보정량(ΔX·ΔY·회전)
- **자동 운전** — `[RUN] ▶ … ■` 운전별 결과·총 시간·레시피·실패 단계
- **시퀀스 단계 시간** — `[SEQ] … step N … 완료 (x.xxs)` 평균·최대·실패
- **경고·오류 묶음** — 숫자만 다른 같은 문장은 한 줄로
- **타임라인** — 경고·오류·기동·운전 시작/끝, 검색

## 주의

앱 로그 **문구**를 정규식으로 읽는다(`LogAnalysis.cs` 의 `LogAnalyzer`). 로그 문구를 바꾸면
리포트의 해당 칸이 조용히 "기록 없음" 으로 바뀐다 — 그렇게 보이면 정규식부터 볼 것.
판정 규칙은 `IJPSystem.Tests/LogReportTests.cs` 가 고정한다.
