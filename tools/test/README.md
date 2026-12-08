# 테스트 원샷 스윕

SPAN의 테스트 세 계층을 한 번에 돌리고 리포트 한 장을 남긴다.

| 계층 | 대상 | 규모 | 데스크톱 점유 |
|---|---|---|---|
| **L1** | `Span.Tests` 단위/통합 | 955개 | 없음 (약 25초) |
| **L2** | `Span.UITests` FlaUI/UIA3 | 145개 | **있음 (6~15분)** |
| **L3** | `ScreenshotReviewTests` + 모델 판정 | 5개 언어 | **있음** |

추가로 **로그 오라클**이 돈다. `Span_Debug_*.log`와 WER 크래시 덤프를 스캔해서,
테스트가 전부 통과했는데 로그에 예외가 쌓인 상태를 잡아낸다.

---

## 쓰는 법

### 전체 스윕 — 쏘고 나가면 끝

```
tools\test\sweep-all.bat
```

배포 → 기동 → L1 + L2 + L3 → 로그 스캔 → 리포트. 마우스·키보드를 가져가므로
**실행하고 손을 떼야 한다.** 밥 먹으러 가기 전에 쏘기 좋다.

### 빠른 회귀 확인 — 안전, 25초

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test\run-sweep.ps1
```

인자 없이 돌리면 L1만 실행한다. 데스크톱을 건드리지 않으므로 작업 중에도 돌릴 수 있다.

### 앱이 이미 떠 있을 때 UI만

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test\run-sweep.ps1 -L2 -Yes
```

### 특정 영역만

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test\run-sweep.ps1 -L2 -Filter "TabManagement" -Yes
```

---

## 스위치

| 스위치 | 뜻 |
|---|---|
| `-L1` / `-L2` / `-L3` | 계층 선택. 아무것도 안 주면 **L1만** |
| `-All` | 세 계층 전부 |
| `-Deploy` | 개발 MSIX 재배포. **기본 꺼짐** |
| `-Yes` | L2 직전 5초 카운트다운 생략 |
| `-Filter <expr>` | `dotnet test --filter`로 전달 |
| `-Out <dir>` | 기본 `TestResults\sweep-<타임스탬프>\` |

## 종료 코드

| 코드 | 뜻 |
|---|---|
| 0 | 전부 통과 |
| 1 | 테스트 실패 있음 |
| 2 | **테스트는 통과했으나** 로그 오라클이 예외/크래시 검출 |
| 3 | Preflight / 배포 / 기동 실패 — 테스트 미실행 |

코드 2를 따로 둔 이유: 통과했는데 로그에 예외가 있는 상태가 가장 위험하고,
지금까지 아무도 안 보던 구간이다.

## 산출물

```
TestResults/sweep-<타임스탬프>/
  report.md            ← 이것만 읽으면 된다
  unit.trx  ui.trx  visual.trx
  L1.console.log  L2.console.log  L3.console.log
  deploy.msbuild.log
  visual-review.md     (L3 + API 키 있을 때)
```

---

## 알아둘 것

- **`-Deploy`가 왜 필요한가** — `dotnet build`는 AppX 레이아웃을 갱신하지 않는다.
  등록된 `InstallLocation`은 `bin\x64\Debug\...\AppX\`인데 `dotnet build`는 그 상위만
  갱신하므로 **빌드해도 앱에는 옛 코드가 뜬다.** `-Deploy`는 MSBuild로 msix를 만든 뒤
  그 내용을 AppX 폴더에 덮어쓰고 재등록한다. `APPX0105/0107` 서명 경고는 개발빌드라 정상.

- **`-Deploy`는 Visual Studio 2022가 필요하다** (vswhere로 MSBuild를 찾는다).

- **PowerShell 5.1 전용** — 이 머신에 `pwsh`가 없다. `run-sweep.ps1`은 반드시
  **UTF-8 BOM**으로 저장해야 한다. BOM이 없으면 PS 5.1이 ANSI(CP949)로 읽어
  한글이 깨지고 문자열 종결자가 망가져 파싱이 실패한다.

- **L3 모델 판정은 게이트가 아니다.** 비결정적이므로 리포트의 경고로만 읽고
  종료 코드에 반영하지 않는다. `ANTHROPIC_API_KEY`가 없으면 캡처만 하고 분석을 건너뛴다.

- **로그 오라클 패턴은 실측 보정됐다.** `[CrashReporting]`, `[WER]`,
  `Regex default match timeout`은 정상 시작 로그라 제외 목록에 있다. 이걸 빼면
  매번 거짓 경보가 나서 오라클 신뢰를 잃는다. 패턴을 늘릴 때는 실제 로그로 0히트를 확인할 것.

- **테스트가 Favorites를 건드리면 안 된다.** SPAN의 Favorites는 Windows 빠른 액세스가
  원본이고 SPAN은 순서만 저장한다. 테스트가 지우면 **실제 탐색기 빠른 액세스가 사라진다.**
  현재 L2는 `C:\Windows` 등 읽기 전용 경로와 임시 폴더만 쓴다 — 이 성질을 깨지 말 것.

설계 배경은 `docs/02-design/features/test-sweep-harness.design.md` 참고.
