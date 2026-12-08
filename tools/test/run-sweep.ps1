<#
.SYNOPSIS
    SPAN Finder 테스트 원샷 스윕.

.DESCRIPTION
    L1(단위/통합) · L2(FlaUI UI) · L3(시각 검증)을 한 번에 돌리고,
    MSIX 로그와 크래시 덤프를 스캔한 뒤 리포트 한 장을 남긴다.

    Windows PowerShell 5.1 호환 (이 머신에 pwsh 없음).

.EXAMPLE
    # 안전 기본값: L1만, 24초, 데스크톱 점유 없음
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\test\run-sweep.ps1

.EXAMPLE
    # 전체 스윕 - 배포부터 리포트까지. 데스크톱을 6~15분 점유한다.
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\test\run-sweep.ps1 -All -Deploy -Yes

.NOTES
    종료 코드
      0  전부 통과
      1  테스트 실패 있음
      2  테스트는 통과했으나 로그 오라클이 예외/크래시 검출
      3  Preflight / 배포 / 기동 실패 (테스트 미실행)
#>
#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$L1,
    [switch]$L2,
    [switch]$L3,
    [switch]$All,
    [switch]$Deploy,
    [switch]$Yes,
    [string]$Filter = '',
    [string]$Out = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# -- 경로 ----------------------------------------------------------------------

$RepoRoot      = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$UnitProj      = Join-Path $RepoRoot 'src\Span\Span.Tests\Span.Tests.csproj'
$UiProj        = Join-Path $RepoRoot 'src\Span\Span.UITests\Span.UITests.csproj'
$AppProj       = Join-Path $RepoRoot 'src\Span\Span\Span.csproj'
$AnalyzerProj  = Join-Path $RepoRoot 'src\Span\Span.ScreenshotAnalyzer\Span.ScreenshotAnalyzer.csproj'
$AppXDir       = Join-Path $RepoRoot 'src\Span\Span\bin\x64\Debug\net8.0-windows10.0.19041.0\AppX'
$ShotDir       = Join-Path $RepoRoot 'src\Span\Span.UITests\TestResults\Screenshots'

$PkgFamily     = 'LumiBearStudio.SPANFinder_zv1cz7a6mb9x2'
$Aumid         = "$PkgFamily!App"
$LogDir        = Join-Path $env:LocalAppData "Packages\$PkgFamily\LocalState\Logs"
$DumpDir       = Join-Path $env:LocalAppData 'Span\CrashDumps'

# 계층 선택: 아무것도 안 주면 L1만
if ($All) { $L1 = $true; $L2 = $true; $L3 = $true }
if (-not ($L1 -or $L2 -or $L3)) { $L1 = $true }

$SweepStart = Get-Date
$Stamp      = $SweepStart.ToString('yyyyMMdd-HHmmss')
if ([string]::IsNullOrWhiteSpace($Out)) {
    $Out = Join-Path $RepoRoot "TestResults\sweep-$Stamp"
}
New-Item -ItemType Directory -Force -Path $Out | Out-Null

# -- 로그 오라클 패턴 (실제 로그로 보정 - 2026-10-29, 2172줄 기준 0히트) ------

$OraclePatterns = @(
    'Unhandled',
    'FATAL',
    '\bException\b',
    'COMException',
    'AccessViolation',
    'StackTrace',
    '\bERROR\b',
    'crashed',
    'Timed out'
)

# 정상 시작 로그. 이걸 안 빼면 매번 거짓 경보가 나서 오라클 신뢰를 잃는다.
$OracleBenign = @(
    '\[CrashReporting\]',
    '\[WER\]',
    'Regex default match timeout'
)

# -- 출력 유틸 -----------------------------------------------------------------

$script:Steps = New-Object System.Collections.ArrayList

function Write-Head($text) {
    Write-Host ''
    Write-Host ('-- ' + $text + ' ' + ('-' * [Math]::Max(1, 68 - $text.Length))) -ForegroundColor Cyan
}
function Write-Ok($text)   { Write-Host "  [OK]   $text" -ForegroundColor Green }
function Write-Warn2($text) { Write-Host "  [WARN] $text" -ForegroundColor Yellow }
function Write-Bad($text)  { Write-Host "  [FAIL] $text" -ForegroundColor Red }
function Write-Info($text) { Write-Host "         $text" -ForegroundColor DarkGray }

function Add-Step($name, $status, $detail) {
    $script:Steps.Add([pscustomobject]@{
        Name     = $name
        Status   = $status
        Detail   = $detail
        Elapsed  = ((Get-Date) - $SweepStart).ToString('hh\:mm\:ss')
    }) | Out-Null
}

# -- 0. Preflight --------------------------------------------------------------

function Invoke-Preflight {
    Write-Head 'Preflight'

    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        Write-Bad 'dotnet SDK를 찾을 수 없다'
        return $false
    }
    $sdk = (& dotnet --version)
    Write-Ok "dotnet SDK $sdk"

    foreach ($p in @($UnitProj, $UiProj)) {
        if (-not (Test-Path $p)) {
            Write-Bad "프로젝트 없음: $p"
            return $false
        }
    }
    Write-Ok '테스트 프로젝트 2개 확인'

    if ($Deploy) {
        $script:MSBuild = Find-MSBuild
        if (-not $script:MSBuild) {
            Write-Bad 'MSBuild.exe를 찾을 수 없다 (-Deploy에는 Visual Studio 2022 필요)'
            return $false
        }
        Write-Ok "MSBuild: $script:MSBuild"
    }

    if ($L2 -or $L3) {
        $manifest = Join-Path $AppXDir 'AppxManifest.xml'
        if (-not (Test-Path $manifest)) {
            Write-Bad "AppX 레이아웃 없음: $manifest"
            Write-Info 'Visual Studio에서 한 번 빌드하거나 -Deploy로 돌릴 것'
            return $false
        }
        Write-Ok 'AppX 레이아웃 확인'

        $pkg = Get-AppxPackage -Name 'LumiBearStudio.SPANFinder' -ErrorAction SilentlyContinue
        if ($pkg) {
            Write-Ok ("AppX 등록 v{0} (dev={1})" -f $pkg.Version, $pkg.IsDevelopmentMode)
        } else {
            Write-Warn2 'AppX 패키지가 등록돼 있지 않다 - -Deploy 없이는 기동 못 할 수 있다'
        }
    }

    Write-Ok "결과 폴더: $Out"
    return $true
}

function Find-MSBuild {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe'
        if ($found) { return ($found | Select-Object -First 1) }
    }
    $fallback = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\2022\*\MSBuild\Current\Bin\MSBuild.exe' -ErrorAction SilentlyContinue
    if ($fallback) { return $fallback[0].FullName }
    return $null
}

# -- 테스트 실행 공통 ----------------------------------------------------------

function Invoke-TestRun($label, $proj, $trxName, $filterExpr) {
    # $args는 자동 변수이므로 쓰지 않는다
    $dotnetArgs = @(
        'test', $proj,
        '-c', 'Debug',
        '-p:Platform=x64',
        '--nologo',
        '--logger', "trx;LogFileName=$trxName",
        '--results-directory', $Out
    )
    if (-not [string]::IsNullOrWhiteSpace($filterExpr)) {
        $dotnetArgs += @('--filter', $filterExpr)
        Write-Info "filter: $filterExpr"
    }

    $logFile = Join-Path $Out ("$label.console.log")
    # Out-Host로 보내야 콘솔에 보이면서 함수 반환값을 오염시키지 않는다
    & dotnet @dotnetArgs | Tee-Object -FilePath $logFile | Out-Host
    $code = $LASTEXITCODE

    $summary = Get-TrxSummary (Join-Path $Out $trxName)
    if ($code -eq 0) {
        Write-Ok "$label - $summary"
        Add-Step $label 'PASS' $summary
    } else {
        Write-Bad "$label - $summary"
        Add-Step $label 'FAIL' $summary
    }
    return $code
}

function Get-TrxSummary($trxPath) {
    if (-not (Test-Path $trxPath)) { return 'TRX 없음 (실행 자체가 실패)' }
    try {
        $xml = [xml](Get-Content -LiteralPath $trxPath -Raw)
        $c = $xml.TestRun.ResultSummary.Counters
        return ("총 {0} / 통과 {1} / 실패 {2} / 건너뜀 {3}" -f $c.total, $c.passed, $c.failed, ([int]$c.total - [int]$c.passed - [int]$c.failed))
    } catch {
        return 'TRX 파싱 실패'
    }
}

function Get-TrxFailures($trxPath) {
    if (-not (Test-Path $trxPath)) { return @() }
    try {
        $xml = [xml](Get-Content -LiteralPath $trxPath -Raw)
        $out = @()
        foreach ($r in $xml.TestRun.Results.UnitTestResult) {
            if ($r.outcome -eq 'Failed') {
                $msg = ''
                if ($r.Output -and $r.Output.ErrorInfo -and $r.Output.ErrorInfo.Message) {
                    $msg = ($r.Output.ErrorInfo.Message -replace '\s+', ' ')
                    if ($msg.Length -gt 300) { $msg = $msg.Substring(0, 300) + '…' }
                }
                $out += [pscustomobject]@{ Name = $r.testName; Message = $msg }
            }
        }
        return $out
    } catch { return @() }
}

# -- 2. 배포 -------------------------------------------------------------------

function Stop-SpanApp {
    $procs = Get-Process Span -ErrorAction SilentlyContinue
    if (-not $procs) { return }
    Write-Info "실행 중인 SPAN $($procs.Count)개 종료"
    $procs | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20; $i++) {
        if (-not (Get-Process Span -ErrorAction SilentlyContinue)) { return }
        Start-Sleep -Milliseconds 250
    }
}

function Invoke-Deploy {
    Write-Head 'Deploy (개발 MSIX)'

    # dotnet build는 AppX 레이아웃을 갱신하지 않는다. MSBuild로 msix를 만든 뒤
    # 그 내용을 AppX 폴더에 덮어써야 앱에 새 코드가 뜬다.
    Stop-SpanApp

    $msbuildLog = Join-Path $Out 'deploy.msbuild.log'
    Write-Info 'MSBuild로 msix 생성 중 (몇 분 걸린다)'
    & $script:MSBuild $AppProj /restore /v:minimal /nologo `
        /p:Configuration=Debug /p:Platform=x64 `
        /p:GenerateAppxPackageOnBuild=true /p:AppxBundle=Never `
        /p:UapAppxPackageBuildMode=SideloadOnly | Tee-Object -FilePath $msbuildLog | Out-Host

    if ($LASTEXITCODE -ne 0) {
        Write-Bad "MSBuild 실패 - $msbuildLog 확인"
        Add-Step 'Deploy' 'FAIL' 'MSBuild 실패'
        return $false
    }
    Write-Ok 'msix 생성'

    # 저장소 전체를 재귀 스캔하면 .claude\worktrees의 체크아웃까지 뒤져서 느리고,
    # 엉뚱한 worktree의 msix를 집을 수 있다. AppPackages 위치만 본다.
    $searchRoots = @(
        (Join-Path $RepoRoot 'src\Span\Span\AppPackages'),
        (Join-Path $RepoRoot 'AppPackages')
    ) | Where-Object { Test-Path $_ }

    $msix = $searchRoots |
            ForEach-Object { Get-ChildItem -Path $_ -Recurse -Filter '*.msix' -ErrorAction SilentlyContinue } |
            Where-Object { $_.FullName -like '*x64_Debug_Test*' } |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $msix) {
        Write-Bad 'x64_Debug_Test msix를 찾을 수 없다'
        Add-Step 'Deploy' 'FAIL' 'msix 산출물 없음'
        return $false
    }
    Write-Info "msix: $($msix.FullName)"

    # msix는 zip이지만 Expand-Archive가 확장자를 따지므로 .zip으로 복사
    $stage = Join-Path $env:TEMP "span-sweep-$Stamp"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    $zip = Join-Path $stage 'pkg.zip'
    Copy-Item -LiteralPath $msix.FullName -Destination $zip -Force
    $expand = Join-Path $stage 'expand'
    Expand-Archive -LiteralPath $zip -DestinationPath $expand -Force

    # 루스 레이아웃에 있으면 안 되는 패키지 메타데이터 제거
    foreach ($bad in @('AppxBlockMap.xml', 'AppxSignature.p7x', '[Content_Types].xml', 'AppxMetadata')) {
        $p = Join-Path $expand $bad
        if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force }
    }

    Stop-SpanApp
    Copy-Item -Path (Join-Path $expand '*') -Destination $AppXDir -Recurse -Force
    Write-Ok 'AppX 레이아웃 덮어쓰기'

    # 개발 빌드이므로 APPX0105/0107 서명 경고는 정상
    try {
        Add-AppxPackage -Register (Join-Path $AppXDir 'AppxManifest.xml') -ForceApplicationShutdown -ErrorAction Stop
        Write-Ok 'Add-AppxPackage -Register'
    } catch {
        Write-Bad "등록 실패: $($_.Exception.Message)"
        Add-Step 'Deploy' 'FAIL' $_.Exception.Message
        return $false
    }

    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    Add-Step 'Deploy' 'PASS' "msix $($msix.Name) 재배포"
    return $true
}

# -- 3. 기동 -------------------------------------------------------------------

function Start-SpanApp {
    Write-Head 'Launch'

    $existing = Get-Process Span -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Ok "이미 실행 중 (PID $($existing[0].Id))"
        Add-Step 'Launch' 'PASS' '기존 프로세스 재사용'
        return $true
    }

    # exe 직접 실행은 identity 문제로 창이 뜨지 않는다 - AppsFolder로 띄워야 한다
    Start-Process 'explorer.exe' -ArgumentList "shell:AppsFolder\$Aumid"

    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 500
        $p = Get-Process Span -ErrorAction SilentlyContinue
        if ($p -and $p[0].MainWindowHandle -ne 0) {
            Start-Sleep -Seconds 2   # 첫 네비게이션 완료 여유
            Write-Ok "기동 완료 (PID $($p[0].Id), $([int]($i * 0.5))초)"
            Add-Step 'Launch' 'PASS' "PID $($p[0].Id)"
            return $true
        }
    }

    Write-Bad '60초 안에 메인 창이 뜨지 않았다'
    Add-Step 'Launch' 'FAIL' '창 대기 타임아웃'
    return $false
}

# -- 7. 로그 오라클 ------------------------------------------------------------

function Invoke-LogOracle {
    Write-Head 'Log Oracle'

    $hits = New-Object System.Collections.ArrayList

    if (Test-Path $LogDir) {
        $logs = Get-ChildItem $LogDir -Filter 'Span_Debug_*.log' -ErrorAction SilentlyContinue |
                Where-Object { $_.LastWriteTime -ge $SweepStart }
        if (-not $logs) {
            Write-Info '이번 스윕 동안 갱신된 로그가 없다'
        }
        foreach ($log in $logs) {
            $lineNo = 0
            foreach ($line in (Get-Content -LiteralPath $log.FullName)) {
                $lineNo++
                $benign = $false
                foreach ($b in $OracleBenign) {
                    if ($line -match $b) { $benign = $true; break }
                }
                if ($benign) { continue }
                foreach ($pat in $OraclePatterns) {
                    if ($line -match $pat) {
                        $hits.Add([pscustomobject]@{
                            File = $log.Name; Line = $lineNo; Pattern = $pat; Text = $line.Trim()
                        }) | Out-Null
                        break
                    }
                }
            }
            Write-Info "$($log.Name) 스캔"
        }
    } else {
        Write-Warn2 "로그 폴더 없음: $LogDir"
    }

    # WER 크래시 덤프 - 결정적이고 가장 확실한 신호
    $dumps = @()
    if (Test-Path $DumpDir) {
        $dumps = @(Get-ChildItem $DumpDir -Filter '*.dmp' -ErrorAction SilentlyContinue |
                   Where-Object { $_.LastWriteTime -ge $SweepStart })
    }

    if ($hits.Count -eq 0 -and $dumps.Count -eq 0) {
        Write-Ok '예외·크래시 없음'
        Add-Step 'LogOracle' 'PASS' '히트 0건'
    } else {
        if ($dumps.Count -gt 0) { Write-Bad "크래시 덤프 $($dumps.Count)건" }
        if ($hits.Count -gt 0)  { Write-Bad "로그 히트 $($hits.Count)건" }
        foreach ($h in ($hits | Select-Object -First 10)) {
            Write-Info "$($h.File):$($h.Line)  $($h.Text)"
        }
        Add-Step 'LogOracle' 'FAIL' "로그 히트 $($hits.Count)건 / 덤프 $($dumps.Count)건"
    }

    return [pscustomobject]@{ Hits = $hits; Dumps = $dumps }
}

# -- 8. 리포트 -----------------------------------------------------------------

function Write-Report($oracle, $exitCode) {
    $rp = Join-Path $Out 'report.md'
    $sb = New-Object System.Text.StringBuilder

    $null = $sb.AppendLine('# SPAN 테스트 스윕 리포트')
    $null = $sb.AppendLine()
    $null = $sb.AppendLine("- **시작**: $($SweepStart.ToString('yyyy-MM-dd HH:mm:ss'))")
    $null = $sb.AppendLine("- **소요**: $(((Get-Date) - $SweepStart).ToString('hh\:mm\:ss'))")
    $null = $sb.AppendLine("- **계층**: L1=$L1 L2=$L2 L3=$L3 / Deploy=$Deploy")
    $null = $sb.AppendLine("- **종료 코드**: $exitCode")
    $null = $sb.AppendLine()

    $null = $sb.AppendLine('## 단계')
    $null = $sb.AppendLine()
    $null = $sb.AppendLine('| 단계 | 결과 | 상세 | 누적 |')
    $null = $sb.AppendLine('|---|---|---|---|')
    foreach ($s in $script:Steps) {
        $null = $sb.AppendLine("| $($s.Name) | $($s.Status) | $($s.Detail) | $($s.Elapsed) |")
    }
    $null = $sb.AppendLine()

    foreach ($pair in @(@('L1 단위/통합', 'unit.trx'), @('L2 UI 자동화', 'ui.trx'), @('L3 시각 캡처', 'visual.trx'))) {
        $trx = Join-Path $Out $pair[1]
        if (-not (Test-Path $trx)) { continue }
        $fails = Get-TrxFailures $trx
        if ($fails.Count -eq 0) { continue }
        $null = $sb.AppendLine("## $($pair[0]) 실패 $($fails.Count)건")
        $null = $sb.AppendLine()
        foreach ($f in $fails) {
            $null = $sb.AppendLine("- **$($f.Name)**")
            if ($f.Message) { $null = $sb.AppendLine("  - $($f.Message)") }
        }
        $null = $sb.AppendLine()
    }

    if ($oracle.Dumps.Count -gt 0) {
        $null = $sb.AppendLine("## 크래시 덤프 $($oracle.Dumps.Count)건")
        $null = $sb.AppendLine()
        foreach ($d in $oracle.Dumps) { $null = $sb.AppendLine("- ``$($d.FullName)``") }
        $null = $sb.AppendLine()
    }

    if ($oracle.Hits.Count -gt 0) {
        $null = $sb.AppendLine("## 로그 오라클 히트 $($oracle.Hits.Count)건")
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('| 파일 | 줄 | 패턴 | 내용 |')
        $null = $sb.AppendLine('|---|---|---|---|')
        foreach ($h in ($oracle.Hits | Select-Object -First 50)) {
            $t = $h.Text -replace '\|', '\'
            $null = $sb.AppendLine("| $($h.File) | $($h.Line) | ``$($h.Pattern)`` | $t |")
        }
        $null = $sb.AppendLine()
    }

    $null = $sb.AppendLine('## 산출물')
    $null = $sb.AppendLine()
    foreach ($f in (Get-ChildItem $Out -File | Sort-Object Name)) {
        $null = $sb.AppendLine("- ``$($f.Name)`` ($([int]($f.Length / 1024)) KB)")
    }

    Set-Content -LiteralPath $rp -Value $sb.ToString() -Encoding utf8
    return $rp
}

# -- 메인 ----------------------------------------------------------------------

Write-Host ''
Write-Host '  SPAN 테스트 원샷 스윕' -ForegroundColor White
Write-Host "  $RepoRoot" -ForegroundColor DarkGray

if (-not (Invoke-Preflight)) {
    Write-Host ''
    Write-Bad 'Preflight 실패 - 테스트를 실행하지 않았다'
    exit 3
}

$testFailed = $false

# L1
if ($L1) {
    Write-Head 'L1 - 단위/통합'
    $code = Invoke-TestRun 'L1' $UnitProj 'unit.trx' $Filter
    if ($code -ne 0) { $testFailed = $true }
}

# Deploy
if ($Deploy) {
    if (-not (Invoke-Deploy)) {
        $oracle = Invoke-LogOracle
        $rp = Write-Report $oracle 3
        Write-Host ''
        Write-Bad "배포 실패 - 리포트: $rp"
        exit 3
    }
}

# Launch + L2/L3
if ($L2 -or $L3) {
    if (-not (Start-SpanApp)) {
        $oracle = Invoke-LogOracle
        $rp = Write-Report $oracle 3
        Write-Host ''
        Write-Bad "기동 실패 - 리포트: $rp"
        exit 3
    }

    if (-not $Yes) {
        Write-Host ''
        Write-Warn2 'L2는 포그라운드와 마우스·키보드를 6~15분 점유한다. 지금 손을 떼라.'
        for ($i = 5; $i -gt 0; $i--) {
            Write-Host "  $i..." -NoNewline -ForegroundColor Yellow
            Start-Sleep -Seconds 1
        }
        Write-Host ''
    }

    if ($L2) {
        Write-Head 'L2 - UI 자동화 (FlaUI)'
        $f = $Filter
        if ([string]::IsNullOrWhiteSpace($f)) {
            # 시각 캡처는 언어를 5번 바꾸므로 L3으로 분리한다
            $f = 'FullyQualifiedName!~ScreenshotReviewTests'
        }
        $code = Invoke-TestRun 'L2' $UiProj 'ui.trx' $f
        if ($code -ne 0) { $testFailed = $true }
    }

    if ($L3) {
        Write-Head 'L3 - 시각 검증'
        $code = Invoke-TestRun 'L3' $UiProj 'visual.trx' 'FullyQualifiedName~ScreenshotReviewTests'
        if ($code -ne 0) { $testFailed = $true }

        if ([string]::IsNullOrWhiteSpace($env:ANTHROPIC_API_KEY)) {
            Write-Warn2 'ANTHROPIC_API_KEY 없음 - 모델 판정 생략 (캡처는 완료)'
            Add-Step 'L3-Analyze' 'SKIP' 'API 키 없음'
        } elseif (Test-Path $ShotDir) {
            Write-Info '스크린샷 분석 중'
            & dotnet run --project $AnalyzerProj -- $ShotDir | Tee-Object -FilePath (Join-Path $Out 'visual.analyze.log') | Out-Null
            if ($LASTEXITCODE -eq 0) {
                $src = Join-Path $ShotDir 'review_report.md'
                if (Test-Path $src) { Copy-Item $src (Join-Path $Out 'visual-review.md') -Force }
                Write-Ok '시각 분석 완료 (게이트 아님 - 경고로만 읽을 것)'
                Add-Step 'L3-Analyze' 'PASS' 'visual-review.md'
            } else {
                Write-Warn2 '분석기 실패 - 게이트가 아니므로 계속'
                Add-Step 'L3-Analyze' 'WARN' '분석기 실패'
            }
        }
    }
}

# 오라클 + 리포트
$oracle = Invoke-LogOracle

$exitCode = 0
if ($testFailed) {
    $exitCode = 1
} elseif ($oracle.Hits.Count -gt 0 -or $oracle.Dumps.Count -gt 0) {
    $exitCode = 2
}

$reportPath = Write-Report $oracle $exitCode

Write-Head '결과'
foreach ($s in $script:Steps) {
    $color = 'Green'
    if ($s.Status -eq 'FAIL') { $color = 'Red' }
    if ($s.Status -eq 'WARN' -or $s.Status -eq 'SKIP') { $color = 'Yellow' }
    Write-Host ("  {0,-12} {1,-5} {2}" -f $s.Name, $s.Status, $s.Detail) -ForegroundColor $color
}
Write-Host ''
Write-Host "  리포트: $reportPath" -ForegroundColor White
Write-Host "  종료 코드: $exitCode" -ForegroundColor White
Write-Host ''

exit $exitCode
