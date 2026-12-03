# Meteor Api\x86 DLL 배치 (내일 이후 작업)

x86 앱이 Meteor `PrinterInterfaceCLS`를 **인프로세스 직접 참조**하기 위한 폴더.
(x64 브리지는 폐기 — CLS 가 AnyCPU 라 x86 프로세스에서 그대로 로드됨. `project_meteor_bitness` 참고)

## 복사할 것

제어PC(실장, DESKTOP-RT26KRD)에서:

```
C:\Program Files\Meteor Inkjet\Meteor\Api\x86\   →   이 폴더(lib\Meteor\x86\)
```

**빌드 최소 요건** (관리 어셈블리 — 참조·컴파일용):
- [ ] `PrinterInterfaceCLS.dll`   ← 호출하는 API
- [ ] `MeteorCLS.dll`             ← enum/상수(eRET, eCFGPARAMEx, SigTypes) 정의처
- [ ] (있으면) 두 DLL 이 참조하는 다른 관리 `*.dll`

**런타임 요건** (제어PC엔 Meteor 설치로 이미 있음. 다른 PC 배포 시 동봉):
- [ ] `PrinterInterface.dll` (네이티브 x86) 및 그 의존 DLL

폴더 통째로 복사가 가장 안전. 복사 후 실제 파일 목록을 확인해 참조/동봉 목록을 확정한다.

## 진행 상황

- [x] DLL 배치(관리 래퍼 2 + 네이티브 x86 + XML 문서 + TestApp) — 전부 x86 확인
- [x] csproj 참조 추가(PrinterInterfaceCLS / MeteorCLS, Private=true)
- [x] `MeteorSpit.cs` 구현 — 전 API static 확인, 정확한 시그니처/enum 반영, **빌드 통과**
- [x] 스핏 메커니즘 확정(XML): 노즐선택=DisabledNozzles, 발사=SIG_SPIT, 주파수=SIG_SET_TICKLE_FREQ

## 실장 테스트 전 남은 것

1. **DisabledNozzles 문자열 포맷 확인** — 제어PC `.cfg` 의 `[Planes] DisabledNozzlesPlane0`
   항목을 보고 `MeteorSpit.FormatDisabled()` 구분자를 맞출 것(현재 쉼표 가정).
2. **헤드 전체 노즐 수 / firstNozzle** 확정 — `MeteorSpit` ctor 인자(`nozzleCount`, `firstNozzle`).
   레시피/헤드설정에서 주입. (S800 노즐수 확인)
3. **CPEX_HeadVoltage vs CPEX_HeadVoltageAbs** — 현재 오프셋(CPEX_HeadVoltage). 절대값이 맞으면 Abs 로.
4. `DropWatcherViewModel` 의 `_spit = new VirtualSpit(...)` → `new MeteorSpit(cfg, nozzleCount, ...)` 교체
   (실HW 연결·검증 후. 그 전까지 VirtualSpit 유지)
5. **네이티브 배포** — 제어PC엔 Meteor 설치본이 있어 그대로 동작 예상. 앱 폴더에서 못 찾으면
   `PrinterInterface.dll`/`PrintEngine.dll`(x86)을 출력 폴더에 동봉(OpenCvSharp 패턴, `Installer/IJPSystem.iss`).
6. x64 브리지(`IJPSystem.MeteorBridge`) 폐기 — 직접참조 검증 후 slnx `/9.Tools/` 에서 제거.
