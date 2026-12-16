using System.Text;
using System.Text.RegularExpressions;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>额外字符串条目的增量操作。默认新增，更新与删除必须携带读取时的预期译文。</summary>
public enum AgentExtraOperation { Add, Update, Remove }

/// <summary>
/// 一条额外字符串操作。Expected 是该条目在受管区块中的当前译文；新建条目应为空串。
/// 携带预期值用于阻止外部修改或其他人审后静默覆盖。
/// </summary>
public sealed record AgentExtraEntry(
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))] AgentExtraOperation Operation,
    string Old,
    string? New = null,
    string? Expected = null);

/// <summary>额外字符串合并的逐项结果。State 取值：add、update、remove、unchanged、conflict、invalid、shared。</summary>
public sealed record AgentExtraOutcome(AgentExtraOperation Operation, string Old, string State, string Message);

/// <summary>ReplaceAll 的明确范围：affected 会消失的现有条目；unexpected 范围外但会被删除的条目。</summary>
public sealed record AgentExtraResetReport(
    IReadOnlyList<string> Scope,
    IReadOnlyList<string> Affected,
    IReadOnlyList<string> Unexpected,
    IReadOnlyList<Diagnostic> Diagnostics);

public static partial class AgentExtraStrings
{
    public const string ModuleFile = "rls_extra_strings.rpy";
    public const string BeginMarker = "# RLS-ZZZ-BEGIN EXTRASTRINGS";
    public const string EndMarker = "# RLS-ZZZ-END EXTRASTRINGS";

    public static string RelativePath(string language) => ProjectLayout.UnderGame(new ProjectRoot("."), "tl", language, ModuleFile);

    /// <summary>额外字符串只写这个受管文件；禁止把 Agent 额外字符串写入 zzz.rpy，避免两处定义同一 old。</summary>
    public static string ValidateTarget(string path, string language)
    {
        var normalized = path.Replace('\\', '/');
        var expected = RelativePath(language).Replace('\\', '/');
        if (!normalized.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"额外字符串只能写入 {expected}，不能写入 {normalized}；请改用受管模块提案。");
        return expected;
    }

    /// <summary>按结构化条目解析受管区块；标记外内容与其他受管模块不参与合并。</summary>
    public static IReadOnlyList<(string Old, string New)> Parse(IReadOnlyList<string> lines)
    {
        var entries = new List<(string Old, string New)>();
        string? pending = null;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (text.StartsWith("old ", StringComparison.Ordinal)) pending = Unquote(text[4..]);
            else if (text.StartsWith("new ", StringComparison.Ordinal) && pending is not null)
            {
                if (Unquote(text[4..]) is { } translated) entries.Add((pending, translated));
                pending = null;
            }
        }
        return entries;
    }

    public static string? Unquote(string value)
    {
        var text = value.Trim();
        if (text.Length < 2 || text[0] is not ('"' or '\'') || text[^1] != text[0]) return null;
        return TextUtilities.UnescapeRenPyString(text[1..^1]);
    }

    public static string Render(string language, IReadOnlyList<(string Old, string New)> entries)
    {
        var builder = new StringBuilder($"translate {language} strings:\n");
        foreach (var (oldText, newText) in entries)
            builder.Append("\n    old \"").Append(TextUtilities.EscapeRenPyString(oldText)).Append("\"\n    new \"")
                .Append(TextUtilities.EscapeRenPyString(newText)).Append("\"\n");
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 合并既有条目与本次操作。conflicts 收集无法安全合并的条目，供调用方阻止写入；
    /// warnings 记录来源共享、空原生译文等需要人工确认但仍可继续的条件。
    /// </summary>
    public static (List<(string Old, string New)> Entries, List<AgentExtraOutcome> Outcomes)
        Merge(IReadOnlyList<(string Old, string New)> existing, IEnumerable<AgentExtraEntry> operations, string language)
    {
        if (!Regex.IsMatch(language, @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("无效的 Ren'Py 语言标识。");
        var entries = existing.ToList();
        var outcomes = new List<AgentExtraOutcome>();
        var validator = new TranslationValidator();
        foreach (var operation in operations)
        {
            if (operation is null || string.IsNullOrWhiteSpace(operation.Old)) throw new InvalidDataException("额外字符串缺少原文。");
            if (operation.Old.Length > 4096 || (operation.New?.Length ?? 0) > 4096) throw new InvalidDataException("额外字符串单条长度超限。");
            var index = entries.FindIndex(entry => entry.Old == operation.Old);
            var current = index < 0 ? null : entries[index].New;
            switch (operation.Operation)
            {
                case AgentExtraOperation.Add:
                    if (current is not null)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "unchanged", "条目已存在于受管区块，未重复追加。"));
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(operation.New))
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "invalid", "新增条目缺少译文。"));
                        break;
                    }
                    if (validator.Validate(operation.Old, operation.New!).Count > 0)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "invalid", "译文占位符或文本标签与原文不一致。"));
                        break;
                    }
                    entries.Add((operation.Old, operation.New));
                    outcomes.Add(new(operation.Operation, operation.Old, "add", "已新增。"));
                    break;
                case AgentExtraOperation.Update:
                    if (index < 0)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "invalid", "受管区块中没有该条目。"));
                        break;
                    }
                    if (operation.Expected is null || current != operation.Expected)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "conflict", "当前译文与预期基线不一致，已停止覆盖。"));
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(operation.New))
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "invalid", "更新条目缺少新译文。"));
                        break;
                    }
                    if (validator.Validate(operation.Old, operation.New!).Count > 0)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "invalid", "译文占位符或文本标签与原文不一致。"));
                        break;
                    }
                    entries[index] = (operation.Old, operation.New);
                    outcomes.Add(new(operation.Operation, operation.Old, "update", "已更新。"));
                    break;
                case AgentExtraOperation.Remove:
                    if (index < 0)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "unchanged", "受管区块中没有该条目。"));
                        break;
                    }
                    if (operation.Expected is null || current != operation.Expected)
                    {
                        outcomes.Add(new(operation.Operation, operation.Old, "conflict", "当前译文与预期基线不一致，已停止删除。"));
                        break;
                    }
                    entries.RemoveAt(index);
                    outcomes.Add(new(operation.Operation, operation.Old, "remove", "已删除。"));
                    break;
                default:
                    throw new InvalidDataException("未知的额外字符串操作。");
            }
        }
        return (entries, outcomes);
    }

    /// <summary>核对 ReplaceAll 的影响范围，并列出会被删除但未在范围中的条目。</summary>
    public static AgentExtraResetReport InspectReset(IReadOnlyList<(string Old, string New)> existing, string path,
        string language, IReadOnlyCollection<string>? scope, IReadOnlyCollection<string> surviving)
    {
        var diagnostics = new List<Diagnostic>();
        if (scope is null || scope.Count == 0)
            throw new InvalidDataException("替换全部必须给出明确范围。");
        if (string.IsNullOrWhiteSpace(path) || !Path.GetFileName(path).Equals(ModuleFile, StringComparison.OrdinalIgnoreCase) ||
            !ProjectLayout.UnderGame(new ProjectRoot("."), "tl", language, ModuleFile).Replace('\\', '/').Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"替换全部只能作用于 tl/{language}/{ModuleFile}。");
        var ordinals = new HashSet<string>(existing.Select(entry => entry.Old), StringComparer.Ordinal);
        var outside = scope.Where(oldText => !ordinals.Contains(oldText)).ToArray();
        if (outside.Length > 0)
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "EXTRA_RESET_SCOPE_UNKNOWN",
                $"替换范围包含受管区块中不存在的条目：{string.Join("、", outside.Take(5))}。", path, Category: DiagnosticCategory.Patch));
        var survivors = surviving.ToHashSet(StringComparer.Ordinal);
        var unexpected = existing.Select(entry => entry.Old).Where(oldText => !scope.Contains(oldText) && !survivors.Contains(oldText)).ToArray();
        if (unexpected.Length > 0)
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "EXTRA_RESET_UNEXPECTED",
                $"替换全部会删除范围之外的条目：{string.Join("、", unexpected.Take(5))}。请把它们加入范围或改用逐项删除。", path,
                Category: DiagnosticCategory.Patch));
        var affected = existing.Select(entry => entry.Old).Where(scope.Contains).ToArray();
        return new(scope.Distinct(StringComparer.Ordinal).ToArray(), affected, unexpected, diagnostics);
    }
}
