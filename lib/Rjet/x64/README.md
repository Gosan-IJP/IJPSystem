# RJet 드라이버 DLL 배치 (13호기 / 10호기 전환용)

`lib\Meteor\x86\` 과 같은 방식의 자리. 다만 **x86 이 아니라 x64 다** — 아래 "비트수" 를 먼저 읽을 것.

## ★비트수 — 설계를 가르는 사실

고산 1호기 설치본에서 직접 읽은 PE 헤더:

| 파일 | Machine | 종류 | 빌드 | 비고 |
|---|---|---|---|---|
| `RJetDLL.dll` | **AMD64** (PE32+) | 네이티브 C | 2022-04-26 | export 105개 |
| `RDriver.dll` | **AMD64** (ILONLY) | .NET Framework 4.6.2 관리, v1.2.0.0 | — | 신세대 |
| `RDriverWrapperForC.dll` | **AMD64** | 관리 + 네이티브 export 23개 | 2024-11-04 | 랩뷰/C 용 |
| `WinUSBNet.dll` | x86 (ILONLY) | AnyCPU | — | 유일하게 중립 |

지금 앱은 `PlatformTarget=x86` · `RuntimeIdentifier=win-x86` 이고, 그 이유는 Meteor 다
(`lib\Meteor\` 에는 `x86` 폴더만 있다).

→ **Meteor 와 RJet 은 한 프로세스에 같이 들어갈 수 없다.** `DriverMode.Head` 설정 하나로
가르는 것으로는 안 된다. 갈 수 있는 길:

1. **호기별로 다른 비트수로 빌드** — 같은 소스, x86(Meteor) / x64(RJet) 두 구성.
   10호기 전환은 "겸용" 이 아니라 **설치본 교체**가 된다.
   (Meteor 배포본에 x64 가 있으면 한 바이너리로 합칠 수 있다 — 확인 항목)
2. **별도 프로세스 브리지** — 한쪽을 x64 서버로. Meteor 때 검토하고 접은 구조이고,
   실시간 트리거가 끼면 비싸다.
3. **전환한 10호기에서는 Meteor 를 뺀다** — 사내 공정테스트기라 가능하다. 가장 단순하다.

`RjetSession.NotReadyReason` 이 x86 프로세스에서 이 사정을 그대로 말해 준다 —
호출해 보고 `BadImageFormatException` 으로 알게 되지 않도록 비트수를 먼저 본다.

## ★드라이버가 두 세대다 — 어느 쪽을 쓸지 먼저 정할 것

| | **UData / RJetDLL** (지금 구현) | **DPN16 / RDriver** |
|---|---|---|
| 연결 | P/Invoke (네이티브) | .NET 직접 참조 (관리) |
| 함수명 | `RJETinit`, `RJETsetFG` … ★매뉴얼은 접두사 없이 적혀 있다 | `wRJet.init()`, `wRJet.setWaveform()` |
| 스트로보 | LED 드라이버 모듈 (`LEDdelay`/`LEDBrightness`) | `wRJet.setTriggerOut(지연, 폭)` |
| 양방향 인쇄 | **없다** | `enableBidirectionalPrint` · `setBidirectionalOffset` |
| 스와스 계획 | 없다 (우리가 한다) | `getSwathCount` · `getFeedDistance` · `setHeadOffset` · `loadImage` |
| 히터 | `RJETsetHeater` | `setHeadTemperature` + `setHeadHeaterGain`(PID) |

★ 16노즐 헤드는 스와스가 수십 번이라 **양방향이 사실상 필수**인데, 네이티브 쪽에는
방향을 바꾸는 함수가 없다(`RjetPrintJob.StartSwath` 가 역방향에서 멈추는 이유).
**이것 하나로 세대 선택이 갈릴 수 있다.**

지금 구현은 UData/네이티브 쪽이다. 고산 1호기 **드랍와처가 실제로 쓰는 길**이고,
P/Invoke 라 DLL 이 없어도 빌드가 된다(관리 어셈블리 참조는 빌드 때 파일이 있어야 한다).

## 복사할 것

고산 1호기 설치본에서:

```
…\2_Components\1_Rcontrol\10_dll\RJetDLL.dll   →   이 폴더(lib\Rjet\x64\)
…\driver\x64\                                  →   USB 드라이버(장치 관리자에서 설치)
```

- [ ] `RJetDLL.dll` (x64) — 실행 폴더로 복사돼야 한다(탐색 경로가 거기다)
- [ ] 이 DLL 이 의존하는 다른 네이티브 DLL (복사 후 확인)
- [ ] USB 드라이버 — 매뉴얼은 Windows 7 기준(2016)이지만 DLL 은 2022·2024 빌드다

## 실물 확인 항목 (코드보다 먼저)

1. **Windows 11 x64 에서 UData 가 장치 관리자에 잡히는가.** 안 잡히면 여기서 막힌다.
2. **13호기에 LED 드라이버 모듈이 들어가는가** — 옵션 모듈이다(매뉴얼 Version C 에서 추가).
   발주 사양에 없으면 나중에 슬롯·리드타임 문제가 된다. iCore+DAQ 를 대체하려면 필요하다.
3. **엔코더 1카운트의 이동량[µm]** — `RjetImageStore.EncoderUmPerCount`. 이 값 없이는
   픽셀 좌표를 계산할 수 없다(변환이 거부된다).
4. **헤드 모델명과 노즐 피치** — 스와스 수가 전부 여기서 나온다.
5. **히터가 실제로 있는가** — 매뉴얼 20-9 는 RD16B 에 히터가 있다고 하고 7-1 의 기능
   목록에는 없다. 엇갈린다.
6. **시그니처 미확인 export** — `RjetNative.cs` 끝 주석의 목록. 특히 보호 계통
   (`RJETisOverCurrent`·`RJETisOverTemperature`·`RJETisHighVoltageFailed`·
   `RJETgetDCDCVoltage`)은 "인쇄를 걸어도 되는가" 판정에 바로 쓸 값이다.
   CHM(`hh.exe -decompile`) 이나 제조사 testApplication 으로 확인.
7. **에뮬레이터** — `RJETenableEmulator`/`RJETstartEmulation` 이 하드웨어 없이 도는지.
   되면 `DriverMode.Head="Virtual"` 이 흉내가 아니라 실제 드라이버 경로가 된다.

## 진행 상황

- [x] 클래스 배치 — 변환·전송·명령·스핏·상태·전압 (빌드 통과, DLL 없이)
- [x] P/Invoke 선언 — **DLL 에서 읽은 실제 export 이름**(매뉴얼과 다르다)
- [x] 변환 시험 — `IJPSystem.Tests/RjetPixelDataTests.cs`
- [ ] DLL 배치 + csproj 복사 규칙
- [ ] `DriverMode.Head="Rjet"` 로 실제 열기 확인 (x64 빌드 필요)
- [ ] 스트로보 — LED 모듈을 쓰는 클래스 (선언은 `RjetNative` 에 다 있다)
- [ ] 양방향 — 세대 선택 후
- [ ] 노즐별 파형 저장 형식 (`.ComA`/`.ComB` 로는 표현 불가)
