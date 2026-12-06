$ErrorActionPreference = "Stop"

function Find-CodexExecutable {
    $cmd = Get-Command "codex.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $npmVendor = Join-Path $env:APPDATA "npm\node_modules\@openai\codex\node_modules\@openai"
    if (Test-Path $npmVendor) {
        $found = Get-ChildItem -Path $npmVendor -Filter "codex.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Refresh-UserPath {
    $machinePath = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $env:Path = "$machinePath;$userPath"
}

Write-Host "=== DumbTrader: Codex CLI 환경 확인 ===" -ForegroundColor Cyan
$codexPath = Find-CodexExecutable

if (-not $codexPath) {
    Write-Host "Codex CLI가 설치되어 있지 않습니다. 자동 설치를 시작합니다..." -ForegroundColor Yellow

    $npmCmd = Get-Command "npm.cmd" -ErrorAction SilentlyContinue
    if (-not $npmCmd) {
        $winget = Get-Command "winget.exe" -ErrorAction SilentlyContinue
        if (-not $winget) {
            Write-Host "[안내] Node.js 및 winget이 없어 자동 설치를 진행할 수 없습니다." -ForegroundColor Red
            Write-Host "https://nodejs.org 에서 Node.js LTS를 설치한 뒤 아래 명령을 실행하세요:" -ForegroundColor Yellow
            Write-Host "  npm install -g @openai/codex" -ForegroundColor White
            Read-Host "계속하려면 Enter를 누르세요"
            exit 1
        }

        Write-Host "Node.js LTS를 winget으로 설치하는 중..." -ForegroundColor Cyan
        & $winget.Source install -e --id OpenJS.NodeJS.LTS --accept-package-agreements --accept-source-agreements
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Node.js 설치에 실패했습니다. 수동으로 Node.js를 설치해 주세요." -ForegroundColor Red
            Read-Host "계속하려면 Enter를 누르세요"
            exit 1
        }
        Refresh-UserPath
        $npmCmd = Get-Command "npm.cmd" -ErrorAction SilentlyContinue
        if (-not $npmCmd) {
            $defaultNode = Join-Path $env:ProgramFiles "nodejs\npm.cmd"
            if (Test-Path $defaultNode) { $npmCmd = Get-Item $defaultNode }
        }
    }

    if (-not $npmCmd) {
        Write-Host "npm.cmd를 찾을 수 없습니다. 새 터미널에서 'npm install -g @openai/codex'를 실행해 주세요." -ForegroundColor Red
        Read-Host "계속하려면 Enter를 누르세요"
        exit 1
    }

    Write-Host "@openai/codex 패키지를 전역 설치하는 중..." -ForegroundColor Cyan
    & $npmCmd.FullName install -g @openai/codex
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Codex CLI 설치에 실패했습니다." -ForegroundColor Red
        Read-Host "계속하려면 Enter를 누르세요"
        exit 1
    }

    Refresh-UserPath
    $codexPath = Find-CodexExecutable
}

if (-not $codexPath) {
    Write-Host "Codex CLI 실행 파일을 찾지 못했습니다. 터미널을 다시 열고 'npm install -g @openai/codex'를 확인해 주세요." -ForegroundColor Red
    Read-Host "계속하려면 Enter를 누르세요"
    exit 1
}

Write-Host "Codex CLI 확인됨: $codexPath" -ForegroundColor Green

$loggedIn = $false
try {
    & $codexPath login status *> $null
    if ($LASTEXITCODE -eq 0) { $loggedIn = $true }
}
catch {
    $loggedIn = $false
}

if (-not $loggedIn) {
    Write-Host ""
    Write-Host "[중요] Codex CLI 인증(로그인)이 필요합니다." -ForegroundColor Yellow
    Write-Host "AI 운용 기능을 사용하려면 OpenAI 계정으로 'codex login'을 1회 완료해야 합니다." -ForegroundColor White
    $answer = Read-Host "지금 브라우저로 'codex login'을 진행할까요? (Y/n)"
    if ($answer -eq "" -or $answer -match "^[Yy]") {
        & $codexPath login
    }
    else {
        Write-Host "나중에 터미널에서 'codex login' 명령으로 로그인할 수 있습니다." -ForegroundColor Yellow
    }
}
else {
    Write-Host "Codex CLI 로그인이 이미 완료되어 있습니다." -ForegroundColor Green
}
