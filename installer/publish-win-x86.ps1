param(
    [string]$Configuration = "Release",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "artifacts\publish\win-x86"
$InstallerOutDir = Join-Path $RepoRoot "artifacts\installer"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content -Path $propsPath -Raw -Encoding UTF8
        $versionNode = $propsXml.SelectSingleNode("/Project/PropertyGroup/Version")
        if ($null -ne $versionNode -and -not [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
            $Version = $versionNode.InnerText.Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Directory.Build.props에서 <Version>을 읽지 못했습니다. -Version 파라미터를 지정하거나 Directory.Build.props를 확인하세요."
    }
}
Write-Host "Target Version: $Version" -ForegroundColor Cyan

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "Visual Studio Installer(vswhere.exe)를 찾을 수 없습니다."
}

$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) {
    throw "MSBuild.exe를 찾을 수 없습니다."
}

Write-Host "Using MSBuild: $msbuild" -ForegroundColor Cyan

Push-Location $RepoRoot
try {
    if (Test-Path $PublishDir) {
        Remove-Item -Path $PublishDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null
    New-Item -ItemType Directory -Force -Path $InstallerOutDir | Out-Null

    Write-Host "1/3 Building solution ($Configuration, v$Version)..." -ForegroundColor Cyan
    & $msbuild "DumbTrader.sln" /p:Configuration=$Configuration /p:Version=$Version /m /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) { throw "Solution build failed with exit code $LASTEXITCODE" }

    Write-Host "2/3 Publishing DumbTrader (win-x86, self-contained, v$Version)..." -ForegroundColor Cyan
    & $msbuild "DumbTrader.csproj" `
        /restore `
        /t:Publish `
        /p:Configuration=$Configuration `
        /p:Platform=AnyCPU `
        /p:Version=$Version `
        /p:RuntimeIdentifier=win-x86 `
        /p:SelfContained=true `
        /p:PublishDir="$PublishDir\" `
        /p:PublishSingleFile=false `
        /m /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE" }

    $required = @(
        "DumbTrader.exe",
        "McpHost\DumbTrader.McpHost.exe",
        "Res\broker-tr-inventory.json",
        "strategy\supervisor\catalog.json",
        "Assets\splash.png"
    )
    foreach ($rel in $required) {
        $full = Join-Path $PublishDir $rel
        if (-not (Test-Path $full)) {
            throw "필수 배포 파일이 누락되었습니다: $full"
        }
    }
    Write-Host "Publish verified: $PublishDir" -ForegroundColor Green

    $isccCandidates = @()
    $cmdIscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmdIscc) { $isccCandidates += $cmdIscc.Source }
    foreach ($ver in @("7", "6")) {
        foreach ($rp in @(
            "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup ${ver}_is1",
            "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup ${ver}_is1",
            "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup ${ver}_is1"
        )) {
            if (Test-Path $rp) {
                $loc = (Get-ItemProperty $rp -ErrorAction SilentlyContinue).InstallLocation
                if ($loc) { $isccCandidates += (Join-Path $loc "ISCC.exe") }
            }
        }
        foreach ($drive in @("C:", "D:")) {
            $isccCandidates += (Join-Path "$drive\Program Files (x86)\Inno Setup $ver" "ISCC.exe")
            $isccCandidates += (Join-Path "$drive\Program Files\Inno Setup $ver" "ISCC.exe")
        }
        $isccCandidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup $ver\ISCC.exe")
    }
    $iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if ($iscc) {
        Write-Host "3/3 Compiling Inno Setup installer ($iscc)..." -ForegroundColor Cyan
        & $iscc "/DAppVersion=$Version" (Join-Path $PSScriptRoot "DumbTrader.iss")
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup build failed with exit code $LASTEXITCODE" }
        Write-Host "Installer created in: $InstallerOutDir" -ForegroundColor Green
    }
    else {
        Write-Host "3/3 Inno Setup 6(ISCC.exe)가 설치되어 있지 않아 인스톨러 컴파일은 건너뛰었습니다." -ForegroundColor Yellow
        Write-Host "    Inno Setup 6 설치 후 다음 명령으로 패키지를 생성하세요:" -ForegroundColor Yellow
        Write-Host "    ISCC.exe /DAppVersion=$Version `"$PSScriptRoot\DumbTrader.iss`"" -ForegroundColor Gray
    }
}
finally {
    Pop-Location
}
