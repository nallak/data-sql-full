# =====================================================
# TwoLifeCrew WotLK - ORCHESTRATOR INSTALLER
# Pirate Fleet Edition
#
# Downloads and runs real tested stages 04-05-06
# Usage: powershell -ExecutionPolicy Bypass -File install-wotlk-orchestrator.ps1
# =====================================================

$ErrorActionPreference = "Stop"
$BaseUrl = "https://gitea.com/Eldesan/wotlk-windows-launcher/raw/branch/main"
$tmpDir = "$env:TEMP\wotlk-stages-$(Get-Random)"

function Info($m) { Write-Host "  [INFO] $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "  [OK]   $m" -ForegroundColor Green }
function Warn($m) { Write-Host "  [WARN] $m" -ForegroundColor Yellow }
function Fail($m) { Write-Host "  [FAIL] $m" -ForegroundColor Red }

# Download with escalating-backoff retry - Gitea rate-limits rapid
# sequential requests with 502s, so persistence matters here.
function Get-FileWithRetry {
    param([string]$Uri, [string]$OutFile, [int]$Retries = 5)
    for ($i = 1; $i -le $Retries; $i++) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing -UserAgent "Mozilla/5.0"
            return
        } catch {
            if ($i -eq $Retries) { throw }
            $waitSec = $i * 5
            Warn "Download failed (attempt $i/$Retries) - retrying in ${waitSec}s..."
            Start-Sleep -Seconds $waitSec
        }
    }
}

Write-Host ""
Write-Host "  ================================================" -ForegroundColor Red
Write-Host "   WOTLK ORCHESTRATOR - Pirate Fleet Edition" -ForegroundColor Cyan
Write-Host "  ================================================" -ForegroundColor Red
Write-Host ""

# Admin check
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
           ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Fail "Must run as Administrator"
    exit 1
}

# Create temp directory
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
Info "Working directory: $tmpDir"
Write-Host ""

# Prerequisites: VC++, 7-Zip, Python (MySQL is checked but not auto-installed - too version-sensitive)
Write-Host ""
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host "   Installing Prerequisites..." -ForegroundColor White
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host ""

Info "Checking Visual C++ 2015-2022 Redistributable..."
$vcInstalled = Get-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\X64" -ErrorAction SilentlyContinue
if ($vcInstalled -and $vcInstalled.Installed -eq 1) {
    Ok "Visual C++ Redistributable already installed (v$($vcInstalled.Version))"
} else {
    Info "Not found - downloading and installing..."
    try {
        $vcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe"
        $vcRedistPath = "$env:TEMP\vc_redist.x64.exe"
        
        Invoke-WebRequest -Uri $vcRedistUrl -OutFile $vcRedistPath -UseBasicParsing
        Ok "Downloaded"
        
        Info "Installing..."
        & $vcRedistPath /install /quiet /norestart | Out-Null
        $global:LASTEXITCODE = 0
        Ok "Visual C++ Redistributable installed"
        
        Remove-Item -Path $vcRedistPath -Force -ErrorAction SilentlyContinue
    } catch {
        Warn "VC++ install failed (may already be installed): $_"
    }
}

Write-Host ""

Write-Host ""

# -- Python (needed for LLM bridge venv in stage 06) ------------------------
Info "Checking Python..."
function Find-RealPython {
    $paths = @(
        "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe",
        "$env:LOCALAPPDATA\Programs\Python\Python313\python.exe",
        "$env:LOCALAPPDATA\Programs\Python\Python311\python.exe",
        "C:\Python312\python.exe",
        "C:\Python313\python.exe",
        "C:\Python311\python.exe",
        "C:\Program Files\Python312\python.exe",
        "C:\Program Files\Python313\python.exe",
        "C:\Program Files\Python311\python.exe"
    )
    foreach ($p in $paths) {
        if (Test-Path $p) { return $p }
    }
    # Fallback: glob search in case of an unlisted version
    $found = Get-ChildItem "C:\Program Files\Python3*\python.exe" -ErrorAction SilentlyContinue
    if ($found) { return $found[0].FullName }
    return $null
}

$pythonExe = Find-RealPython
if ($pythonExe) {
    Ok "Python already installed: $pythonExe"
} else {
    Info "Installing Python from python.org (skipping winget - unreliable on some VMs)..."
    try {
        $pyInstaller = "$env:TEMP\python-installer.exe"
        Invoke-WebRequest -Uri "https://www.python.org/ftp/python/3.12.7/python-3.12.7-amd64.exe" -OutFile $pyInstaller -UseBasicParsing
        Start-Process -FilePath $pyInstaller -ArgumentList "/quiet InstallAllUsers=1 PrependPath=1 Include_test=0" -Wait
        Start-Sleep -Seconds 10
        Remove-Item $pyInstaller -Force -ErrorAction SilentlyContinue
        $pythonExe = Find-RealPython
    } catch {
        Warn "Direct python.org install failed: $_"
    }

    if ($pythonExe) {
        Ok "Python installed: $pythonExe"
    } else {
        Warn "Python install did not stick - stage 06 will retry, or install manually from python.org"
    }
}

Write-Host ""

# -- MySQL check only (version-sensitive, not auto-installed) ----------------
Info "Checking MySQL..."
$mysqlExe = (Get-Command mysql -ErrorAction SilentlyContinue).Source
if (-not $mysqlExe) {
    $mysqlBase = Get-ChildItem -Path "C:\Program Files\MySQL" -Directory -Filter "MySQL Server *" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($mysqlBase -and (Test-Path "$($mysqlBase.FullName)\bin\mysql.exe")) {
        $mysqlExe = "$($mysqlBase.FullName)\bin\mysql.exe"
    }
}
if ($mysqlExe) {
    Ok "MySQL found: $mysqlExe"
} else {
    Fail "MySQL not found - install MySQL Server manually before continuing"
    Fail "Download from: https://dev.mysql.com/downloads/mysql/"
    exit 1
}

Write-Host ""

# Now download and run the stages

$stages = @(
    "11-download-precompiled.ps1",
    "04-setup-database.ps1",
    "05-ollama-setup.ps1",
    "06-llm-bridge-setup.ps1"
)

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    
    foreach ($stage in $stages) {
        $url = "$BaseUrl/$stage"
        $path = Join-Path $tmpDir $stage
        Info "Downloading $stage..."
        Write-Host "    URL: $url"
        try {
            Get-FileWithRetry -Uri $url -OutFile $path
            Ok "Downloaded"
        } catch {
            Fail "Failed to download $stage : $_"
            exit 1
        }
        Start-Sleep -Milliseconds 500
    }
} catch {
    Fail "Download failed: $_"
    exit 1
}

Write-Host ""

# Stage 2: Run stages in sequence
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host "   Running Stages 04-05-06..." -ForegroundColor White
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host ""

foreach ($stage in $stages) {
    $path = Join-Path $tmpDir $stage
    Info "Running $stage..."
    Write-Host ""
    $global:LASTEXITCODE = 0
    & $path
    $stageExitCode = $LASTEXITCODE
    Write-Host ""
    
    if ($stageExitCode -ne 0) {
        Fail "$stage FAILED (exit code $stageExitCode) - stopping here"
        Fail "Fix the issue above, then re-run the orchestrator"
        exit 1
    }
    
    Ok "$stage complete"
    
    # Wait for file operations to settle before next stage
    if ($stage -eq "11-download-precompiled.ps1") {
        Info "Waiting for extraction to complete..."
        Start-Sleep -Seconds 5
    }
    
    Write-Host ""
}

# Cleanup
Info "Cleaning up..."
Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
Ok "Done"

# -- Build WOTLK-Menu.exe directly into the install folder -------------------
Write-Host ""
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host "   Building WOTLK-Menu.exe" -ForegroundColor White
Write-Host "  ================================================" -ForegroundColor Cyan
Write-Host ""

$InstallDir = "C:\Azerothcore"
try {
    $menuCsUrl    = "$BaseUrl/wotlk-menu.cs"
    $menuBuildUrl = "$BaseUrl/build-wotlk-menu.ps1"
    $menuCsPath   = "$InstallDir\wotlk-menu.cs"
    $menuBuildPath = "$InstallDir\build-wotlk-menu.ps1"

    Info "Downloading menu source..."
    Get-FileWithRetry -Uri $menuCsUrl -OutFile $menuCsPath
    Get-FileWithRetry -Uri $menuBuildUrl -OutFile $menuBuildPath
    Ok "Downloaded"

    Info "Building..."
    Push-Location $InstallDir
    powershell -ExecutionPolicy Bypass -File $menuBuildPath
    Pop-Location

    if (Test-Path "$InstallDir\WOTLK-Menu.exe") {
        Ok "WOTLK-Menu.exe built successfully at $InstallDir\WOTLK-Menu.exe"
    } else {
        Warn "Menu build did not produce an exe - check output above"
    }
} catch {
    Warn "Menu build step failed: $_"
    Warn "You can build it manually later with build-wotlk-menu.ps1"
}

Write-Host ""
Write-Host "  ================================================" -ForegroundColor Green
Write-Host "   ALL STAGES COMPLETE - Fair winds captain!" -ForegroundColor Green
Write-Host "  ================================================" -ForegroundColor Green
Write-Host ""
