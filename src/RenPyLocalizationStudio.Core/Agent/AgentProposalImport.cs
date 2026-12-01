using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>离线提案的来源成员（相对包根路径，'/' 分隔）。</summary>
public enum AgentProposalSource { ExtraText, Patch, Memory, Report }

public static class AgentProposalPaths
{
    public const string ExtraText = "extra_text/proposals/";
    public const string Patch = "patches/proposed/";
    public const string Memory = "memory/proposals/";
    public const string Report = "reports/";

    /// <summary>单个 JSON 提案（额外文本、补丁、记忆）的大小上限。</summary>
    public const int MaxProposalBytes = 256 * 1024;

    /// <summary>单份报告的大小上限；报告只保存原文并在内容哈希去重后写入任务登记。</summary>
    public const int MaxReportBytes = 1024 * 1024;

    private const int MaxMemories = 200;
    private const int MaxPatches = 1000;
    private const int MaxReports = 100;
    private const int ReportNameLength = 24;

    internal static bool IsJson(string name) => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按路径严格分类：只接受四类目录下的 *.json。分类按 '/' 段精确匹配且区分大小写，
    /// 因此提案副本放到其他目录、或 reports/quotes.json 这类报告不会混入补丁提案。
    /// </summary>
    public static bool TryClassify(string path, out AgentProposalSource source, out string name)
    {
        foreach (var (directory, kind) in new[] { (ExtraText, AgentProposalSource.ExtraText), (Patch, AgentProposalSource.Patch),
                     (Memory, AgentProposalSource.Memory), (Report, AgentProposalSource.Report) })
        {
            if (!path.StartsWith(directory, StringComparison.Ordinal)) continue;
            source = kind;
            name = path[directory.Length..];
            return !name.Contains('/') && IsJson(name);
        }
        source = default;
        name = "";
        return false;
    }

    /// <summary>每类成员的单次登记上限；达到上限后该类别其余成员逐项拒绝。</summary>
    public static int MaxCount(AgentProposalSource source) => source switch
    {
        AgentProposalSource.ExtraText or AgentProposalSource.Memory => MaxMemories,
        AgentProposalSource.Patch => MaxPatches,
        _ => MaxReports
    };

    /// <summary>报告在任务登记内的固定文件名：只由内容哈希派生，不含来源名，避免路径穿越与同名覆盖。</summary>
    public static string ReportFileName(string sha256) => sha256[..ReportNameLength].ToLowerInvariant() + ".json";
}

/// <summary>包内一处证据；路径必须是任务源码基线中的文件，行号在登记记忆时由读取方核对。</summary>
public sealed record AgentProposalEvidence(string Path, int Line, string? Quote = null);

/// <summary>额外文本提案：Kind 必须是 ExtraStrings；兼容 Entry 增量操作或旧版 Strings（视为全部 Add）。</summary>
public sealed record AgentExtraTextProposal(AgentPatchInput Proposal, IReadOnlyList<AgentProposalEvidence>? Evidence = null);

/// <summary>
/// 补丁提案：Kind 为 ReplacementRules、DefaultLanguage、PreferencesLanguage、FontOverride 或 CustomCode。
/// 自定义代码只登记为待人工确认的提案，离线登记不授予任何写入范围。
/// </summary>
public sealed record AgentPatchProposal(AgentPatchInput Patch, IReadOnlyList<AgentProposalEvidence>? Evidence = null);

/// <summary>记忆提案文件：一项或多项人物、术语、剧情等记忆修订，每项自带理由与源码证据。</summary>
public sealed record AgentMemoryProposalFile(MemoryProposal[] Proposals);

/// <summary>Agent 提交的离线报告；结构校验通过后按内容哈希去重写入任务登记。</summary>
public sealed record AgentOfflineReport(string Source, string FileName, string Sha256, long Bytes)
{
    public string RelativePath => "reports/" + FileName;
}

public enum AgentProposalState { Registered, Duplicate, Rejected }

/// <summary>一个提案成员的逐项结果。Id 为已登记的提案/报告标识，未登记时为来源路径。</summary>
public sealed record AgentProposalItem(int Index, AgentProposalSource Source, string File, AgentProposalState State, string? Id, string Message);

/// <summary>提案登记汇总：按来源的已登记计数与逐项状态；单项失败不阻塞其他成员。</summary>
public sealed record AgentProposalOutcome(string Package, int Registered, int Duplicates, int Rejected,
    IReadOnlyDictionary<string, int> RegisteredBySource, IReadOnlyList<AgentProposalItem> Items, IReadOnlyList<AgentOfflineReport> Reports)
{
    public string Summary => $"登记 {Registered} 项，去重 {Duplicates} 项，拒绝 {Rejected} 项。";
}

/// <summary>
/// 离线非译文提案登记：只读、不应用、不执行。
/// 成员读取复用 AgentResultPackage 的 ZIP/文件夹统一入口（清单与只读哈希已校验），按目录严格分类并逐类型限大小、限数量；
/// 补丁（含额外文本、Replace、标准模块、自定义代码）交 ProposePatchAsync，人物/术语/剧情交 AgentMemory.Propose；
/// 报告先通过 JSON 校验，再以内容哈希命名的固定文件名写入任务登记，按哈希去重。
/// </summary>
public sealed class AgentProposalImporter
{
    private const int MaxEvidence = 20;
    private const int MaxEvidenceChars = 2000;
    private const int MaxReasonChars = 4000;

    private readonly AgentJob _job;
    public AgentProposalImporter(AgentJob job) => _job = job;

    /// <summary>
    /// 汇总入口：读取离线包（ZIP 或文件夹）中的提案与报告并逐项登记。
    /// snapshot 须为重新分析后的项目且与任务一致；registry 用于定位记忆库，缺省按 AgentJob.DefaultRegistry 解析。
    /// 只有包不可信（结构、清单或只读哈希不符）时才抛出异常，逐项结果见返回汇总。
    /// </summary>
    internal async Task<AgentProposalOutcome> ImportAsync(ProjectSnapshot snapshot, string package, PackageSource source, CancellationToken token)
    {
        if (_job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || snapshot.Language != _job.Manifest.Language)
            throw new InvalidDataException("任务项目或语言不匹配，请重新导出任务。");
        var execution = new AgentExecution(_job);
        var memory = new Lazy<AgentMemory>(() => new AgentMemory(AgentJob.RegistryForDirectory(_job.DirectoryPath),
            _job.Manifest.ProjectId, snapshot.Language));
        var counts = new Dictionary<AgentProposalSource, int>();
        var items = new List<AgentProposalItem>();
        var reports = new List<AgentOfflineReport>();
        var registered = 0;
        var duplicates = 0;
        var rejected = 0;
        var index = 0;
        foreach (var member in source.Proposals.OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            index++;
            AgentProposalItem item;
            AgentOfflineReport? report;
            try
            {
                (item, report) = await RegisterAsync(snapshot, execution, memory, member, index, counts, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException)
            {
                AgentProposalPaths.TryClassify(member.Path, out var kind, out _);
                item = new(index, kind, member.Path, AgentProposalState.Rejected, null, exception.Message);
                report = null;
            }
            items.Add(item);
            switch (item.State)
            {
                case AgentProposalState.Registered:
                    registered++;
                    counts[item.Source] = counts.GetValueOrDefault(item.Source) + 1;
                    if (report is not null) reports.Add(report);
                    break;
                case AgentProposalState.Duplicate:
                    duplicates++;
                    if (report is not null) reports.Add(report);
                    break;
                default:
                    rejected++;
                    break;
            }
        }
        var bySource = counts.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value, StringComparer.Ordinal);
        return new AgentProposalOutcome(package, registered, duplicates, rejected, bySource, items, reports);
    }

    private async Task<(AgentProposalItem Item, AgentOfflineReport? Report)> RegisterAsync(ProjectSnapshot snapshot, AgentExecution execution,
        Lazy<AgentMemory> memory, PackageMember member, int index, IReadOnlyDictionary<AgentProposalSource, int> counts, CancellationToken token)
    {
        if (!AgentProposalPaths.TryClassify(member.Path, out var source, out _))
            throw new InvalidDataException("仅接受 extra_text/proposals、patches/proposed、memory/proposals 与 reports 目录下的 *.json。");
        var limit = AgentProposalPaths.MaxCount(source);
        if (counts.GetValueOrDefault(source) >= limit)
            throw new InvalidDataException($"{Name(source)}超过单次上限 {limit} 项，该类别其余成员未登记。");
        var maxBytes = source == AgentProposalSource.Report ? AgentProposalPaths.MaxReportBytes : AgentProposalPaths.MaxProposalBytes;
        if (member.Length > maxBytes) throw new InvalidDataException($"成员超过 {maxBytes / 1024} KiB 上限。");
        using var stream = member.Open(token);
        if (source == AgentProposalSource.Report) return RegisterReport(member.Path, stream, maxBytes, index, source);
        var bytes = ReadBounded(stream, maxBytes);
        try
        {
            return source switch
            {
                AgentProposalSource.ExtraText => (await RegisterExtraTextAsync(snapshot, execution, member.Path, ReadJson<AgentExtraTextProposal>(bytes), index, token).ConfigureAwait(false), null),
                AgentProposalSource.Patch => (await RegisterPatchAsync(snapshot, execution, member.Path, ReadJson<AgentPatchProposal>(bytes), index, token).ConfigureAwait(false), null),
                _ => (RegisterMemory(snapshot, memory.Value, member.Path, ReadJson<AgentMemoryProposalFile>(bytes), index), null)
            };
        }
        catch (JsonException ex) { throw new InvalidDataException("提案字段不符合协议：" + ex.Message); }
    }

    private async Task<AgentProposalItem> RegisterExtraTextAsync(ProjectSnapshot snapshot, AgentExecution execution, string file,
        AgentExtraTextProposal request, int index, CancellationToken token)
    {
        if (request.Proposal is not { Kind: PatchModuleKind.ExtraStrings } proposal) throw new InvalidDataException("额外文本提案缺少补丁内容或类型不是 ExtraStrings。");
        CheckReason(proposal.Reason);
        var evidence = CheckEvidence(snapshot, request.Evidence);
        var operations = AgentProjectTools.ExtraOperations(proposal);
        if (operations.Length is 0 or > 4096) throw new InvalidDataException("额外文本提案条目为空或超过 4096 条。");
        if (operations.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Old) || entry.Old.Length > 4096 || (entry.New?.Length ?? 0) > 4096))
            throw new InvalidDataException("额外文本提案含空原文或单条超限。");
        var change = await execution.ProposePatchAsync(snapshot, proposal with { Evidence = evidence }, token).ConfigureAwait(false);
        return new(index, AgentProposalSource.ExtraText, file, AgentProposalState.Registered, change.Id, Describe(evidence, proposal.Reason));
    }

    private async Task<AgentProposalItem> RegisterPatchAsync(ProjectSnapshot snapshot, AgentExecution execution, string file,
        AgentPatchProposal request, int index, CancellationToken token)
    {
        if (request.Patch is not { } patch || !Enum.IsDefined(patch.Kind)) throw new InvalidDataException("补丁提案缺少补丁内容或类型无效。");
        if (patch.Kind == PatchModuleKind.ExtraStrings) throw new InvalidDataException("额外文本请放入 extra_text/proposals，使用 Entry/Strings 条目。");
        CheckReason(patch.Reason);
        var evidence = CheckEvidence(snapshot, request.Evidence);
        if (patch.Kind == PatchModuleKind.ReplacementRules)
        {
            // Replace 增量与整体规则只可选其一，避免合并口径歧义；数量上限与 GUI 相同。
            if (patch.Replace is not null && patch.Rules is { Length: > 0 }) throw new InvalidDataException("Replace 增量与整体规则不能同时给出。");
            if (patch.Replace is { } replace)
            {
                if (!Enum.IsDefined(replace.Mode)) throw new InvalidDataException("Replace 增量模式无效。");
                if (replace.Rules is { Length: > 1024 }) throw new InvalidDataException("单次 Replace 规则数超过 1024。");
            }
            else if (patch.Rules is not { Length: > 0 } rules) throw new InvalidDataException("Replace 提案缺少规则。");
            else if (rules.Length > 1024) throw new InvalidDataException("单次 Replace 规则数超过 1024。");
        }
        var change = await execution.ProposePatchAsync(snapshot, patch with { Evidence = evidence }, token).ConfigureAwait(false);
        return new(index, AgentProposalSource.Patch, file, AgentProposalState.Registered, change.Id, Describe(evidence, patch.Reason));
    }

    private AgentProposalItem RegisterMemory(ProjectSnapshot snapshot, AgentMemory memory, string file,
        AgentMemoryProposalFile request, int index)
    {
        if (request.Proposals is not { Length: > 0 }) throw new InvalidDataException("记忆提案文件为空。");
        if (request.Proposals.Length > 200) throw new InvalidDataException("单个记忆提案文件超过 200 项。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var revisions = new List<long>();
        foreach (var proposal in request.Proposals)
        {
            // 文件内按内容去重；跨文件重复由 AgentMemory 的摘要保持幂等。
            if (!seen.Add(JsonSerializer.Serialize(proposal, AgentPackage.Json))) continue;
            revisions.Add(memory.Propose(snapshot, _job, proposal));
        }
        return new(index, AgentProposalSource.Memory, file, AgentProposalState.Registered, string.Join(",", revisions),
            $"记忆修订 {revisions.Count} 项（{string.Join("、", request.Proposals.Select(item => item.Kind).Distinct())}）。");
    }

    private (AgentProposalItem Item, AgentOfflineReport Report) RegisterReport(string file, Stream stream, int maxBytes, int index, AgentProposalSource source)
    {
        var bytes = ReadBounded(stream, maxBytes);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new InvalidDataException("报告不是有效 UTF-8。"); }
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("报告必须是 JSON 对象。");
        }
        catch (JsonException ex) { throw new InvalidDataException("报告不是合法 JSON：" + ex.Message); }
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var name = AgentProposalPaths.ReportFileName(sha);
        var directory = Path.Combine(_job.DirectoryPath, "reports");
        var target = Path.Combine(directory, name);
        var report = new AgentOfflineReport(file, name, sha, bytes.Length);
        if (File.Exists(target))
        {
            if (File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                return (new(index, source, file, AgentProposalState.Duplicate, sha, $"报告已登记：{report.RelativePath}。"), report);
            throw new InvalidDataException($"登记内已有同名但内容不同的报告：{report.RelativePath}，请人工核查后清理。");
        }
        // 固定文件名只由内容哈希派生；先写临时文件再原子改名，并发写入同一报告只会留下完整的一份。
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            try { File.Move(temporary, target); }
            catch (IOException) when (File.Exists(target))
            {
                if (File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                    return (new(index, source, file, AgentProposalState.Duplicate, sha, $"报告已登记：{report.RelativePath}。"), report);
                throw new InvalidDataException($"登记内已有同名但内容不同的报告：{report.RelativePath}，请人工核查后清理。");
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return (new(index, source, file, AgentProposalState.Registered, sha, $"报告已登记：{report.RelativePath}。"), report);
    }

    /// <summary>读取成员全部字节并在超过上限时立即停止，不把超限内容读入内存。</summary>
    private static byte[] ReadBounded(Stream stream, int maxBytes)
    {
        using var bounded = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (bounded.Length + read > maxBytes) throw new InvalidDataException($"成员超过 {maxBytes / 1024} KiB 上限。");
            bounded.Write(buffer, 0, read);
        }
        if (bounded.Length == 0) throw new InvalidDataException("成员为空。");
        return bounded.ToArray();
    }

    /// <summary>提案必须是 UTF-8 JSON 对象，且字段严格匹配协议（未知字段、数组与 null 均拒绝）。</summary>
    private static T ReadJson<T>(byte[] bytes) where T : class
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble))
        {
            span = span[3..];
            bytes = bytes[3..];
        }
        if (span.Length == 0) throw new InvalidDataException("提案为空。");
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("提案必须是 JSON 对象。");
        }
        catch (JsonException ex) { throw new InvalidDataException("提案不是合法 JSON：" + ex.Message); }
        return JsonSerializer.Deserialize<T>(bytes, AgentPackage.Json) ?? throw new InvalidDataException("提案为空。");
    }

    private static void CheckReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new InvalidDataException("提案缺少理由。");
        if (reason.Length > MaxReasonChars) throw new InvalidDataException("提案理由超长。");
    }

    /// <summary>证据路径必须是任务源码基线中的文件（区分大小写）；行号与内容由对应的登记入口核对。</summary>
    private static IReadOnlyList<AgentProposalEvidence> CheckEvidence(ProjectSnapshot snapshot, IReadOnlyList<AgentProposalEvidence>? evidence)
    {
        if (evidence is not { Count: > 0 }) return [];
        if (evidence.Count > MaxEvidence) throw new InvalidDataException($"证据条目超过 {MaxEvidence} 条。");
        foreach (var item in evidence)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Path) || item.Line < 1 || (item.Quote?.Length ?? 0) > MaxEvidenceChars)
                throw new InvalidDataException("证据缺少路径、行号或引用超限。");
            var line = AgentProjectTools.Source(snapshot, item.Path, null, item.Line, 1, default).SingleOrDefault();
            if (line is null || line.Line != item.Line ||
                item.Quote is { Length: > 0 } quote && !line.Text.Contains(quote, StringComparison.Ordinal))
                throw new InvalidDataException($"证据与任务源码不匹配：{item.Path}:{item.Line}。");
        }
        return evidence;
    }

    private static string Describe(IReadOnlyList<AgentProposalEvidence> evidence, string reason) =>
        evidence.Count == 0 ? "已登记提案，理由：" + reason
            : $"已登记提案，理由：{reason}；证据：{string.Join("；", evidence.Select(item => $"{item.Path}:{item.Line}"))}";


    private static string Name(AgentProposalSource source) => source switch
    {
        AgentProposalSource.ExtraText => "额外文本提案",
        AgentProposalSource.Patch => "补丁提案",
        AgentProposalSource.Memory => "记忆提案",
        _ => "报告"
    };
}
