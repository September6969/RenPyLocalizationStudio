param([Parameter(Mandatory)][string]$Cli)
$ErrorActionPreference = 'Stop'
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$fixture = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../tests/Fixtures/AgentProject')).Path
$trial = [IO.Directory]::CreateTempSubdirectory('rls-agent-cli-')
# 任务登记隔离到临时目录，避免读写真实用户任务记录。
$env:RLS_AGENT_REGISTRY = Join-Path $trial.FullName 'registry'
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
    # 同一可信统计：GUI、CLI、MCP 共用 AgentTaskProgress；待领取 + 已提交应覆盖全部目标（未应用前）。
    if ($status.progress.targets -ne $job.targetCount -or $status.progress.submitted -ne 1) { throw '任务进度统计与任务清单不一致' }
    if (($status.progress.unclaimed + $status.progress.submitted) -ne $job.targetCount) { throw '待领取与已提交计数未覆盖全部目标' }
    # 应用记录：提交后应出现“待审核”条目；申请记录状态可查询。
    $apps = Invoke-Rls @('changes', 'applications', $job.jobId, '--state', 'Pending')
    if ($apps.Count -lt 1) { throw '提交的修订没有登记为待审核条目' }
    Write-Output "Agent CLI 通过，文件夹和 ZIP 结果一致，共 $($job.targetCount) 个目标，待审核 $($apps.Count) 条。"
}
finally {
    $trial.Delete($true)
}
