# AlarmReceiver als Windows-Dienst installieren oder aktualisieren.
#
# Aufruf in einer PowerShell als Administrator im Ordner der Windows-Veröffentlichung
# (dotnet publish ... -r win-x64 --self-contained), alternativ per Doppelklick auf deploy\windows\install.cmd:
#   .\deploy\windows\install.ps1                  Installation bzw. Update
#   .\deploy\windows\install.ps1 -Rollback        vorherige Programmversion wiederherstellen
#   .\deploy\windows\install.ps1 -NoFirewall      keine Firewall-Regeln anlegen
#   .\deploy\windows\install.ps1 -InstallDir D:\AlarmReceiver   anderer Programmordner (nur bei Neuinstallation)
[CmdletBinding()]
param(
    [switch]$Rollback,
    [switch]$NoFirewall,
    [string]$InstallDir
)

$ErrorActionPreference = 'Stop'
$Service = 'AlarmReceiver'
$HealthUrl = if ($env:HEALTH_URL) { $env:HEALTH_URL } else { 'http://127.0.0.1:5080/health' }
$Src = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

function Info([string]$text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }
function Fail([string]$text) { Write-Host "FEHLER: $text" -ForegroundColor Red; exit 1 }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail 'Bitte in einer PowerShell als Administrator ausführen.'
}

# Programmordner eines vorhandenen Dienstes (Pfad der EXE aus der Dienstkonfiguration).
function Get-ServiceDir {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$Service'" -ErrorAction SilentlyContinue
    if (-not $svc) { return $null }
    $exe = $svc.PathName.Trim()
    if ($exe.StartsWith('"')) { $exe = $exe.Substring(1, $exe.IndexOf('"', 1) - 1) } else { $exe = ($exe -split ' ')[0] }
    return Split-Path $exe -Parent
}

# Wartet, bis der Dienst läuft und /health antwortet (200 gesund/eingeschränkt, 503 ungesund, aber gestartet;
# 404 = ältere Version ohne /health nach -Rollback).
function Wait-Healthy {
    for ($i = 0; $i -lt 60; $i++) {
        if ((Get-Service $Service).Status -eq 'Running') {
            try {
                Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 5 | Out-Null
                return $true
            } catch {
                $code = $null
                if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
                if ($code -in 404, 503) { return $true }
            }
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Stop-AlarmReceiver {
    $svc = Get-Service $Service -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') {
        Stop-Service $Service -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
}

$existingDir = Get-ServiceDir

if ($Rollback) {
    if (-not $existingDir) { Fail "Dienst $Service ist nicht installiert." }
    if (-not (Test-Path "$existingDir.prev")) { Fail "Keine vorherige Version in $existingDir.prev." }
    Info 'Vorherige Programmversion wiederherstellen'
    Stop-AlarmReceiver
    if (Test-Path "$existingDir.failed") { Remove-Item "$existingDir.failed" -Recurse -Force }
    Move-Item $existingDir "$existingDir.failed"
    Move-Item "$existingDir.prev" $existingDir
    $dataDir = Join-Path $env:ProgramData 'AlarmReceiver'
    Write-Host "Hinweis: Hat die neue Version die Datenbank migriert, liegt die Sicherung davor in $dataDir\backups."
    Write-Host 'Ältere Versionen können die migrierte Datenbank eventuell nicht lesen; dann die Sicherung als'
    Write-Host "$dataDir\alarmreceiver.db zurückspielen (Dienst gestoppt, -wal/-shm entfernen)."
    Start-Service $Service
    if (-not (Wait-Healthy)) { Fail 'Dienst startet nicht: Ereignisanzeige → Windows-Protokolle → Anwendung, Quelle AlarmReceiver.' }
    Write-Host 'Dienst läuft wieder.'
    exit 0
}

if (-not (Test-Path (Join-Path $Src 'AlarmReceiver.exe'))) {
    Fail "$Src enthält keine Windows-Veröffentlichung (AlarmReceiver.exe fehlt)."
}

if ($existingDir) {
    if ($InstallDir -and ((Resolve-Path $InstallDir -ErrorAction SilentlyContinue).Path -ne $existingDir)) {
        Fail "Dienst ist bereits in $existingDir installiert; -InstallDir gilt nur für die Neuinstallation."
    }
    $InstallDir = $existingDir
} elseif (-not $InstallDir) {
    $InstallDir = Join-Path $env:ProgramFiles 'AlarmReceiver'
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir.TrimEnd('\') -eq $Src.TrimEnd('\')) { Fail 'Bitte nicht aus dem Programmordner heraus installieren.' }

$update = $false
if ($existingDir -and (Test-Path $InstallDir)) {
    $update = $true
    Info "Update: laufenden Dienst stoppen, bisherige Version nach $InstallDir.prev"
    Stop-AlarmReceiver
    if (Test-Path "$InstallDir.prev") { Remove-Item "$InstallDir.prev" -Recurse -Force }
    Move-Item $InstallDir "$InstallDir.prev"
} else {
    Info "Neuinstallation nach $InstallDir"
}

New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -Path (Join-Path $Src '*') -Destination $InstallDir -Recurse -Force
Remove-Item (Join-Path $InstallDir 'deploy') -Recurse -Force -ErrorAction SilentlyContinue
# Aus dem Internet geladene ZIP-Inhalte tragen eine Zonenkennung; für Dienst und Skripte entfernen.
Get-ChildItem $InstallDir -Recurse -File | Unblock-File
if (Test-Path "$InstallDir.prev\appsettings.Production.json") {
    Copy-Item "$InstallDir.prev\appsettings.Production.json" $InstallDir -Force
    Write-Host 'Eigene Einstellungen (appsettings.Production.json) übernommen.'
}

Info 'Windows-Dienst'
$exePath = Join-Path $InstallDir 'AlarmReceiver.exe'
if (-not (Get-Service $Service -ErrorAction SilentlyContinue)) {
    & sc.exe create $Service binPath= "`"$exePath`"" start= delayed-auto DisplayName= 'AlarmReceiver' | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "Dienst konnte nicht angelegt werden (sc.exe create, Code $LASTEXITCODE)." }
    & sc.exe description $Service 'Empfang von Alarm- und Störungsmeldungen (VdS 2465-S2, VdS-SecurIP) mit Weboberfläche.' | Out-Null
    Write-Host "$Service angelegt (Konto LocalSystem, Start automatisch verzögert)."
} else {
    Write-Host "$Service vorhanden."
}
# Neustart nach Absturz: 5 s, 5 s, dann 30 s; Zähler nach einem Tag zurücksetzen.
& sc.exe failure $Service reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null

if (-not $NoFirewall) {
    Info 'Firewall'
    $rules = @(
        @{ Name = 'AlarmReceiver Web'; Ports = '5080', '5443' },
        @{ Name = 'AlarmReceiver VdS-Empfang'; Ports = '4100', '4101', '4200', '4201' }
    )
    foreach ($r in $rules) {
        if (Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue) {
            Write-Host "Regel „$($r.Name)“ vorhanden, unverändert."
        } else {
            New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Protocol TCP -LocalPort $r.Ports -Action Allow -Profile Any | Out-Null
            Write-Host "Regel „$($r.Name)“ angelegt (TCP $($r.Ports -join ', '))."
        }
    }
    Write-Host 'Abweichende Empfangsports bzw. den App-Port (Standard 5444) bei Bedarf selbst freigeben.'
}

Info 'Start prüfen'
Start-Service $Service
if (-not (Wait-Healthy)) {
    Write-Host 'Dienst antwortet nicht. Details: Ereignisanzeige → Windows-Protokolle → Anwendung, Quelle AlarmReceiver.'
    if ($update) { Fail "Dienst startet nicht. Vorherige Version wiederherstellen: $PSCommandPath -Rollback" }
    Fail 'Dienst startet nicht.'
}
try { (Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 5).Content } catch { }

Info 'Fertig'
Write-Host "Weboberfläche: https://$($env:COMPUTERNAME):5443 (selbstsigniertes Zertifikat, Browserwarnung erwartet) bzw. http://$($env:COMPUTERNAME):5080"
if (-not $update) { Write-Host 'Erstanmeldung: admin / Initialpasswort aus AlarmReceiver:InitialAdminPassword (Standard: admin) – sofort ändern.' }
Write-Host "Daten: $env:ProgramData\AlarmReceiver (Schlüsselring per DPAPI an diesen Rechner gebunden)."
