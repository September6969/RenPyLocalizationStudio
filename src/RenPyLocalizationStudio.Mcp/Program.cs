using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

if (args is not [var project, var language, var id] || !Guid.TryParse(id, out var jobId))
{
    Console.Error.WriteLine("rls-mcp PROJECT LANGUAGE JOB_ID");
    return 2;
}
var scope = new JobScope(Path.GetFullPath(project), language, new AgentJob(AgentJob.DefaultRegistry, jobId));
await scope.ReadAsync(CancellationToken.None);
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(scope);
builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<WorkspaceTools>();
await builder.Build().RunAsync();
return 0;

internal sealed record JobScope(string Project, string Language, AgentJob Job)
{
    public async Task<ProjectSnapshot> ReadAsync(CancellationToken token)
    {
        var result = await new ProjectAnalysisService(new FileSystemService()).ExecuteAsync(new(Project, Language),
            new Progress<ToolOperationProgress>(), token);
        token.ThrowIfCancellationRequested();
        if (!result.IsSuccess || result.Value is not { } snapshot || AgentPackage.ProjectId(snapshot) != Job.Manifest.ProjectId ||
            snapshot.Language != Job.Manifest.Language) throw new InvalidDataException("当前项目与本地任务不匹配。");
        return snapshot;
    }
}

[McpServerToolType]
internal sealed class WorkspaceTools(JobScope scope)
{
    [McpServerTool(Name = "project_inspect"), Description("读取当前任务绑定项目的语言、文件、流程图规模和分析诊断。")]
    public async Task<object> Inspect(CancellationToken token)
    {
        var snapshot = await scope.ReadAsync(token);
        return new { snapshot.Language, sources = snapshot.Sources.Count, nodes = snapshot.Graph.Nodes.Count, scope.Job.Manifest.JobId, snapshot.Diagnostics };
    }

    [McpServerTool(Name = "job_status"), Description("读取任务的已提交数、剩余数和下一批次。")]
    public object Status() => scope.Job.Status(false);

    [McpServerTool(Name = "translation_next"), Description("领取下一未完成批次。返回稳定目标标识、基线、说话人和出处。")]
    public object Next(string? worker = null) => scope.Job.Status(true, worker);

    [McpServerTool(Name = "translation_validate"), Description("根据可信基线校验 JSONL 结果，返回差异和诊断供审阅。")]
    public Task<AgentReview> Validate(string jsonl, CancellationToken token) => Review(jsonl, false, token);

    [McpServerTool(Name = "translation_submit"), Description("提交结构校验通过的 JSONL 结果，供工作区审阅。")]
    public Task<AgentReview> Submit(string jsonl, CancellationToken token) => Review(jsonl, true, token);

    [McpServerTool(Name = "source_search"), Description("在当前项目已编入索引的源码中搜索文本，最多返回 200 处。")]
    public async Task<object> Search(string query, CancellationToken token) =>
        AgentProjectTools.Source(await scope.ReadAsync(token), null, query, 1, 200, token);

    [McpServerTool(Name = "source_read"), Description("读取索引内的源码片段，起始行从 1 开始。")]
    public async Task<object> Read(string path, int start, int limit, CancellationToken token) =>
        AgentProjectTools.Source(await scope.ReadAsync(token), path, null, start, limit, token);

    [McpServerTool(Name = "changes_preview"), Description("按当前磁盘基线重新审阅任务中已提交的普通译文。")]
    public async Task<AgentReview> Preview(CancellationToken token) => scope.Job.PreviewSubmitted(await scope.ReadAsync(token), token);

    [McpServerTool(Name = "changes_apply"), Description("应用本任务普通译文。需要用户在应用中授予此任务的有效写入会话。")]
    public async Task<AgentExecutionReport> Apply(CancellationToken token) => await new AgentExecution(scope.Job)
        .ApplyAsync(await scope.ReadAsync(token), Environment.GetEnvironmentVariable("RLS_AGENT_SESSION"), token);

    [McpServerTool(Name = "extra_scan"), Description("静态扫描额外文本，返回候选及源码位置。")]
    public async Task<object> Extra(CancellationToken token) =>
        await new AgentProjectTools().ExtraAsync(await scope.ReadAsync(token), token);

    [McpServerTool(Name = "replace_list"), Description("读取受管 Replace 区块的规则顺序、位置和代码原文。")]
    public async Task<object> ExistingRules(CancellationToken token) =>
        await new AgentProjectTools().ReadRulesAsync(await scope.ReadAsync(token), token);

    [McpServerTool(Name = "replace_validate"), Description("对项目原文、译文和额外字符串检查 Replace 匹配与规则冲突。")]
    public async Task<object> Rules(ReplacementRule[] rules, CancellationToken token) =>
        new AgentProjectTools().ValidateRules(await scope.ReadAsync(token), rules);

    [McpServerTool(Name = "patch_read"), Description("读取当前语言的受管补丁。")]
    public async Task<object> PatchRead(CancellationToken token) =>
        await new AgentProjectTools().PatchAsync(await scope.ReadAsync(token), null, token);

    [McpServerTool(Name = "patch_preview"), Description("按结构化模块参数生成补丁预览，供人工审阅。")]
    public async Task<object> PatchPreview(AgentPatchInput proposal, CancellationToken token) =>
        await new AgentProjectTools().PatchAsync(await scope.ReadAsync(token), proposal, token);

    [McpServerTool(Name = "extra_propose"), Description("基于当前额外文本扫描证据提交额外字符串提案。")]
    public Task<AgentPatchChange> ExtraProposal(Dictionary<string, string> strings, string reason, CancellationToken token) =>
        Propose(new(PatchModuleKind.ExtraStrings, null, null, strings, reason), token);

    [McpServerTool(Name = "replace_propose"), Description("提交带来源理由的 Replace 规则及受管模块差异。")]
    public Task<AgentPatchChange> RuleProposal(ReplacementRule[] rules, string reason, CancellationToken token) =>
        Propose(new(PatchModuleKind.ReplacementRules, null, rules, null, reason), token);

    [McpServerTool(Name = "patch_propose"), Description("登记补丁提案、理由及生成时的文件基线，返回可审阅的差异标识。")]
    public async Task<AgentPatchChange> Propose(AgentPatchInput proposal, CancellationToken token) =>
        await new AgentExecution(scope.Job).ProposePatchAsync(await scope.ReadAsync(token), proposal, token);

    [McpServerTool(Name = "patch_apply"), Description("按具体授权应用已登记的标准模块；自定义代码由桌面界面逐项确认。")]
    public async Task<AgentExecutionReport> ApplyPatch(string id, CancellationToken token) =>
        await new AgentExecution(scope.Job).ApplyPatchAsync(await scope.ReadAsync(token), id,
            Environment.GetEnvironmentVariable("RLS_AGENT_SESSION"), token);

    [McpServerTool(Name = "glossary_propose"), Description("提出带源码证据的术语、人物、风格或剧情记忆修订。")]
    public async Task<object> Memory(MemoryProposal proposal, CancellationToken token)
    {
        var project = await scope.ReadAsync(token);
        return new
        {
            revision = new AgentMemory(AgentJob.DefaultRegistry, scope.Job.Manifest.ProjectId, project.Language)
            .Propose(project, scope.Job, proposal)
        };
    }

    [McpServerTool(Name = "glossary_list"), Description("项目共享记忆，包括来源、版本及人工确认状态。")]
    public object Memories() => new AgentMemory(AgentJob.DefaultRegistry, scope.Job.Manifest.ProjectId, scope.Language).List();

    private async Task<AgentReview> Review(string jsonl, bool submit, CancellationToken token)
    {
        if (Encoding.UTF8.GetByteCount(jsonl) > 8 * 1024 * 1024) throw new InvalidDataException("单次结果超限。");
        var snapshot = await scope.ReadAsync(token);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(jsonl));
        return scope.Job.Review(snapshot, stream, submit, token);
    }
}
