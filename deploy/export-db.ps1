# Exports the local database and the credential encryption key for deploy/import-db.sh.
# Run from the repository root: powershell -ExecutionPolicy Bypass -File deploy\export-db.ps1
param(
    [string]$DbHost = "localhost",
    [int]$Port = 5432,
    [string]$Database = "TradingProject",
    [string]$User = "admin",
    [string]$Password = "admin",
    [string]$OutDir = "artifacts\db-export"
)

$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$pgDump = (Get-Command pg_dump -ErrorAction SilentlyContinue).Source
if (-not $pgDump) {
    $pgDump = Get-ChildItem "C:\Program Files\PostgreSQL\*\bin\pg_dump.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [int]$_.Directory.Parent.Name } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $pgDump) { throw "pg_dump was not found. Install PostgreSQL client tools or add its bin folder to PATH." }

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$dumpFile = Join-Path $OutDir "TradingProject.dump"

Write-Host "Dumping $Database from ${DbHost}:$Port ..."
$env:PGPASSWORD = $Password
& $pgDump -h $DbHost -p $Port -U $User -d $Database -Fc --no-owner --no-acl -f $dumpFile
if ($LASTEXITCODE -ne 0) { throw "pg_dump failed with exit code $LASTEXITCODE." }
Remove-Item Env:PGPASSWORD

# Same order the API uses: environment variable, then the per-user secrets file, then the committed placeholder.
$placeholder = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="
$stored = $null
$storedPath = Join-Path $env:LOCALAPPDATA "TradingPlatform\secrets.json"
if (Test-Path $storedPath) { $stored = Get-Content $storedPath -Raw | ConvertFrom-Json }

$encryptionKey = $env:Credentials__EncryptionKey
if ([string]::IsNullOrWhiteSpace($encryptionKey) -or $encryptionKey -eq $placeholder) {
    $encryptionKey = $stored.'Credentials:EncryptionKey'
}
$newsKey = $env:News__Ai__ApiKey
if ([string]::IsNullOrWhiteSpace($newsKey)) { $newsKey = $stored.'News:Ai:ApiKey' }

$lines = @()
if (-not [string]::IsNullOrWhiteSpace($encryptionKey) -and $encryptionKey -ne $placeholder) {
    $lines += "Credentials__EncryptionKey=$encryptionKey"
}
if (-not [string]::IsNullOrWhiteSpace($newsKey)) {
    $lines += "News__Ai__ApiKey=$newsKey"
}
$secretsFile = Join-Path (Resolve-Path $OutDir).Path "secrets.env"
[System.IO.File]::WriteAllText($secretsFile, (($lines -join "`n") + "`n"))

$size = [math]::Round((Get-Item $dumpFile).Length / 1MB, 1)
Write-Host ""
Write-Host "Done: $dumpFile ($size MB) and $secretsFile"
if (-not ($lines | Where-Object { $_ -like "Credentials__*" })) {
    Write-Host "No custom encryption key was found. The server re-encrypts stored Binance keys with its own key on start."
}
Write-Host ""
Write-Host "Copy to the server:"
Write-Host "  scp -r $OutDir root@SERVER_IP:~/TradingProject/"
Write-Host "Then on the server:"
Write-Host "  cd ~/TradingProject && sudo bash deploy/import-db.sh db-export"
