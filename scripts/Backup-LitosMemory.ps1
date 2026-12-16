<#
.SYNOPSIS
  Copies Litos's long-term memory database (the litos-memory service in docker-compose.yml) to a
  folder on this PC, and keeps the newest -Keep copies.

.DESCRIPTION
  Uses SQLite's online backup inside the running container, so the copy is consistent even while
  Litos is saving a memory. Writes a line per run to backup.log in the backup folder.

  Register it as a weekly Windows task (no admin needed):
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Backup-LitosMemory.ps1 -Register

  Restore a copy (stop Litos first so nothing writes meanwhile):
    docker compose stop litos-memory
    docker cp "<backup>.db" <litos-memory container>:/data/sqlite_vec.db
    docker compose start litos-memory
  docker cp works on a stopped container. Remove /data/sqlite_vec.db-wal and -shm first if present.
#>
param(
    [string]$BackupDir = (Join-Path $env:USERPROFILE "Documents\Litos Memory Backups"),
    [int]$Keep = 12,
    [switch]$Register
)

$ErrorActionPreference = "Stop"
$TaskName = "Litos memory backup"

if ($Register) {
    $action = New-ScheduledTaskAction -Execute "powershell.exe" `
        -Argument "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$PSCommandPath`" -BackupDir `"$BackupDir`" -Keep $Keep"
    # Sunday noon; StartWhenAvailable runs it at the next chance if the PC was off or asleep then.
    $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Sunday -At 12:00
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
        -Description "Copies Litos's long-term memory database to $BackupDir" -Force | Out-Null
    Write-Output "Registered '$TaskName': Sundays 12:00, into $BackupDir"
    return
}

# In Windows PowerShell 'docker' can resolve to a stray file in System32, so use Docker Desktop's.
$docker = "C:\Program Files\Docker\Docker\resources\bin\docker.exe"
if (-not (Test-Path $docker)) { $docker = "docker" }

New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$log = Join-Path $BackupDir "backup.log"
function Write-Log([string]$message) {
    "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $message" | Out-File -FilePath $log -Append -Encoding utf8
    Write-Output $message
}

try {
    $container = & $docker ps -q --filter "label=com.docker.compose.service=litos-memory"
    if ($LASTEXITCODE -ne 0 -or -not $container) {
        throw "litos-memory container is not running (is Docker Desktop started?)"
    }
    $container = @($container)[0]

    $export = "/data/backup-export.db"
    $python = "import sqlite3; s = sqlite3.connect('/data/sqlite_vec.db'); d = sqlite3.connect('$export'); s.backup(d); d.close(); s.close()"
    & $docker exec $container python -c $python
    if ($LASTEXITCODE -ne 0) { throw "SQLite backup inside the container failed" }

    $target = Join-Path $BackupDir ("memory-{0}.db" -f (Get-Date -Format "yyyyMMdd-HHmm"))
    & $docker cp "${container}:$export" $target
    $copyExit = $LASTEXITCODE
    & $docker exec $container rm -f $export | Out-Null
    if ($copyExit -ne 0) { throw "Copying the backup out of the container failed" }

    Get-ChildItem -Path $BackupDir -Filter "memory-*.db" |
        Sort-Object Name -Descending |
        Select-Object -Skip $Keep |
        Remove-Item -Force

    Write-Log ("OK  {0} ({1:N0} KB)" -f (Split-Path $target -Leaf), ((Get-Item $target).Length / 1KB))
}
catch {
    Write-Log "FAILED  $($_.Exception.Message)"
    exit 1
}
