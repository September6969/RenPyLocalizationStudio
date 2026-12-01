using System.Text;
using System.Text.RegularExpressions;

namespace RenPyLocalizationStudio.Core.Services;

public enum PatchModuleKind { DefaultLanguage, PreferencesLanguage, FontOverride, ReplacementRules, CustomCode, ExtraStrings }
public sealed record PatchModule(PatchModuleKind Kind, string Content, bool Enabled = true);
public sealed record ManagedPatchRequest(
    ProjectRoot Project,
    string RelativePath,
    IReadOnlyList<PatchModule> Modules,
    string? ExpectedSha256 = null,
    bool RequireTargetMissing = false)
{
    /// <summary>替换全部：目标模块的受管区块整体改写为此内容。必须与模块列表互斥，并在预览中返回明确影响范围。</summary>
    public PatchModule? ReplaceAll { get; init; }
    public IReadOnlyList<string>? ReplaceScope { get; init; }
    /// <summary>已固化到磁盘的完整写后内容。设置后 Execute 只校验基线并原子替换，不再重新预览生成内容。</summary>
    public byte[]? WriteBytes { get; init; }
}
public sealed record ManagedPatchPreview(
    string RelativePath,
    string OriginalText,
    string UpdatedText,
    IReadOnlyList<Diagnostic> Diagnostics,
    bool HasBom,
    string NewLine,
    string? OriginalSha256 = null,
    bool TargetExists = false)
{
    /// <summary>本次预览对每个模块生效的条目（例如 EXTRASTRINGS 的 old/new 列表），供调用方核对增量结果。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ModuleEntries { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    public IReadOnlyList<string> ReplaceAffected { get; init; } = [];
    public IReadOnlyList<string> ReplaceUnexpected { get; init; } = [];
}
public sealed record ManagedPatchWriteRequest(ManagedPatchRequest Patch, bool Confirmed);
public sealed record ManagedPatchWriteSummary(string RelativePath, string Sha256, bool BackupCreated);

public interface IManagedPatchService
{
    Task<OperationResult<ManagedPatchPreview>> PreviewAsync(ManagedPatchRequest request, IProgress<ToolOperationProgress> progress, CancellationToken cancellationToken);
    Task<OperationResult<ManagedPatchWriteSummary>> ExecuteAsync(ManagedPatchWriteRequest request, IProgress<ToolOperationProgress> progress, CancellationToken cancellationToken);
    PatchModule CreateDefaultLanguageModule(string language);
    PatchModule CreatePreferencesLanguageModule(string language, string nativeName);
    PatchModule CreateFontModule(string language, string fontPath);
    PatchModule CreateCustomCodeModule(string code);
    PatchModule CreateExtraStringsModule(string language, IEnumerable<(string Old, string New)> entries);
}

public sealed class ManagedPatchService : IManagedPatchService
{
    private readonly IFileSystemService _fileSystem;
    public ManagedPatchService(IFileSystemService fileSystem) => _fileSystem = fileSystem;

    public async Task<OperationResult<ManagedPatchPreview>> PreviewAsync(ManagedPatchRequest request, IProgress<ToolOperationProgress> progress, CancellationToken cancellationToken)
    {
        var targetResult = _fileSystem.ValidateProjectPath(request.Project, request.RelativePath);
        if (!targetResult.IsSuccess || targetResult.Value is null) return new(OperationStatus.Failed, null, targetResult.Diagnostics);
        var original = string.Empty;
        var newLine = Environment.NewLine;
        var hasBom = false;
        string? originalSha256 = null;
        var exists = await _fileSystem.ExistsAsync(targetResult.Value, cancellationToken).ConfigureAwait(false);
        if (!exists.IsSuccess) return new(exists.Status, null, exists.Diagnostics);
        var targetExists = exists.Value;
        if (targetExists)
        {
            var read = await _fileSystem.ReadUtf8Async(targetResult.Value, cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess || read.Value is null) return new(read.Status, null, read.Diagnostics);
            original = read.Value.Text;
            newLine = read.Value.NewLine;
            hasBom = read.Value.HasBom;
            originalSha256 = read.Value.Sha256;
        }
        var diagnostics = new List<Diagnostic>();
        var updated = original;
        diagnostics.AddRange(ValidateManagedMarkers(original, request.RelativePath));
        if (request.Modules.GroupBy(module => module.Kind).Any(group => group.Count() > 1))
            diagnostics.Add(new(DiagnosticSeverity.Error, "PATCH_DUPLICATE_MODULE", "同一模块在请求中重复。", request.RelativePath));
        if (request.ReplaceAll is { } all && request.Modules.Count > 0)
            diagnostics.Add(new(DiagnosticSeverity.Error, "PATCH_REPLACE_ALL_EXCLUSIVE", "替换全部不能与逐模块修改同时提交。", request.RelativePath));
        var entries = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        IReadOnlyList<string> replaced = [];
        IReadOnlyList<string> unexpected = [];
        if (request.ReplaceAll is { } replacement)
        {
            var name = replacement.Kind.ToString().ToUpperInvariant();
            var (found, after) = ReplaceManagedBlock(updated, name, replacement, newLine);
            updated = after;
            var scope = request.ReplaceScope ?? [];
            if (scope.Count == 0)
                diagnostics.Add(new(DiagnosticSeverity.Error, "PATCH_REPLACE_ALL_SCOPE_REQUIRED", "替换全部必须给出明确范围。", request.RelativePath, Category: DiagnosticCategory.Patch));
            var scopeSet = scope.ToHashSet(StringComparer.Ordinal);
            replaced = found.Where(oldText => scopeSet.Contains(oldText)).ToArray();
            unexpected = found.Where(oldText => !scopeSet.Contains(oldText)).ToArray();
            if (unexpected.Count > 0)
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_REPLACE_ALL_UNEXPECTED",
                    $"替换全部会删除范围之外的条目：{string.Join("、", unexpected.Take(5))}。", request.RelativePath, Category: DiagnosticCategory.Patch));
            if (scope.Count > 0 && replaced.Count != scopeSet.Count)
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_REPLACE_ALL_SCOPE_STALE",
                    "替换范围与受管区块当前内容不一致，请重新读取后重试。", request.RelativePath, Category: DiagnosticCategory.Patch));
            if (replacement.Kind == PatchModuleKind.ExtraStrings) entries[name] = ParseBlocks(replacement.Content);
        }
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            var invalidPreview = new ManagedPatchPreview(request.RelativePath, original, original, diagnostics, hasBom, newLine, originalSha256, targetExists)
            { ModuleEntries = entries, ReplaceAffected = replaced, ReplaceUnexpected = unexpected };
            return new OperationResult<ManagedPatchPreview>(OperationStatus.Failed, invalidPreview, diagnostics);
        }
        foreach (var module in request.Modules)
        {
            if (cancellationToken.IsCancellationRequested)
                return OperationResult<ManagedPatchPreview>.Cancelled(
                    new Diagnostic(DiagnosticSeverity.Info, "PATCH_PREVIEW_CANCELLED", "补丁预览已取消。", request.RelativePath, Category: DiagnosticCategory.Patch));
            var name = module.Kind.ToString().ToUpperInvariant();
            var (existing, after) = ReplaceManagedBlock(updated, name, module, newLine);
            updated = after;
            entries[name] = module.Kind == PatchModuleKind.ExtraStrings ? ParseBlocks(module.Enabled ? module.Content : string.Empty) : existing;
        }
        progress.Report(ToolOperationProgress.Create(ToolOperationStage.Planning, "补丁差异已生成", relativePath: request.RelativePath));
        var preview = new ManagedPatchPreview(request.RelativePath, original, updated, diagnostics, hasBom, newLine, originalSha256, targetExists)
        { ModuleEntries = entries, ReplaceAffected = replaced, ReplaceUnexpected = unexpected };
        return new(diagnostics.Any(x => x.Severity == DiagnosticSeverity.Error) ? OperationStatus.Failed : OperationStatus.Succeeded, preview, diagnostics);
    }

    private static (string[] Existing, string Updated) ReplaceManagedBlock(string text, string name, PatchModule module, string newLine)
    {
        var begin = $"# RLS-ZZZ-BEGIN {name}";
        var end = $"# RLS-ZZZ-END {name}";
        var block = begin + newLine + NormalizeNewLines(module.Content, newLine).TrimEnd('\r', '\n') + newLine + end;
        var pattern = $"(?m)^[ \\t]*{Regex.Escape(begin)}[ \\t]*\\r?$.*?^[ \\t]*{Regex.Escape(end)}[ \\t]*\\r?$";
        var matches = Regex.Matches(text, pattern, RegexOptions.Singleline);
        if (matches.Count > 1) return ([], text);
        var existing = matches.Count == 1 ? ParseBlocks(Regex.Replace(matches[0].Value, "^[ \\t]*|\\r?$", string.Empty, RegexOptions.Multiline)) : [];
        if (!module.Enabled)
        {
            // 向导取消某个模块时只删除该模块的受管区块，标记外内容保持不变。
            return (existing, matches.Count == 1 ? Regex.Replace(text, pattern, string.Empty, RegexOptions.Singleline) : text);
        }
        return (existing, matches.Count == 1 ? Regex.Replace(text, pattern, _ => block, RegexOptions.Singleline) : AppendBlock(text, block, newLine));
    }

    private static string[] ParseBlocks(string block)
    {
        var entries = new List<string>();
        string? pending = null;
        foreach (var raw in block.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("old ", StringComparison.Ordinal)) pending = Agent.AgentExtraStrings.Unquote(line[4..]);
            else if (line.StartsWith("new ", StringComparison.Ordinal) && pending is not null)
            {
                entries.Add(pending);
                pending = null;
            }
        }
        return entries.ToArray();
    }

    public async Task<OperationResult<ManagedPatchWriteSummary>> ExecuteAsync(ManagedPatchWriteRequest request, IProgress<ToolOperationProgress> progress, CancellationToken cancellationToken)
    {
        if (!request.Confirmed) return OperationResult<ManagedPatchWriteSummary>.Failure(new Diagnostic(DiagnosticSeverity.Error, "PATCH_CONFIRMATION_REQUIRED", "写入补丁前必须确认差异。", request.Patch.RelativePath, Category: DiagnosticCategory.Patch));
        var target = _fileSystem.ValidateProjectPath(request.Patch.Project, request.Patch.RelativePath);
        if (!target.IsSuccess || target.Value is null) return new(OperationStatus.Failed, null, target.Diagnostics);
        byte[] bytes;
        string? expectedSha256;
        bool requireTargetMissing;
        if (request.Patch.WriteBytes is { } fixedBytes)
        {
            // 审阅后固化的内容：只核对文件基线，再原子替换，不重新生成文本。
            bytes = fixedBytes;
            expectedSha256 = request.Patch.ExpectedSha256;
            requireTargetMissing = request.Patch.RequireTargetMissing;
        }
        else
        {
            var preview = await PreviewAsync(request.Patch, progress, cancellationToken).ConfigureAwait(false);
            if (!preview.IsSuccess || preview.Value is null) return new(preview.Status, null, preview.Diagnostics);
            var payload = new UTF8Encoding(false, true).GetBytes(preview.Value.UpdatedText);
            bytes = preview.Value.HasBom ? Encoding.UTF8.GetPreamble().Concat(payload).ToArray() : payload;
            expectedSha256 = request.Patch.ExpectedSha256 ?? preview.Value.OriginalSha256;
            requireTargetMissing = request.Patch.RequireTargetMissing ||
                                        (!preview.Value.TargetExists && request.Patch.ExpectedSha256 is null);
        }
        var write = await _fileSystem.AtomicWriteAsync(new AtomicWriteRequest(
            target.Value,
            bytes,
            expectedSha256,
            RequireTargetMissing: requireTargetMissing), progress, cancellationToken).ConfigureAwait(false);
        return write.Value is null ? new(write.Status, null, write.Diagnostics) : new(write.Status, new ManagedPatchWriteSummary(write.Value.RelativePath, write.Value.Sha256, write.Value.BackupCreated), write.Diagnostics);
    }

    public PatchModule CreateDefaultLanguageModule(string language) => new(PatchModuleKind.DefaultLanguage, $"define config.default_language = \"{TextUtilities.EscapeRenPyString(language)}\"");
    public PatchModule CreatePreferencesLanguageModule(string language, string nativeName) => new(PatchModuleKind.PreferencesLanguage,
        $"screen rls_language_selector():\n    hbox:\n        spacing 12\n        textbutton \"English\" action Language(None)\n        textbutton \"{TextUtilities.EscapeRenPyString(nativeName)}\" action Language(\"{TextUtilities.EscapeRenPyString(language)}\")");
    public PatchModule CreateFontModule(string language, string fontPath) => new(PatchModuleKind.FontOverride,
        $"translate {language} python:\n    gui.text_font = \"{TextUtilities.EscapeRenPyString(fontPath)}\"\n    gui.interface_text_font = \"{TextUtilities.EscapeRenPyString(fontPath)}\"\n    gui.name_text_font = \"{TextUtilities.EscapeRenPyString(fontPath)}\"");
    public PatchModule CreateCustomCodeModule(string code) => new(PatchModuleKind.CustomCode, code);
    public PatchModule CreateExtraStringsModule(string language, IEnumerable<(string Old, string New)> entries)
    {
        var builder = new StringBuilder($"translate {language} strings:\n");
        foreach (var entry in entries.DistinctBy(x => x.Old, StringComparer.Ordinal))
            builder.Append("\n    old \"").Append(TextUtilities.EscapeRenPyString(entry.Old)).Append("\"\n    new \"").Append(TextUtilities.EscapeRenPyString(entry.New)).Append("\"\n");
        return new PatchModule(PatchModuleKind.ExtraStrings, builder.ToString().TrimEnd());
    }
    private static string AppendBlock(string text, string block, string newLine) => text.Length == 0 ? block + newLine
        : text + (text.EndsWith('\n') ? newLine : newLine + newLine) + block + (text.EndsWith('\n') ? newLine : string.Empty);
    private static string NormalizeNewLines(string text, string newLine) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", newLine, StringComparison.Ordinal);

    private static IReadOnlyList<Diagnostic> ValidateManagedMarkers(string text, string relativePath)
    {
        var diagnostics = new List<Diagnostic>();
        var stack = new Stack<(string Name, int Line)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var marker = new Regex("^[ \\t]*# RLS-ZZZ-(?<kind>BEGIN|END) (?<name>[A-Z_]+)[ \\t]*$", RegexOptions.CultureInvariant);
        var lines = TextUtilities.SliceLines(text);
        foreach (var line in lines)
        {
            var match = marker.Match(line.Content.TrimEnd('\r', '\n'));
            if (!match.Success)
            {
                if (line.Content.TrimStart().StartsWith("# RLS-ZZZ-", StringComparison.Ordinal))
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PATCH_INVALID_MARKER", "受管标记格式错误。", relativePath, line.Number));
                continue;
            }
            var kind = match.Groups["kind"].Value;
            var name = match.Groups["name"].Value;
            if (kind == "BEGIN")
            {
                if (!seen.Add(name))
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PATCH_DUPLICATE_MANAGED_BLOCK", $"重复受管区块 {name}。", relativePath, line.Number));
                if (stack.Count > 0)
                {
                    diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_NESTED_MANAGED_MARKER",
                        $"受管区块 {name} 嵌套在 {stack.Peek().Name} 内，无法安全更新。", relativePath, line.Number, DiagnosticCategory.Patch));
                }
                stack.Push((name, line.Number));
                continue;
            }

            if (stack.Count == 0)
            {
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_ORPHAN_END_MARKER",
                    $"发现没有 BEGIN 的 END 标记：{name}。", relativePath, line.Number, DiagnosticCategory.Patch));
                continue;
            }
            var opened = stack.Pop();
            if (!opened.Name.Equals(name, StringComparison.Ordinal))
            {
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_MISMATCHED_MARKER",
                    $"受管区块标记不匹配：BEGIN {opened.Name}，END {name}。", relativePath, line.Number, DiagnosticCategory.Patch));
            }
        }
        foreach (var opened in stack)
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "PATCH_ORPHAN_BEGIN_MARKER",
                $"受管区块 {opened.Name} 缺少 END 标记。", relativePath, opened.Line, DiagnosticCategory.Patch));
        return diagnostics;
    }
}
