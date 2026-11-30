param([Parameter(Mandatory)][string]$Cli)
$ErrorActionPreference = 'Stop'
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$fixture = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../tests/Fixtures/AgentProject')).Path
$trial = [IO.Directory]::CreateTempSubdirectory('rls-agent-cli-')
function Invoke-Rls([string[]]$Options) {
    $json = & dotnet $Cli @Options
    if ($LASTEXITCODE -ne 0) { throw "CLI 失败 ($LASTEXITCODE)：$Options" }
    $json | ConvertFrom-Json
}
try {
    $folder = Join-Path $trial.FullName 'task'
    $job = Invoke-Rls @('agent', 'export', $fixture, 'schinese', $folder, '--revise', '--source', 'en')
    $next = Invoke-Rls @('agent', 'next', $job.jobId)
    $target = $next.targets[0]
    $result = @{ jobId = $job.jobId; language = 'schinese'; batch = $next.batch; key = $target.key
        translation = "修订 $($target.original)"; reason = '验证协议往返' }
    $path = Join-Path $folder 'translation/results/part.jsonl'
    [IO.File]::WriteAllText($path, ($result | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    $preview = Invoke-Rls @('agent', 'validate', $fixture, 'schinese', $job.jobId, $path)
    if ($preview.changes.Count -ne 1) { throw '缺少可审阅的变更' }
    $null = Invoke-Rls @('agent', 'import', $fixture, 'schinese', $job.jobId, $folder)
    $zip = Join-Path $trial.FullName 'returned.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $zip)
    $null = Invoke-Rls @('agent', 'import', $fixture, 'schinese', $job.jobId, $zip)
    $status = Invoke-Rls @('agent', 'status', $job.jobId)
    if ($status.submitted -ne 1 -or $status.remaining -ne $job.targetCount - 1) { throw '重复导入破坏任务进度' }
    Write-Output "Agent CLI 通过，文件夹和 ZIP 结果一致，共 $($job.targetCount) 个目标。"
}
finally {
    $trial.Delete($true)
}
