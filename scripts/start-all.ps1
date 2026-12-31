# Starts the API, waits until it answers, then starts the site. Each one gets its own window, as the two desktop shortcuts do.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$apiProject = Join-Path $root 'src\TradingPlatform.Api\TradingPlatform.Api.csproj'
$apiFolder = Split-Path -Parent $apiProject
$uiFolder = Join-Path $root 'frontend\trading-platform-ui'
$apiHealth = 'http://localhost:5080/health/live'
$uiAddress = 'http://127.0.0.1:4200'
$waitSeconds = 300

function Test-Address([string]$url) {
    try {
        $null = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 3
        return $true
    }
    catch {
        # Any answer, even an error page, means the program is listening.
        return $null -ne $_.Exception.Response
    }
}

function Wait-Address([string]$url, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Address $url) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

try {
    $Host.UI.RawUI.WindowTitle = 'Trading Platform'

    if (Test-Address $apiHealth) {
        Write-Host 'The API is already running.'
    }
    else {
        Write-Host 'Starting the API. The first build can take a minute...'
        Start-Process -FilePath 'dotnet' `
            -ArgumentList @('run', '--project', "`"$apiProject`"", '--launch-profile', 'TradingPlatform.Api') `
            -WorkingDirectory $apiFolder

        if (-not (Wait-Address $apiHealth $waitSeconds)) {
            throw "The API did not answer on $apiHealth within $waitSeconds seconds. Look at the API window for the error. The site was not started."
        }
        Write-Host 'The API is running.'
    }

    if (Test-Address $uiAddress) {
        Write-Host 'The site is already running. Opening it.'
        Start-Process $uiAddress
    }
    else {
        Write-Host 'Starting the site. The browser opens when it is ready.'
        Start-Process -FilePath 'cmd.exe' `
            -ArgumentList @('/k', 'npx', 'ng', 'serve', '--host', '127.0.0.1', '--port', '4200', '--open') `
            -WorkingDirectory $uiFolder
    }

    Start-Sleep -Seconds 2
}
catch {
    Write-Host ''
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host ''
    Read-Host 'Press Enter to close'
    exit 1
}
