param(
    [string]$Configuration = "Release",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "artifacts\publish\win-x86"
$InstallerOutDir = Join-Path $RepoRoot "artifacts\installer"

function New-DumbTraderInstaller {
    param([string]$Compiler, [string]$AppVersion, [string]$OutputDir)

    $scriptFile = Join-Path $PSScriptRoot "DumbTrader.iss"
    $name = "DumbTraderSetup-$AppVersion-win-x86.exe"
    $final = Join-Path $OutputDir $name
    $artifacts = Split-Path -Parent $OutputDir
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        # Keep ISCC's resource edits separate from any previously published installer.
        $stage = Join-Path $artifacts ("inno-" + [guid]::NewGuid().ToString("N"))
        $work = New-Item -ItemType Directory -Path $stage
        try {
            $resourceError = $false
            $previousPreference = $ErrorActionPreference
            try {
                # Windows PowerShell 5.1 treats redirected native stderr as error records.
                $ErrorActionPreference = "Continue"
                & $Compiler "/DAppVersion=$AppVersion" "/O$stage" $scriptFile 2>&1 | ForEach-Object {
                    if ("$_" -match 'EndUpdateResource') { $resourceError = $true }
                    Write-Host "$_"
                }
                $code = $LASTEXITCODE
            } finally {
                $ErrorActionPreference = $previousPreference
            }

            if ($code -ne 0) {
                if ($code -eq 2 -and $resourceError -and $attempt -lt 3) {
                    Write-Warning "Inno Setup could not update resources. Retrying in a new folder (next attempt $($attempt + 1)/3)."
                    Start-Sleep -Seconds $attempt
                    continue
                }
                throw "Inno Setup build failed with exit code $code (attempt $attempt)."
            }

            $setup = Get-Item -LiteralPath (Join-Path $stage $name)
            if ($setup.Length -eq 0) { throw "Empty installer: $($setup.FullName)" }

            # Same-volume replacement preserves the previous setup if publishing is blocked.
            for ($retry = 0; ; $retry++) {
                try {
                    if ([IO.File]::Exists($final)) {
                        [IO.File]::Replace($setup.FullName, $final, [System.Management.Automation.Language.NullString]::Value)
                    } else {
                        [IO.File]::Move($setup.FullName, $final)
                    }
                    Write-Host "Installer created: $final" -ForegroundColor Green
                    return
                } catch [IO.IOException], [UnauthorizedAccessException] {
                    if ($retry -ge 10) { throw }
                    Start-Sleep -Milliseconds 250
                }
            }
        } finally {
            if ($work.Parent.FullName -eq $artifacts -and $work.Name -match '^inno-[0-9a-f]{32}$') {
                try { Remove-Item -LiteralPath $work.FullName -Recurse -Force }
                catch { Write-Warning "Could not clean up staging folder '$stage': $_" }
            }
        }
    }
}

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
        New-DumbTraderInstaller -Compiler $iscc -AppVersion $Version -OutputDir $InstallerOutDir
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
