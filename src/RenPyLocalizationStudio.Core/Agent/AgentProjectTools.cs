using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentSourceLine(string Path, int Line, string Text);
/// <summary>
/// 补丁提案。Entry 为额外字符串的增量操作；ReplaceScope 仅用于 ReplaceAll 的明确范围。
/// [JsonIgnore] 字段只用于内存传递，不写入协议文件。
/// </summary>
public sealed record AgentPatchInput(PatchModuleKind Kind, string? Value, ReplacementRule[]? Rules,
    Dictionary<string, string>? Strings, string Reason)
{
    public AgentExtraEntry[]? Entry { get; init; }
    public string[]? ReplaceScope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<AgentProposalEvidence>? Evidence { get; init; }
    /// <summary>Replace 增量请求（Append/Update/Remove/Reorder/Disable/Enable）；为空时 Rules 为整体重写。</summary>
    public AgentReplaceRequest? Replace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ReplaceAll { get; init; }
    [JsonIgnore] public string? TargetPath { get; init; }
}

public sealed class AgentProjectTools
{
    private readonly FileSystemService _files = new();
    private readonly ReplacementRuleService _rules = new();

    public static IReadOnlyList<AgentSourceLine> Source(ProjectSnapshot project, string? path, string? query,
        int start, int limit, CancellationToken token)
    {
        if (start < 1 || limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        if (path is null && string.IsNullOrWhiteSpace(query)) throw new ArgumentException("请输入检索词。");
        if (path != null && !project.Sources.Any(file => file.RelativePath == path)) throw new InvalidDataException("文件未收录于该项目源码索引。");
        var matches = new List<AgentSourceLine>();
        foreach (var file in project.Sources.Where(file => path is null || file.RelativePath == path))
        {
            using var reader = new StringReader(file.File.Text);
            var line = 0;
            while (reader.ReadLine() is { } text)
            {
                token.ThrowIfCancellationRequested();
                line++;
                if (line < start || query != null && !text.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                matches.Add(new(file.RelativePath, line, text));
                if (matches.Count == limit) return matches;
            }
        }
        return matches;
    }

    public async Task<ExtraTextScanSummary> ExtraAsync(ProjectSnapshot snapshot, CancellationToken token)
    {
        var scan = await new ExtraTextScanService(_files).ExecuteAsync(new(new(snapshot.ProjectRoot), snapshot.Language),
            new Progress<ToolOperationProgress>(), token);
        token.ThrowIfCancellationRequested();
        return scan.IsSuccess && scan.Value != null ? scan.Value : throw new InvalidDataException(string.Join("\n", scan.Diagnostics.Select(d => d.Message)));
    }

    public async Task<object> ReadRulesAsync(ProjectSnapshot snapshot, CancellationToken token)
    {
        var patch = await PatchAsync(snapshot, null, token).ConfigureAwait(false);
        if (!patch.IsSuccess || patch.Value == null) throw new InvalidDataException(string.Join("\n", patch.Diagnostics.Select(d => d.Message)));
        var lines = patch.Value.OriginalText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inside = false;
        var number = 0;
        var rows = new List<object>();
        var statements = new List<string>();
        var pattern = new Regex("""^s = s\.replace\("(?<a>(?:\\.|[^"\\])*)", "(?<b>(?:\\.|[^"\\])*)"\)$""",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        foreach (var line in lines)
        {
            number++;
            var statement = line.Trim();
            if (statement == "# RLS-ZZZ-BEGIN REPLACEMENTRULES") { inside = true; continue; }
            if (statement == "# RLS-ZZZ-END REPLACEMENTRULES") { inside = false; continue; }
            if (!inside) continue;
            statements.Add(line);
            var match = pattern.Match(statement);
            if (match.Success) rows.Add(new
            {
                order = rows.Count,
                line = number,
                source = TextUtilities.UnescapeRenPyString(match.Groups["a"].Value),
                replacement = TextUtilities.UnescapeRenPyString(match.Groups["b"].Value)
            });
        }
        return new { patch.Value.RelativePath, rules = rows, managedSource = statements };
    }

    /// <summary>顺序必须唯一，否则“按 Order 排序”的结果依赖输入顺序，无法稳定复现。</summary>
    public static void ValidateOrder(IReadOnlyList<ReplacementRule> rules)
    {
        var duplicateOrders = rules.Where(rule => rule.Enabled).GroupBy(rule => rule.Order).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToArray();
        if (duplicateOrders.Length > 0)
            throw new InvalidDataException($"Replace 规则顺序重复：{string.Join("、", duplicateOrders.Take(5))}；请为每条规则指定唯一顺序。");
    }

    public OperationResult<ReplacementValidationSummary> ValidateRules(ProjectSnapshot snapshot, ReplacementRule[] rules)
    {
        if (rules.Length > 1024 || rules.Any(rule => rule is null || rule.Source is null || rule.Replacement is null))
            throw new InvalidDataException("规则缺少字段或单次规则数超限。");
        ValidateOrder(rules);
        var corpus = TranslationReadSnapshot.Capture(snapshot).SelectMany(row => new[] { row.Original, row.Translation })
            .Concat(snapshot.Sources.SelectMany(doc => doc.StringOccurrences.Select(candidate => candidate.Text)))
            .Where(text => !string.IsNullOrEmpty(text)).Select(text => text!).ToArray();
        return _rules.Validate(new(rules, corpus));
    }

    public Task<OperationResult<ManagedPatchPreview>> PatchAsync(ProjectSnapshot project, AgentPatchInput? proposal, CancellationToken token) =>
        new ManagedPatchService(_files).PreviewAsync(BuildPatch(project, proposal), new Progress<ToolOperationProgress>(), token);

    internal ManagedPatchRequest BuildPatch(ProjectSnapshot project, AgentPatchInput? proposal)
    {
        var language = project.Language;
        if (!Regex.IsMatch(language, @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("无效的 Ren'Py 语言标识。");
        var patch = new ManagedPatchService(_files);
        var root = new ProjectRoot(project.ProjectRoot);
        var target = ProjectLayout.UnderGame(root, "tl", language, "zzz.rpy");
        if (proposal == null) return new(root, target, []);
        if (string.IsNullOrWhiteSpace(proposal.Reason)) throw new InvalidDataException("请提供补丁变更理由。");
        var value = proposal.Value;
        if (proposal.Kind == PatchModuleKind.ExtraStrings)
            return BuildExtraStrings(project, proposal, root, language);
        var validation = proposal.Kind == PatchModuleKind.ReplacementRules && proposal.Rules != null ? ValidateRules(project, proposal.Rules) : null;
        var errors = validation?.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray() ?? [];
        if (errors.Length > 0)
            throw new InvalidDataException(string.Join("；", errors.Select(diagnostic => $"{diagnostic.Code} {diagnostic.Message}")));
        var module = proposal.Kind switch
        {
            PatchModuleKind.DefaultLanguage => patch.CreateDefaultLanguageModule(language),
            PatchModuleKind.PreferencesLanguage when !string.IsNullOrWhiteSpace(value) => patch.CreatePreferencesLanguageModule(language, value),
            PatchModuleKind.FontOverride when value != null && project.GameDirectory is { } game &&
                _files.ValidateProjectPath(new(game), value) is { IsSuccess: true, Value: { } font } && File.Exists(font.FullPath) &&
                new[] { ".ttf", ".otf", ".ttc" }.Contains(Path.GetExtension(value), StringComparer.OrdinalIgnoreCase) => patch.CreateFontModule(language, value),
            // Replace 增量：同一受管区块内按规则 Id 增删改序，结果仍需通过错误级校验。
            PatchModuleKind.ReplacementRules => new(PatchModuleKind.ReplacementRules, _rules.GenerateRenPyCode(language,
                proposal.Replace is { } replace ? ApplyReplace(replace, ReadReplacementRules(project)) : proposal.Rules ?? throw new InvalidDataException("Replace 提案缺少规则。"))),
            PatchModuleKind.CustomCode when !string.IsNullOrWhiteSpace(value) => patch.CreateCustomCodeModule(value),
            _ => throw new InvalidDataException("补丁参数无效或规则未通过验证。")
        };
        return new(root, target, [module]);
    }

    /// <summary>额外字符串按结构化条目增量合并：读取受管区块、应用操作、返回完整替换模块。</summary>
    private ManagedPatchRequest BuildExtraStrings(ProjectSnapshot project, AgentPatchInput proposal, ProjectRoot root, string language)
    {
        var extra = ReadExtraStrings(project);
        if (extra.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            throw new InvalidDataException(string.Join("；", extra.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var operations = ExtraOperations(proposal);
        if (operations.Length > 4096) throw new InvalidDataException("单次额外字符串操作过多。");
        var (merged, outcomes) = AgentExtraStrings.Merge(extra.Entries, operations, language);
        var errors = outcomes.Where(outcome => outcome.State is "conflict" or "invalid").ToArray();
        if (errors.Length > 0)
            throw new InvalidDataException(string.Join("；", errors.Take(20).Select(outcome => $"{outcome.Old}：{outcome.Message}")));
        if (proposal.ReplaceAll)
        {
            var reset = AgentExtraStrings.InspectReset(extra.Entries, extra.RelativePath, language, proposal.ReplaceScope,
                merged.Select(entry => entry.Old).ToArray());
            if (reset.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException(string.Join("；", reset.Diagnostics.Select(diagnostic => diagnostic.Message)));
            var resetModule = new ManagedPatchService(_files).CreateExtraStringsModule(language, merged);
            return new(root, extra.RelativePath, []) { ReplaceAll = resetModule, ReplaceScope = reset.Scope };
        }
        AgentExtraStrings.ValidateTarget(extra.RelativePath, language);
        return new(root, extra.RelativePath, [new ManagedPatchService(_files).CreateExtraStringsModule(language, merged)]);
    }

    /// <summary>
    /// 应用 Replace 增量请求到当前受管规则。稳定身份为规则 Id：Update 覆盖同 Id 规则，Remove/Disable 按 Id 操作，
    /// Reorder 按给定 Id 顺序重排（未列出的保持原相对顺序），最后统一重排 Order 为 0..n-1。
    /// </summary>
    public static ReplacementRule[] ApplyReplace(AgentReplaceRequest request, IReadOnlyList<ReplacementRule> current)
    {
        if (current.Count > 1024) throw new InvalidDataException("规则数量超限。");
        var rules = current.ToList();
        var byId = rules.ToDictionary(rule => rule.Id);
        switch (request.Mode)
        {
            case AgentReplaceMode.Always:
                rules = (request.Rules ?? throw new InvalidDataException("Replace 提案缺少规则。")).ToList();
                break;
            case AgentReplaceMode.Append:
                foreach (var rule in request.Rules ?? [])
                {
                    if (byId.ContainsKey(rule.Id)) throw new InvalidDataException($"规则标识已存在，请改用 Update：{rule.Id}。");
                    rules.Add(rule with { Order = rules.Count });
                    byId[rule.Id] = rules[^1];
                }
                break;
            case AgentReplaceMode.Update:
                foreach (var rule in request.Rules ?? [])
                {
                    if (!byId.ContainsKey(rule.Id)) throw new InvalidDataException($"未知规则标识：{rule.Id}。");
                    rules[rules.FindIndex(existing => existing.Id == rule.Id)] = rule;
                    byId[rule.Id] = rule;
                }
                break;
            case AgentReplaceMode.Remove:
                foreach (var id in request.Remove ?? [])
                    if (!byId.ContainsKey(id)) throw new InvalidDataException($"未知规则标识：{id}。");
                var removed = (request.Remove ?? []).ToHashSet();
                rules.RemoveAll(rule => removed.Contains(rule.Id));
                break;
            case AgentReplaceMode.Disable:
                foreach (var id in request.Disable ?? [])
                {
                    if (!byId.TryGetValue(id, out var rule)) throw new InvalidDataException($"未知规则标识：{id}。");
                    rules[rules.IndexOf(rule)] = rule with { Enabled = false };
                }
                break;
            case AgentReplaceMode.Enable:
                foreach (var rule in request.Rules ?? [])
                {
                    if (!byId.TryGetValue(rule.Id, out var existing)) throw new InvalidDataException($"未知规则标识：{rule.Id}。");
                    rules[rules.IndexOf(existing)] = rule with { Enabled = true, Order = existing.Order };
                }
                break;
            case AgentReplaceMode.Reorder:
                var order = request.Order ?? throw new InvalidDataException("重排必须给出完整规则顺序。");
                if (order.Length != rules.Count || order.Distinct().Count() != order.Length || order.Any(id => !byId.ContainsKey(id)))
                    throw new InvalidDataException("重排顺序必须恰好包含当前全部规则标识，各一次。");
                rules = order.Select((id, index) => byId[id] with { Order = index }).ToList();
                break;
            default:
                throw new InvalidDataException("未知的 Replace 增量模式。");
        }
        if (rules.Count > 1024) throw new InvalidDataException("规则数量超限。");
        return rules.Select((rule, index) => rule with { Order = index }).ToArray();
    }

    /// <summary>统一读取额外字符串操作：新协议用 Entry；旧协议 Strings 等价于全部 Add。</summary>
    public static AgentExtraEntry[] ExtraOperations(AgentPatchInput proposal) =>
        proposal.Entry is { Length: > 0 } entries
            ? entries
            : proposal.Strings?.Select(pair => new AgentExtraEntry(AgentExtraOperation.Add, pair.Key, pair.Value)).ToArray()
              ?? throw new InvalidDataException("额外字符串提案缺少条目。");

    /// <summary>读取 zzz.rpy 受管 Replace 区块中的当前规则（按其书写顺序），用于增量编辑与稳定身份核对。</summary>
    public IReadOnlyList<ReplacementRule> ReadReplacementRules(ProjectSnapshot project)
    {
        var patch = PatchAsync(project, null, CancellationToken.None).GetAwaiter().GetResult();
        var text = patch.Value?.OriginalText ?? string.Empty;
        var block = ManagedBlock(text, "REPLACEMENTRULES") ?? [];
        var pattern = new Regex("""^\s*s = s\.replace\("(?<a>(?:\\.|[^"\\])*)", "(?<b>(?:\\.|[^"\\])*)"\)\s*$""",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var rules = new List<ReplacementRule>();
        foreach (var line in block)
        {
            // 只有替换语句定义规则：模块骨架（init python、def、语言判断、返回与函数登记）保持原样，不参与增量编辑。
            if (!line.TrimStart().StartsWith("s = s.replace(", StringComparison.Ordinal)) continue;
            var match = pattern.Match(line);
            if (!match.Success) throw new InvalidDataException("受管 Replace 区块包含无法识别的替换语句：" + line.Trim());
            var source = TextUtilities.UnescapeRenPyString(match.Groups["a"].Value);
            var replacement = TextUtilities.UnescapeRenPyString(match.Groups["b"].Value);
            // 稳定身份：同一原文在区块中只有一个定义，以原文推导固定 Guid，跨读取与修改保持不变。
            var id = new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("rls-replace:" + source)));
            rules.Add(new ReplacementRule(id, source, replacement, true, rules.Count));
        }
        return rules;
    }

    /// <summary>读取当前额外字符串受管文件；缺失时返回空集合。只解析本文件，不受 zzz.rpy 影响。</summary>
    public ExtraStringsState ReadExtraStrings(ProjectSnapshot project)
    {
        var root = new ProjectRoot(project.ProjectRoot);
        var relative = AgentExtraStrings.RelativePath(project.Language);
        var diagnostics = new List<Diagnostic>();
        var path = _files.ValidateProjectPath(root, relative);
        if (!path.IsSuccess || path.Value is null) return new(relative, null, [], diagnostics.Concat(path.Diagnostics).ToArray(), false);
        if (!File.Exists(path.Value.FullPath)) return new(relative, null, [], diagnostics, false);
        Utf8TextFile file;
        try { file = Task.Run(() => Utf8TextFile.ReadAsync(path.Value.FullPath)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "EXTRA_STRINGS_READ_FAILED", $"无法读取额外字符串文件：{ex.Message}", relative));
            return new(relative, null, [], diagnostics, true);
        }
        var block = ManagedBlock(file.Text, "EXTRASTRINGS");
        var entries = block is null ? [] : AgentExtraStrings.Parse(block);
        var duplicates = entries.GroupBy(entry => entry.Old, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "EXTRA_STRINGS_DUPLICATE",
                $"受管额外字符串存在重复原文：{string.Join("、", duplicates.Take(5))}。", relative, Category: DiagnosticCategory.Patch));
        return new(relative, file, entries, diagnostics, true);
    }

    public static IReadOnlyList<string>? ManagedBlock(string text, string name)
    {
        var lines = TextUtilities.SliceLines(text).Select(line => line.Content).ToList();
        var begin = lines.FindIndex(line => line.Trim() == $"# RLS-ZZZ-BEGIN {name}");
        if (begin < 0) return null;
        var end = lines.FindIndex(begin + 1, line => line.Trim() == $"# RLS-ZZZ-END {name}");
        return end < 0 ? null : lines.GetRange(begin + 1, end - begin - 1);
    }
}

/// <summary>Replace 增量编辑：Always 整体重写规则（默认），Append/Update/Remove/Reorder 基于已读取规则的稳定 Id 逐项修改。</summary>
public enum AgentReplaceMode { Always, Append, Update, Remove, Reorder, Disable, Enable }

public sealed record AgentReplaceRequest(AgentReplaceMode Mode, ReplacementRule[]? Rules = null,
    Guid[]? Remove = null, Guid[]? Order = null, Guid[]? Disable = null);

/// <summary>受管额外字符串文件的真实状态；Exists 区分“未创建”和“已创建但无条目”。</summary>
public sealed record ExtraStringsState(string RelativePath, Utf8TextFile? File, IReadOnlyList<(string Old, string New)> Entries,
    IReadOnlyList<Diagnostic> Diagnostics, bool Exists);
