# =====================================================
# TwoLifeCrew WotLK - REPACK BUILDER (migration edition)
# Pirate Fleet Edition
#
# Run this ON THE WORKING SERVER MACHINE. It migrates the
# live databases out of system MySQL into the portable
# MariaDB bundled under C:\Azerothcore, recreates the acore
# user natively, bundles the VC++ redistributable, and zips
# the whole install to the Desktop as a standalone repack.
#
# Player experience afterwards:
#   unpack -> WOTLK-Menu -> Start MariaDB -> Start World ->
#   Start Auth -> (optional) Install AI Chat -> play.
#
# Run as Administrator.
# =====================================================

$ErrorActionPreference = "Stop"

# -- Paths --------------------------------------------------------------
$InstallDir   = "C:\Azerothcore"
$ConfigsDir   = "$InstallDir\configs"
$ModulesDir   = "$ConfigsDir\modules"
$MariaDir     = "$InstallDir\mariadb"
$MariaBin     = "$MariaDir\bin"
$MariaDataDir = "$MariaDir\data"
$MariaIni     = "$MariaDir\my.ini"
$RedistDir    = "$InstallDir\redist"

# Portable MariaDB client + server (version-matched to the target).
$MariaExe    = "$MariaBin\mariadb.exe"
$MariaDump   = "$MariaBin\mariadb-dump.exe"
$MariaDbd    = "$MariaBin\mariadbd.exe"
$MariaAdmin  = "$MariaBin\mariadb-admin.exe"

# System MySQL 9.7 (the migration SOURCE).
$MySqlBase   = "C:\Program Files\MySQL\MySQL Server 9.7"
$MySqlExe    = "$MySqlBase\bin\mysql.exe"

# Migration working area + output.
$DumpDir     = "$env:TEMP\wotlk-migrate-$(Get-Random)"
$DesktopDir  = [Environment]::GetFolderPath("Desktop")
$RepackName  = "WOTLK-LLM-Repack"
$RepackZip   = "$DesktopDir\$RepackName.zip"

# The four AzerothCore databases + the acore login (from the live server).
$Databases   = @("acore_auth", "acore_world", "acore_characters", "acore_playerbots")
$AcoreUser   = "acore"
$AcorePass   = "5m0k3r"   # current password; menu can change it later

function Info($m) { Write-Host "  [INFO] $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "  [OK]   $m" -ForegroundColor Green }
function Warn($m) { Write-Host "  [WARN] $m" -ForegroundColor Yellow }
function Fail($m) { Write-Host "  [FAIL] $m" -ForegroundColor Red }
function Section($m) {
    Write-Host ""
    Write-Host "  ====================================================" -ForegroundColor Red
    Write-Host "       $m" -ForegroundColor Red
    Write-Host "  ====================================================" -ForegroundColor Red
    Write-Host ""
}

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

# Wait for something to answer on 127.0.0.1:3306 (or the reverse).
function Wait-Port3306 {
    param([bool]$WantOpen, [int]$TimeoutSec = 20)
    for ($i = 0; $i -lt $TimeoutSec; $i++) {
        $open = $false
        try {
            $c = New-Object System.Net.Sockets.TcpClient
            $ar = $c.BeginConnect("127.0.0.1", 3306, $null, $null)
            $open = $ar.AsyncWaitHandle.WaitOne(800)
            if ($open) { try { $c.EndConnect($ar) } catch { $open = $false } }
            $c.Close()
        } catch { $open = $false }
        if ($open -eq $WantOpen) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

Section "WOTLK LLM Repack Builder"

# -- 0. Preflight -------------------------------------------------------
if (-not (Test-Path "$InstallDir\worldserver.exe")) {
    Fail "worldserver.exe not found at $InstallDir - run this on the working install"
    exit 1
}
if (-not (Test-Path $MySqlExe)) {
    Fail "System MySQL client not found at $MySqlExe"
    exit 1
}
if (-not (Test-Path $MariaDbd)) {
    Fail "Portable MariaDB not found at $MariaDbd - bundle it under $MariaDir first"
    exit 1
}
if (-not (Test-Path "$MariaDataDir\mysql")) {
    Warn "MariaDB data dir may not be initialized yet - will init if needed"
}
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Path $DumpDir -Force | Out-Null
Info "Migration workspace: $DumpDir"

# Ask for the MySQL root password (dump source). Default to the known one.
Write-Host ""
Write-Host "  MySQL 9.7 root password is needed to dump the live databases."
$rootSecure = Read-Host "  MySQL root password (press Enter to use the default)" -AsSecureString
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($rootSecure)
$MySqlRootPass = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
if ([string]::IsNullOrEmpty($MySqlRootPass)) { $MySqlRootPass = "5m0k3r" }

# -- 1. Make sure MySQL is the one on 3306 for the dump -----------------
Section "Step 1: Verify MySQL is serving on 3306"
# If MariaDB happens to be running, stop it so MySQL owns the port.
if (Get-Process mariadbd -ErrorAction SilentlyContinue) {
    Info "Portable MariaDB is running - stopping it so MySQL can serve the dump..."
    & $MariaAdmin --defaults-file="$MariaIni" -u root shutdown 2>$null
    Wait-Port3306 -WantOpen $false -TimeoutSec 15 | Out-Null
}
# Start the MySQL service if it isn't up.
$mysqlSvc = Get-Service | Where-Object { $_.Name -like "*mysql*" } | Select-Object -First 1
if ($mysqlSvc -and $mysqlSvc.Status -ne "Running") {
    Info "Starting MySQL service ($($mysqlSvc.Name))..."
    Start-Service $mysqlSvc.Name
    Start-Sleep -Seconds 3
}
if (-not (Wait-Port3306 -WantOpen $true -TimeoutSec 15)) {
    Fail "Nothing answering on 3306 - is MySQL running?"
    exit 1
}
# Prove we can authenticate as root before dumping.
$testOut = & $MySqlExe -u root "-p$MySqlRootPass" -e "SELECT 1;" 2>&1
if ($LASTEXITCODE -ne 0) {
    Fail "MySQL root login failed - check the password"
    Write-Host $testOut
    exit 1
}
Ok "MySQL 9.7 reachable and root login works"

# -- 2. Dump the four databases -----------------------------------------
Section "Step 2: Dump databases from MySQL 9.7"
# mariadb-dump (from the portable MariaDB toolkit) is version-aware and
# produces output MariaDB will re-import more cleanly than mysqldump 9.x.
# --compatible / charset flags reduce the MySQL-9-only syntax that MariaDB
# 10.6 would otherwise reject.
foreach ($db in $Databases) {
    $outFile = "$DumpDir\$db.sql"
    Info "Dumping $db..."
    & $MariaDump `
        -u root "-p$MySqlRootPass" `
        --host=127.0.0.1 --port=3306 `
        --single-transaction --quick --routines --triggers --events `
        --default-character-set=utf8mb4 `
        --skip-lock-tables `
        --databases $db `
        --result-file="$outFile" 2>&1 | ForEach-Object {
            if ($_ -match "ERROR|error") { Warn $_ }
        }
    if (-not (Test-Path $outFile) -or (Get-Item $outFile).Length -eq 0) {
        Fail "Dump of $db failed or produced an empty file"
        exit 1
    }
    $mb = [math]::Round((Get-Item $outFile).Length / 1MB, 1)
    Ok "$db dumped ($mb MB)"
}

# -- 3. Sanitize dumps for MariaDB 10.6 ---------------------------------
Section "Step 3: Sanitize dumps (MySQL 9 -> MariaDB 10.6)"
# MySQL 9 emits collations/charsets and a few session tweaks MariaDB 10.6
# doesn't recognise. Rewrite the known offenders so the import doesn't choke.
$replacements = @(
    @("utf8mb4_0900_ai_ci", "utf8mb4_general_ci"),
    @("utf8mb4_0900_as_ci", "utf8mb4_general_ci"),
    @("utf8mb4_0900_as_cs", "utf8mb4_general_ci"),
    @("utf8mb3", "utf8"),
    @("COLLATE=utf8mb4_0900_ai_ci", "COLLATE=utf8mb4_general_ci")
)
foreach ($db in $Databases) {
    $f = "$DumpDir\$db.sql"
    Info "Sanitizing $db.sql..."
    $content = Get-Content -Path $f -Raw
    foreach ($r in $replacements) {
        $content = $content -replace [regex]::Escape($r[0]), $r[1]
    }
    # Strip MySQL-8/9-only session var lines that MariaDB rejects outright.
    $content = $content -replace '(?m)^\s*SET\s+@@GLOBAL\.GTID_PURGED.*$', ''
    $content = $content -replace '(?m)^\s*SET\s+@MYSQLDUMP_TEMP_LOG_BIN.*$', ''
    Set-Content -Path $f -Value $content -Encoding UTF8
    Ok "$db.sql sanitized"
}

# -- 4. Swap engines: stop MySQL, start portable MariaDB ----------------
Section "Step 4: Swap to portable MariaDB on 3306"
if ($mysqlSvc) {
    Info "Stopping MySQL service so MariaDB can take 3306..."
    Stop-Service $mysqlSvc.Name -Force
    Wait-Port3306 -WantOpen $false -TimeoutSec 20 | Out-Null
}
# Initialize the MariaDB data dir if it has no system schema yet.
if (-not (Test-Path "$MariaDataDir\mysql")) {
    Info "Initializing MariaDB data directory..."
    & "$MariaBin\mariadb-install-db.exe" --datadir="$MariaDataDir" 2>&1 | Out-Null
}
Info "Starting portable MariaDB..."
Start-Process -FilePath $MariaDbd -ArgumentList "--defaults-file=`"$MariaIni`"", "--datadir=`"$MariaDataDir`"" -WindowStyle Hidden
if (-not (Wait-Port3306 -WantOpen $true -TimeoutSec 20)) {
    Fail "Portable MariaDB did not come up on 3306"
    exit 1
}
Ok "Portable MariaDB serving on 3306"

# -- 5. Create databases + recreate acore user natively -----------------
Section "Step 5: Create databases + acore user in MariaDB"
# MariaDB root from a fresh install typically has no password over the
# local socket, so we connect as root with no password here.
$createSql = @"
CREATE DATABASE IF NOT EXISTS acore_auth;
CREATE DATABASE IF NOT EXISTS acore_world;
CREATE DATABASE IF NOT EXISTS acore_characters;
CREATE DATABASE IF NOT EXISTS acore_playerbots;
CREATE USER IF NOT EXISTS '$AcoreUser'@'localhost' IDENTIFIED BY '$AcorePass';
GRANT ALL PRIVILEGES ON acore_auth.*        TO '$AcoreUser'@'localhost';
GRANT ALL PRIVILEGES ON acore_world.*       TO '$AcoreUser'@'localhost';
GRANT ALL PRIVILEGES ON acore_characters.*  TO '$AcoreUser'@'localhost';
GRANT ALL PRIVILEGES ON acore_playerbots.*  TO '$AcoreUser'@'localhost';
FLUSH PRIVILEGES;
"@
$createFile = "$DumpDir\_create.sql"
Set-Content -Path $createFile -Value $createSql -Encoding UTF8
Get-Content $createFile | & $MariaExe -u root 2>&1 | ForEach-Object { if ($_ -match "ERROR") { Warn $_ } }
Ok "Databases + acore user created in MariaDB"

# -- 6. Import the sanitized dumps --------------------------------------
Section "Step 6: Import data into MariaDB"
foreach ($db in $Databases) {
    $f = "$DumpDir\$db.sql"
    Info "Importing $db (this can take a while for world data)..."
    # Capture stderr so a bad line shows up instead of failing silently.
    $errFile = "$DumpDir\$db.import.err"
    Get-Content $f | & $MariaExe -u root 2>$errFile
    $errText = ""
    if (Test-Path $errFile) { $errText = (Get-Content $errFile -Raw) }
    if ($errText -match "ERROR") {
        Warn "Import of $db reported errors:"
        Write-Host $errText
        Warn "Continuing - review the errors above; some may be harmless"
    } else {
        Ok "$db imported cleanly"
    }
}

# -- 7. Verify -----------------------------------------------------------
Section "Step 7: Verify migration"
# acore login works?
$verify = & $MariaExe -u $AcoreUser "-p$AcorePass" -e "SHOW DATABASES;" 2>&1
if ($LASTEXITCODE -ne 0) {
    Fail "acore login to MariaDB failed after migration"
    Write-Host $verify
    exit 1
}
Ok "acore can log into MariaDB"
# Sanity row counts on a couple of known tables.
$worldCount = & $MariaExe -u root -N -e "SELECT COUNT(*) FROM acore_world.creature_template;" 2>$null
$authCount  = & $MariaExe -u root -N -e "SELECT COUNT(*) FROM acore_auth.account;" 2>$null
Info "acore_world.creature_template rows: $worldCount"
Info "acore_auth.account rows: $authCount"
if ([int]$worldCount -gt 0) { Ok "World data present" } else { Warn "creature_template is empty - check the world import" }

# -- 8. Bundle VC++ redistributable -------------------------------------
Section "Step 8: Bundle VC++ redistributable"
New-Item -ItemType Directory -Path $RedistDir -Force | Out-Null
$vcPath = "$RedistDir\vc_redist.x64.exe"
if (-not (Test-Path $vcPath)) {
    Info "Downloading VC++ 2015-2022 redistributable..."
    Get-FileWithRetry -Uri "https://aka.ms/vs/17/release/vc_redist.x64.exe" -OutFile $vcPath
}
Ok "VC++ redist bundled at redist\vc_redist.x64.exe"
# A first-run helper the player can run (or the launcher calls) that only
# installs VC++ if it's missing, so bare machines get the runtime.
$firstRun = @"
@echo off
REM First-run: install VC++ runtime only if not already present.
reg query "HKLM\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\X64" /v Installed >nul 2>&1
if %errorlevel%==0 (
    echo VC++ runtime already present.
) else (
    echo Installing VC++ runtime...
    "%~dp0redist\vc_redist.x64.exe" /install /quiet /norestart
)
"@
Set-Content -Path "$InstallDir\first-run-setup.bat" -Value $firstRun -Encoding ASCII
Ok "first-run-setup.bat written"

# -- 9. Stop MariaDB before zipping (clean, unlocked files) -------------
Section "Step 9: Stop MariaDB for a clean snapshot"
& $MariaAdmin --defaults-file="$MariaIni" -u root shutdown 2>$null
Wait-Port3306 -WantOpen $false -TimeoutSec 20 | Out-Null
Ok "MariaDB stopped - data files unlocked for archiving"

# -- 10. Zip the whole install to the Desktop ---------------------------
Section "Step 10: Build the repack zip"
if (Test-Path $RepackZip) {
    Warn "Existing $RepackName.zip found - removing"
    Remove-Item $RepackZip -Force
}
Info "Compressing $InstallDir -> $RepackZip"
Info "(This is large and can take several minutes.)"
# Compress-Archive is pure PowerShell (no 7-Zip dependency on the target).
Compress-Archive -Path "$InstallDir\*" -DestinationPath $RepackZip -CompressionLevel Optimal
if (Test-Path $RepackZip) {
    $zipGb = [math]::Round((Get-Item $RepackZip).Length / 1GB, 2)
    Ok "Repack built: $RepackZip ($zipGb GB)"
} else {
    Fail "Zip was not created"
    exit 1
}

# -- Cleanup + summary --------------------------------------------------
Remove-Item $DumpDir -Recurse -Force -ErrorAction SilentlyContinue

Section "DONE - Fair winds captain!"
Write-Host "  Standalone repack ready on your Desktop:" -ForegroundColor Green
Write-Host "    $RepackZip" -ForegroundColor White
Write-Host ""
Write-Host "  Player flow after unzipping:" -ForegroundColor Cyan
Write-Host "    1) Run first-run-setup.bat once (installs VC++ if needed)"
Write-Host "    2) Open WOTLK-Menu.exe"
Write-Host "    3) Start MariaDB -> Start World -> Start Auth"
Write-Host "    4) (optional) Install AI Chat, then Start Ollama + LLM bridge"
Write-Host ""
Write-Host "  Note: the acore DB password is baked as '$AcorePass'." -ForegroundColor DarkGray
Write-Host "  Use the menu's Change-password option to set your own before shipping." -ForegroundColor DarkGray
Write-Host ""
