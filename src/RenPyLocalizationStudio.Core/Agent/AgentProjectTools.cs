using System.Text.RegularExpressions;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentSourceLine(string Path, int Line, string Text);
public sealed record AgentPatchInput(PatchModuleKind Kind, string? Value, ReplacementRule[]? Rules,
    Dictionary<string, string>? Strings, string Reason);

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

    public OperationResult<ReplacementValidationSummary> ValidateRules(ProjectSnapshot snapshot, ReplacementRule[] rules)
    {
        if (rules.Length > 1024 || rules.Any(rule => rule is null || rule.Source is null || rule.Replacement is null))
            throw new InvalidDataException("规则缺少字段或单次规则数超限。");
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
        var module = proposal.Kind switch
        {
            PatchModuleKind.DefaultLanguage => patch.CreateDefaultLanguageModule(language),
            PatchModuleKind.PreferencesLanguage when !string.IsNullOrWhiteSpace(value) => patch.CreatePreferencesLanguageModule(language, value),
            PatchModuleKind.FontOverride when value != null && project.GameDirectory is { } game &&
                _files.ValidateProjectPath(new(game), value) is { IsSuccess: true, Value: { } font } && File.Exists(font.FullPath) &&
                new[] { ".ttf", ".otf", ".ttc" }.Contains(Path.GetExtension(value), StringComparer.OrdinalIgnoreCase) => patch.CreateFontModule(language, value),
            PatchModuleKind.ExtraStrings when proposal.Strings is { Count: > 0 } strings &&
                strings.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value) &&
                    new TranslationValidator().Validate(pair.Key, pair.Value).Count == 0) =>
                    patch.CreateExtraStringsModule(language, strings.Select(pair => (pair.Key, pair.Value))),
            PatchModuleKind.ReplacementRules when proposal.Rules != null && ValidateRules(project, proposal.Rules).IsSuccess =>
                new(PatchModuleKind.ReplacementRules, _rules.GenerateRenPyCode(language, proposal.Rules)),
            PatchModuleKind.CustomCode when !string.IsNullOrWhiteSpace(value) => patch.CreateCustomCodeModule(value),
            _ => throw new InvalidDataException("补丁参数无效或规则未通过验证。")
        };
        return new(root, target, [module]);
    }
}
