param(
    [string]$SdkExe = $env:RLS_RENPY_SDK,
    [ValidateSet('SdkProject', 'AgentProject')][string]$FixtureName = 'SdkProject'
)

$ErrorActionPreference = 'Stop'
$SdkExe = [string]$SdkExe
if ([string]::IsNullOrWhiteSpace($SdkExe)) {
    throw "请通过 -SdkExe 或 RLS_RENPY_SDK 指定 Ren'Py SDK 的 renpy.exe。"
}
$OutputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()
chcp 65001 > $null

$repoRoot = Split-Path -Parent $PSScriptRoot
$fixture = Join-Path $repoRoot "tests/Fixtures/$FixtureName"
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('RenPyLocalizationStudio-SdkLint-' + [Guid]::NewGuid().ToString('N'))
$stdoutPath = Join-Path $tempRoot 'lint.stdout.txt'
$stderrPath = Join-Path $tempRoot 'lint.stderr.txt'

try {
    dotnet build (Join-Path $repoRoot 'RenPyLocalizationStudio.sln') -c Release --no-restore | Out-Host
    Copy-Item -LiteralPath $fixture -Destination $tempRoot -Recurse
    $process = Start-Process -FilePath $SdkExe -ArgumentList @($tempRoot, 'lint') -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    $report = Get-Content -LiteralPath $stdoutPath -Encoding UTF8 -Raw
    $errors = Get-Content -LiteralPath $stderrPath -Encoding UTF8 -Raw
    Write-Output $report
    if ($errors) { Write-Output $errors }
    if ($process.ExitCode -ne 0 -or "$report`n$errors" -match '(?im)^(Full traceback:|While running game code:|Orphan Translations:)| is not an image\.') {
        throw "Ren'Py lint 发现错误，夹具 $FixtureName，进程退出码 $($process.ExitCode)。"
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
