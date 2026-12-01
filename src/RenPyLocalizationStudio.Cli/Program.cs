using System.Text;
using System.Text.Json;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

Console.OutputEncoding = new UTF8Encoding(false);
const string help = """
    rls analyze PROJECT LANGUAGE
    rls source search PROJECT LANGUAGE QUERY
    rls source read PROJECT LANGUAGE INDEXED_PATH [--start LINE] [--limit COUNT]
    rls extra scan PROJECT LANGUAGE
    rls extra propose PROJECT LANGUAGE JOB PROPOSAL.json
    rls replace propose PROJECT LANGUAGE JOB PROPOSAL.json
    rls replace list PROJECT LANGUAGE
    rls replace validate PROJECT LANGUAGE RULES.json
    rls patch read PROJECT LANGUAGE
    rls patch preview PROJECT LANGUAGE PROPOSAL.json
    rls patch propose PROJECT LANGUAGE JOB PROPOSAL.json
    rls patch refresh PROJECT LANGUAGE JOB PROPOSAL_ID
    rls patch apply PROJECT LANGUAGE JOB PROPOSAL_ID [--execute]
    rls patch list JOB
    rls glossary list PROJECT LANGUAGE
    rls glossary propose PROJECT LANGUAGE JOB MEMORY.json
    rls lint PROJECT LANGUAGE
    rls agent export PROJECT LANGUAGE DESTINATION [--revise] [--budget N] [--source LANGUAGE] [--context minimal|standard|full]
        [--file PATH] [--label NAME] [--scene STATEMENT] [--quality] [--keys KEYS.json] [--since JOB]
    rls changes preview PROJECT LANGUAGE JOB
    rls changes apply PROJECT LANGUAGE JOB [--execute]
    rls changes rollback PROJECT LANGUAGE JOB OPERATION [--execute]
    rls changes applications JOB [--state STATE]
    rls changes list JOB [--state STATE]
    rls agent retry JOB KEY REVISION
    rls agent report JOB
    rls agent register JOB
    rls agent accept JOB KEY KEY... [--source GUI|CLI|MCP]
    rls agent revert JOB KEY KEY...
    rls agent proofread JOB KEY KEY...
    rls agent status JOB
    rls agent next JOB [--worker NAME]
    rls agent validate PROJECT LANGUAGE JOB RESULTS.jsonl
    rls agent submit PROJECT LANGUAGE JOB RESULTS.jsonl
    rls agent import PROJECT LANGUAGE JOB PACKAGE
    rls agent import-complete PROJECT LANGUAGE JOB PACKAGE

    所有命令支持 --timeout SECONDS 与 --registry DIR（默认本机用户任务登记，可经 RLS_AGENT_REGISTRY 覆盖）。导出目标为新文件夹或 .zip。
    validate 预览变更；submit 保存待审提案。标准输出为 JSON，错误写入标准错误。
    退出码：0 成功，2 参数错误，3 数据或校验失败，4 文件访问失败，130 已取消。
    """;
if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine(help);
    return args.Length == 0 ? 2 : 0;
}
var registry = AgentJob.DefaultRegistry; // 可由 --registry 或 RLS_AGENT_REGISTRY 覆盖。
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    var arguments = args.ToList();
    // 环境变量只作为默认值，命令行显式参数优先；便于 CI 与自动化隔离任务登记目录。
    string? Option(string key, string? fallback = null)
    {
        var i = arguments.IndexOf(key);
        if (i < 0 && fallback is not null) return fallback;
        if (i < 0) return null;
        if (i + 1 == arguments.Count) throw new ArgumentException("缺少参数 " + key);
        var value = arguments[i + 1];
        arguments.RemoveRange(i, 2);
        return value;
    }
    int Number(string value, int min, int max) =>
        int.TryParse(value, out var number) && number >= min && number <= max ? number : throw new ArgumentException("数值超出范围。");
    if (Option("--timeout") is { } timeout) cancel.CancelAfter(TimeSpan.FromSeconds(Number(timeout, 1, 86400)));
    var registryOverride = Option("--registry", Environment.GetEnvironmentVariable("RLS_AGENT_REGISTRY"));
    if (!string.IsNullOrWhiteSpace(registryOverride))
        registry = Path.GetFullPath(registryOverride);
    var worker = arguments is ["agent", "next", ..] ? Option("--worker") : null;
    var sourceQuery = arguments is ["source", ..];
    var startLine = sourceQuery ? Number(Option("--start") ?? "1", 1, int.MaxValue) : 1;
    var lineLimit = sourceQuery ? Number(Option("--limit") ?? "200", 1, 500) : 200;
    var export = arguments.Take(2).SequenceEqual(new[] { "agent", "export" });
    var budget = export ? Number(Option("--budget") ?? "6000", 128, 1_000_000) : 0;
    var source = export ? Option("--source") ?? "und" : "und";
    var revise = export && arguments.Remove("--revise");
    var since = export ? Option("--since") : null;
    var contextRange = (export ? Option("--context")?.ToLowerInvariant() : null) switch
    {
        null or "standard" => AgentContextRange.Standard,
        "minimal" => AgentContextRange.Minimal,
        "full" => AgentContextRange.Full,
        _ => throw new ArgumentException("--context 仅支持 minimal、standard 或 full。")
    };
    var scope = export ? new AgentExportScope(Option("--file"), Option("--label"), Option("--scene"), arguments.Remove("--quality"),
        Option("--keys") is { } keys ? ReadInput<string[]>(keys).ToHashSet(StringComparer.Ordinal) : null, contextRange) : null;
    object? output = null;
    var exitCode = 0;
    // 所有写入类命令都先剥离 --execute，避免它被当作位置参数：没有它就只预览，不写文件。
    var executable = arguments is ["changes", "apply" or "rollback", ..] or ["patch", "apply", ..] or ["agent", "apply", ..];
    var execute = executable && arguments.Remove("--execute");
    if (arguments is ["patch", "list", var patchJob])
        output = new AgentExecution(new AgentJob(registry, Guid.Parse(patchJob))).PatchIds();
    else if (arguments is ["agent", "retry", var retryJob, var key, var revision])
    {
        var job = new AgentJob(registry, Guid.Parse(retryJob));
        job.Retry(key, long.Parse(revision, System.Globalization.CultureInfo.InvariantCulture));
        output = job.Status(false);
    }
    else if (arguments is ["agent", "report", var reportJob])
    {
        var job = new AgentJob(registry, Guid.Parse(reportJob));
        output = new { task = job.Manifest, status = job.Status(false), revisions = job.Revisions(true), operations = new AgentExecution(job).Operations(), applications = job.Applications() };
    }
    else if (arguments is ["changes", "applications", var applicationJob, ..])
    {
        // 三端共用的应用记录查询：--state 可选 Pending/Accepted/Applied/Partial/Conflict/Rejected/Invalidated/RolledBack/Proofread。
        AgentApplicationState? state = Option("--state") is { } wanted ? AgentApplicationText.Parse(wanted) : null;
        if (arguments.Count != 3) throw new ArgumentException(help);
        output = new AgentJob(registry, Guid.Parse(applicationJob)).Applications(state);
    }
    else if (arguments is ["changes", "list", var changeJob, ..])
    {
        var state = Option("--state");
        if (arguments.Count != 3) throw new ArgumentException(help);
        output = new AgentJob(registry, Guid.Parse(changeJob)).Changes(state);
    }
    else if (arguments is ["agent", "register", var registerJob])
        output = new
        {
            registered = new AgentJob(registry, Guid.Parse(registerJob)).RegisterApplications(
            await ReadProjectAsync(registry, Guid.Parse(registerJob), cancel.Token))
        };
    else if (arguments is ["agent", "apply", var applyJob])
    {
        // 半自动/高度自主模式的独立入口：与 changes apply 使用同一 Core 服务与幂等规则。
        var job = new AgentJob(registry, Guid.Parse(applyJob));
        var snapshot = await ReadProjectAsync(registry, job.Manifest.JobId, cancel.Token);
        if (execute)
        {
            var report = await new AgentExecution(job).ApplyAsync(snapshot, Environment.GetEnvironmentVariable("RLS_AGENT_SESSION"), cancel.Token);
            output = report;
            if (report.Diagnostics.Any(d => d.Severity == RenPyLocalizationStudio.Core.DiagnosticSeverity.Error) || report.Files.Any(f => f.State == "conflict")) exitCode = 3;
        }
        else output = await Task.Run(() => job.PreviewSubmitted(snapshot, cancel.Token), cancel.Token);
    }
    else if (arguments is ["agent", var action, var lifecycleJob, ..] && action is "accept" or "revert" or "proofread")
    {
        var lifecycle = new AgentJob(registry, Guid.Parse(lifecycleJob));
        var origin = Option("--source") ?? "cli";
        var stateKeys = arguments.Skip(3).ToArray();
        if (stateKeys.Length == 0) throw new ArgumentException(help);
        // 状态迁移只对本任务的受信基线开放，未知条目直接报参数错误，不产生记录。
        var unknown = stateKeys.Where(key => !lifecycle.IsTrustedTarget(key)).ToArray();
        if (unknown.Length > 0) throw new InvalidDataException("条目不属于本任务：" + string.Join("、", unknown.Take(5)));
        var stateSnapshot = await ReadProjectAsync(registry, lifecycle.Manifest.JobId, cancel.Token);
        if (action == "accept") lifecycle.AcceptApplications(stateSnapshot, stateKeys, origin);
        else if (action == "revert") output = AgentSaveReconciliation.Revert(stateSnapshot, lifecycle, stateKeys, origin);
        else lifecycle.MarkProofread(stateKeys);
        output ??= lifecycle.Applications();
    }
    else if (arguments is ["agent", "status" or "next", var id])
        output = new AgentJob(registry, Guid.Parse(id)).Status(arguments[1] == "next", worker);
    else
    {
        var analyze = arguments is ["analyze" or "lint", _, _];
        var projectTool = arguments is ["source", "search" or "read", _, _, _] or ["extra", "scan", _, _]
            or ["replace", "list", _, _] or ["replace", "validate", _, _, _] or ["patch", "read", _, _] or ["patch", "preview", _, _, _]
            or ["patch", "propose" or "refresh" or "apply", _, _, _, _] or ["glossary", "list", _, _]
            or ["glossary" or "extra" or "replace", "propose", _, _, _, _];
        var review = arguments is ["agent", "validate" or "submit" or "import" or "import-complete", _, _, _, _];
        var changes = arguments is ["changes", "preview" or "apply", _, _, _] or ["changes", "rollback", _, _, _, _];
        if (!analyze && !projectTool && !changes && !(export && arguments.Count == 5) && !review) throw new ArgumentException(help);
        var offset = analyze ? 1 : 2;
        var service = new ProjectAnalysisService(new FileSystemService());
        var analysis = await service.ExecuteAsync(new(arguments[offset], arguments[offset + 1]), new SilentProgress(), cancel.Token);
        cancel.Token.ThrowIfCancellationRequested();
        if (!analysis.IsSuccess || analysis.Value is not { } snapshot)
            throw new InvalidDataException(string.Join(Environment.NewLine, analysis.Diagnostics.Select(d => d.Message)));
        var projectTools = new AgentProjectTools();
        if (arguments[0] == "lint")
        {
            var issues = new RenPyLocalizationStudio.Core.TranslationQualityService().Check(snapshot);
            output = new { snapshot.Diagnostics, quality = new AgentMemory(registry, AgentPackage.ProjectId(snapshot), snapshot.Language).Quality(snapshot, cancel.Token) };
            if (snapshot.Diagnostics.Concat(issues.SelectMany(issue => issue.Diagnostics)).Any(d => d.Severity == RenPyLocalizationStudio.Core.DiagnosticSeverity.Error)) exitCode = 3;
        }
        else if (analyze) output = new { snapshot.Language, sources = snapshot.Sources.Count, units = snapshot.TranslationUnits.Count(), snapshot.Diagnostics };
        else if (arguments[0] == "source")
            output = AgentProjectTools.Source(snapshot, arguments[1] == "read" ? arguments[4] : null,
                arguments[1] == "search" ? arguments[4] : null, startLine, lineLimit, cancel.Token);
        else if (arguments is ["extra" or "replace", "propose", _, _, var proposalTask, var proposalFile])
        {
            var proposal = ReadInput<AgentPatchInput>(proposalFile);
            if (proposal.Kind != (arguments[0] == "extra" ? PatchModuleKind.ExtraStrings : PatchModuleKind.ReplacementRules))
                throw new InvalidDataException("提案模块类型与子命令不匹配。");
            output = await new AgentExecution(new AgentJob(registry, Guid.Parse(proposalTask))).ProposePatchAsync(snapshot, proposal, cancel.Token);
        }
        else if (arguments[0] == "extra") output = await projectTools.ExtraAsync(snapshot, cancel.Token);
        else if (arguments is ["replace", "list", _, _]) output = await projectTools.ReadRulesAsync(snapshot, cancel.Token);
        else if (arguments[0] == "replace")
        {
            var validation = projectTools.ValidateRules(snapshot, ReadInput<ReplacementRule[]>(arguments[4]));
            output = validation;
            if (!validation.IsSuccess) exitCode = 3;
        }
        else if (arguments is ["patch", "propose" or "refresh" or "apply", _, _, var patchTask, var input])
        {
            var execution = new AgentExecution(new AgentJob(registry, Guid.Parse(patchTask)));
            if (arguments[1] == "propose") output = await execution.ProposePatchAsync(snapshot, ReadInput<AgentPatchInput>(input), cancel.Token);
            else if (arguments[1] == "refresh") output = await execution.RefreshPatchProposalAsync(snapshot, input, cancel.Token);
            else if (execute)
            {
                var report = await execution.ApplyPatchAsync(snapshot, input, Environment.GetEnvironmentVariable("RLS_AGENT_SESSION"), cancel.Token);
                output = report;
                if (report.Files.Any(f => f.State != "applied") || report.Diagnostics.Any(d => d.Severity == RenPyLocalizationStudio.Core.DiagnosticSeverity.Error)) exitCode = 3;
            }
            else output = await execution.PreviewPatchAsync(snapshot, input, cancel.Token);
        }
        else if (arguments[0] == "patch")
        {
            var patch = await projectTools.PatchAsync(snapshot, arguments[1] == "preview" ? ReadInput<AgentPatchInput>(arguments[4]) : null, cancel.Token);
            output = patch;
            if (!patch.IsSuccess) exitCode = 3;
        }
        else if (changes)
        {
            var job = new AgentJob(registry, Guid.Parse(arguments[4]));
            var session = Environment.GetEnvironmentVariable("RLS_AGENT_SESSION");
            var execution = new AgentExecution(job);
            if (arguments[1] == "rollback" || execute)
            {
                var report = arguments[1] == "rollback" ? await execution.RollbackAsync(snapshot, Guid.Parse(arguments[5]), session, execute, cancel.Token)
                    : await execution.ApplyAsync(snapshot, session, cancel.Token);
                output = report;
                if (report.Diagnostics.Any(d => d.Severity == RenPyLocalizationStudio.Core.DiagnosticSeverity.Error) ||
                    report.Files.Any(f => f.State == "conflict")) exitCode = 3;
            }
            else
            {
                var preview = job.PreviewSubmitted(snapshot, cancel.Token);
                output = preview;
                if (preview.Errors.Count > 0) exitCode = 3;
            }
        }
        else if (arguments[0] == "glossary")
        {
            var memory = new AgentMemory(registry, AgentPackage.ProjectId(snapshot), snapshot.Language);
            output = arguments[1] == "list" ? memory.List() : new
            {
                revision = memory.Propose(snapshot,
                new AgentJob(registry, Guid.Parse(arguments[4])), ReadInput<MemoryProposal>(arguments[5]))
            };
        }
        else if (export)
        {
            if (since != null)
            {
                var changed = new AgentJob(registry, Guid.Parse(since)).ChangedKeys(snapshot, cancel.Token);
                scope = scope! with { Keys = scope.Keys == null ? changed : scope.Keys.Intersect(changed).ToHashSet(StringComparer.Ordinal) };
            }
            output = AgentPackage.Export(snapshot, arguments[4], registry, budget, revise, source, cancel.Token, scope);
        }
        else
        {
            var job = new AgentJob(registry, Guid.Parse(arguments[4]));
            if (arguments[1] == "import-complete")
            {
                var result = await AgentResultPackage.ImportCompleteAsync(snapshot, job, arguments[5], cancel.Token);
                output = result;
                if (result.Translations.Rejected > 0 || result.Proposals.Rejected > 0) exitCode = 3;
            }
            else
            {
                var result = arguments[1] == "import" ? AgentResultPackage.Import(snapshot, job, arguments[5], cancel.Token)
                    : job.Review(snapshot, arguments[5], arguments[1] == "submit", cancel.Token);
                output = result;
                if (result.Errors.Count > 0) exitCode = 3;
            }
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(output, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    return exitCode;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e) when (e is ArgumentException or FormatException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = e.Message }));
    return e is ArgumentException or FormatException ? 2 : e is IOException or UnauthorizedAccessException ? 4 : 3;
}

static async Task<RenPyLocalizationStudio.Core.ProjectSnapshot> ReadProjectAsync(string registry, Guid job, CancellationToken token)
{
    var jobInfo = new AgentJob(registry, job);
    var result = await new ProjectAnalysisService(new FileSystemService()).ExecuteAsync(new(jobInfo.ProjectRoot, jobInfo.Manifest.Language),
        new SilentProgress(), token);
    token.ThrowIfCancellationRequested();
    if (!result.IsSuccess || result.Value is not { } snapshot) throw new InvalidDataException("无法读取任务绑定的项目。");
    return snapshot;
}

static T ReadInput<T>(string path)
{
    using var input = File.OpenRead(path);
    if (input.Length > 8 * 1024 * 1024) throw new InvalidDataException("输入 JSON 超限。");
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
    return JsonSerializer.Deserialize<T>(input, options) ?? throw new InvalidDataException("缺少 JSON 数据。");
}

internal sealed class SilentProgress : IProgress<ToolOperationProgress>
{
    public void Report(ToolOperationProgress value) { }
}
