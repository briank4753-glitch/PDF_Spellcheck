param(
    [string]$SourceDir = "\\tgsh-nissan-fs\NumberedFolders\09-WD_Team\WD_Spellcheck_Dictionary\dictionaries",
    [string]$BackupRoot = "C:\Users\bkirby\OneDrive - Tweddle Group Inc\Documents\Projects_Solutions\Spellcheck_Dictionary_Backups",
    [int]$Keep = 20
)

$ErrorActionPreference = "Stop"

Write-Host "Starting Spellcheck dictionary backup..."

if (!(Test-Path $SourceDir)) {
    throw "Source directory not found: $SourceDir"
}

if (!(Test-Path $BackupRoot)) {
    New-Item -ItemType Directory -Path $BackupRoot | Out-Null
}

$timestamp = Get-Date -Format "yyyy-MM-dd_HHmmss"
$dest = Join-Path $BackupRoot ("dict_backup_" + $timestamp)

New-Item -ItemType Directory -Path $dest | Out-Null

$log = Join-Path $dest "backup_log.txt"

robocopy $SourceDir $dest /E /R:2 /W:2 /NFL /NDL /NP /LOG:$log

if ($LASTEXITCODE -gt 7) {
    throw "Robocopy failed with exit code $LASTEXITCODE"
}

Write-Host "Backup created:"
Write-Host $dest

# Cleanup old backups
$backups = Get-ChildItem $BackupRoot -Directory |
    Where-Object { $_.Name -like "dict_backup_*" } |
    Sort-Object Name -Descending

if ($backups.Count -gt $Keep) {
    $remove = $backups | Select-Object -Skip $Keep
    foreach ($r in $remove) {
        Remove-Item $r.FullName -Recurse -Force
    }
}

Write-Host "Old backups cleaned up. Keeping newest $Keep backups."
Write-Host "Backup complete."