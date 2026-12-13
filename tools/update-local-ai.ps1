<#
.SYNOPSIS
    Обновляет Atoll до последнего официального релиза с GitHub (Fuwni/dynamic-island-windows),
    накатывает сверху расширение Local AI (LM Studio), прогоняет тесты и собирает Release-версию.

.EXAMPLE
    .\tools\update-local-ai.ps1
    .\tools\update-local-ai.ps1 -Deploy
    .\tools\update-local-ai.ps1 -SkipFetch -Deploy
#>
param(
    [switch]$Deploy,
    [switch]$SelfContained,
    [switch]$SkipFetch,
    [switch]$SkipTests,
    [string]$TargetTag = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$RepoGitPath = $RepoRoot.Replace('\', '/')
$PublishDir = Join-Path $RepoRoot "publish\Atoll-LocalAI"
$InstallDir = Join-Path $env:LOCALAPPDATA "Programs\Atoll-LocalAI"

function Invoke-Git {
    param([string[]]$GitArgs)
    & git -c "safe.directory=$RepoGitPath" @GitArgs
    if ($LASTEXITCODE -ne 0) {
        throw "git $($GitArgs -join ' ') завершился с кодом $LASTEXITCODE"
    }
}

Push-Location $RepoRoot
try {
    Write-Host "=== 1. Проверка репозитория ===" -ForegroundColor Cyan
    $branch = (& git -c "safe.directory=$RepoGitPath" rev-parse --abbrev-ref HEAD).Trim()
    if ($branch -ne "local-ai") {
        throw "Переключитесь на ветку local-ai (сейчас: $branch)."
    }

    $dirty = & git -c "safe.directory=$RepoGitPath" status --porcelain
    if ($dirty) {
        throw "В рабочем дереве есть незакоммиченные изменения. Сначала сделайте git commit или git stash."
    }

    if (-not $SkipFetch) {
        Write-Host "=== 2. Проверка новых релизов Atoll на GitHub ===" -ForegroundColor Cyan
        $remotes = & git -c "safe.directory=$RepoGitPath" remote
        $upstreamUrl = "https://github.com/Fuwni/dynamic-island-windows.git"
        if ($remotes -contains "upstream") {
            Invoke-Git @("fetch", "upstream", "--tags")
        } else {
            Invoke-Git @("fetch", $upstreamUrl, "--tags")
        }
    }

    if ([string]::IsNullOrWhiteSpace($TargetTag)) {
        $tags = & git -c "safe.directory=$RepoGitPath" tag -l "v*.*.*"
        $latest = $tags |
            Where-Object { $_ -match '^v(\d+)\.(\d+)\.(\d+)$' } |
            Sort-Object {
                $m = [regex]::Match($_, '^v(\d+)\.(\d+)\.(\d+)$')
                [version]::new([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value)
            } |
            Select-Object -Last 1
        if (-not $latest) { throw "Не найдены теги релизов vX.Y.Z." }
        $TargetTag = $latest.Trim()
    }

    $tagCommit = (& git -c "safe.directory=$RepoGitPath" rev-parse "$TargetTag^{commit}").Trim()
    $mergeBase = (& git -c "safe.directory=$RepoGitPath" merge-base HEAD $tagCommit).Trim()

    if ($mergeBase -ne $tagCommit) {
        Write-Host "=== 3. Накатываю расширение Local AI поверх $TargetTag ===" -ForegroundColor Cyan
        & git -c "safe.directory=$RepoGitPath" rebase $TargetTag
        if ($LASTEXITCODE -ne 0) {
            & git -c "safe.directory=$RepoGitPath" rebase --abort 2>$null
            throw "Автоматический rebase на $TargetTag наткнулся на конфликт в одном из базовых файлов Atoll. Rebase отменён, ваша текущая сборка в целости."
        }
        Write-Host "Успешно обновлено до $TargetTag + Local AI!" -ForegroundColor Green
    } else {
        Write-Host "=== 3. Уже на актуальном релизе $TargetTag ===" -ForegroundColor Green
    }

    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

    if (-not $SkipTests) {
        Write-Host "=== 4. Проверка юнит-тестов ===" -ForegroundColor Cyan
        & dotnet test tests\DynamicIsland.Tests\DynamicIsland.Tests.csproj --disable-build-servers
        if ($LASTEXITCODE -ne 0) { throw "Тесты не прошли." }
    }

    Write-Host "=== 5. Сборка Release-версии ===" -ForegroundColor Cyan
    if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
    if ($SelfContained) {
        & dotnet publish DynamicIsland.csproj -c Release -r win-x64 --self-contained true -o $PublishDir --disable-build-servers
    } else {
        & dotnet publish DynamicIsland.csproj -c Release -o $PublishDir --disable-build-servers
    }
    if ($LASTEXITCODE -ne 0) { throw "Сборка Release не удалась." }

    Write-Host "Готовая сборка: $PublishDir\DynamicIsland.exe" -ForegroundColor Green

    if ($Deploy) {
        Write-Host "=== 6. Установка в $InstallDir и перезапуск ===" -ForegroundColor Cyan
        Get-Process -Name "DynamicIsland" -ErrorAction SilentlyContinue | ForEach-Object {
            try { $_.CloseMainWindow() | Out-Null } catch { }
        }
        Start-Sleep -Milliseconds 1200
        Get-Process -Name "DynamicIsland" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 400

        New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
        Copy-Item (Join-Path $PublishDir "*") $InstallDir -Recurse -Force

        # Ярлык в меню «Пуск»
        $startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
        $lnkPath = Join-Path $startMenu "Atoll (Local AI).lnk"
        $wsh = New-Object -ComObject WScript.Shell
        $sc = $wsh.CreateShortcut($lnkPath)
        $sc.TargetPath = Join-Path $InstallDir "DynamicIsland.exe"
        $sc.WorkingDirectory = $InstallDir
        $sc.Description = "Atoll $TargetTag + Local AI (LM Studio)"
        $sc.Save()

        Start-Process -FilePath (Join-Path $InstallDir "DynamicIsland.exe") -WorkingDirectory $InstallDir
        Write-Host "Atoll $TargetTag + Local AI запущен из $InstallDir!" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
