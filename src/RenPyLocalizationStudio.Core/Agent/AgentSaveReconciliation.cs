namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>
/// 把逐文件保存结果对账到共享应用记录：
/// 目标文件从当前快照的真实位置推导（共享字符串分散在各自的 TL 文件，而不是 zzz.rpy）；
/// 只有本次实际写出该文件的条目才算已应用，同一文件保存失败的共享条目为部分应用，未触达文件的条目保持待审核，
/// 冲突/拒绝条目不被落盘结果改写。同一快照中其余仍属该任务的条目（未本次保存）标为失效，提示重新领取。
/// </summary>
public static class AgentSaveReconciliation
{
    /// <summary>
    /// 逐文件结果。Saved 表示本次保存实际写入了该文件；Missing 表示保存摘要中该文件没有写出记录
    /// （未涉及、未提交或被拒绝）；Error 为保存给出的失败原因。
    /// </summary>
    public sealed record FileRecord(string RelativePath, bool Saved, bool Missing, bool Cancelled, string? Error)
    {
        internal IReadOnlyDictionary<TranslationUnit, string>? SavedTranslations { get; init; }
    }

    /// <summary>从保存摘要提取逐文件结果；目标文件未出现在摘要中视为本次未写入。</summary>
    public static IReadOnlyList<FileRecord> FromSummary(IReadOnlyList<SaveFileCommit> commits, ProjectSnapshot snapshot)
    {
        var documents = snapshot.TlDocuments.ToDictionary(document => Normalize(document.RelativePath),
            document => Normalize(Path.GetRelativePath(snapshot.GameDirectory, document.File.FullPath)), StringComparer.OrdinalIgnoreCase);
        return commits.Select(commit =>
        {
            var path = documents.GetValueOrDefault(Normalize(commit.RelativePath)) ?? RelativeToGame(commit.RelativePath, snapshot);
            var error = commit.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)?.Message;
            return new FileRecord(path, commit.Status == SaveFileStatus.Saved, false, commit.Status == SaveFileStatus.Cancelled, error)
            {
                SavedTranslations = commit.SavedTranslations
            };
        }).ToArray();
    }

    /// <summary>
    /// 对账结果。Keys 为本次保存实际处理的条目；Invalidated 为同一任务内未参与本次保存、仍处于悬置状态的条目。
    /// </summary>
    public sealed record Outcome(
        IReadOnlyList<string> Applied, IReadOnlyList<string> Failed, IReadOnlyList<string> Invalidated,
        IReadOnlyList<string> Partial, IReadOnlyList<string> Unchanged, IReadOnlyList<FileRecord> Files,
        IReadOnlyList<AgentApplicationEntry> Entries, string Status);

    public static Outcome Reconcile(ProjectSnapshot snapshot, AgentJob job, IReadOnlyList<string> keys, IReadOnlyList<FileRecord> files,
        bool cancelled, string source, Guid? operation = null)
    {
        var existing = job.Applications().ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var targets = keys.Where(key => existing.TryGetValue(key, out var entry) &&
            entry.State is AgentApplicationState.Accepted or AgentApplicationState.Partial or AgentApplicationState.Applied or AgentApplicationState.Proofread).ToArray();
        var rejected = keys.Where(key => existing.TryGetValue(key, out var entry) && entry.State == AgentApplicationState.Rejected).ToArray();
        var applied = new List<string>();
        var failed = new List<string>();
        var partial = new List<string>();
        var unchanged = new List<string>();
        var outcomes = new List<AgentApplicationUpdate>();
        var invalidated = new List<string>();
        var rows = job.ReadIndex(snapshot);
        var unitPaths = snapshot.TlDocuments.ToDictionary(document => document.File.FullPath,
            document => Normalize(Path.GetRelativePath(snapshot.GameDirectory, document.File.FullPath)), StringComparer.OrdinalIgnoreCase);
        var filesByPath = files.ToDictionary(file => RelativeToGame(file.RelativePath, snapshot), StringComparer.OrdinalIgnoreCase);
        foreach (var key in targets)
        {
            var entry = existing[key];
            var matched = 0;
            var changed = false;
            string? error = null;
            var candidates = rows[key].Take(2).ToArray();
            if (candidates.Length != 1)
            {
                unchanged.Add(key);
                continue;
            }
            var units = Definitions(candidates[0]);
            foreach (var unit in units)
            {
                if (!unitPaths.TryGetValue(unit.FilePath, out var path) || !filesByPath.TryGetValue(path, out var file)) continue;
                error ??= file.Error;
                if (file.Saved && file.SavedTranslations is { } saved && saved.TryGetValue(unit, out var translation))
                {
                    if (translation == entry.Translation) matched++;
                    else changed = true;
                }
            }

            // 文件被写入和某条 Agent 译文被写入是两个不同的事实。
            if (changed)
            {
                invalidated.Add(key);
                outcomes.Add(new(entry, AgentApplicationState.Invalidated, "invalidated", "保存后的译文与接受的 Agent 修订不同。"));
                continue;
            }
            if (entry.State is AgentApplicationState.Applied or AgentApplicationState.Proofread ||
                matched == 0 && error is null)
            {
                unchanged.Add(key);
                continue;
            }
            if (matched == units.Count)
            {
                applied.Add(key);
                outcomes.Add(new(entry, AgentApplicationState.Applied, "applied", null));
                continue;
            }
            failed.Add(key);
            if (matched > 0 || entry.State == AgentApplicationState.Partial)
            {
                partial.Add(key);
                outcomes.Add(new(entry, AgentApplicationState.Partial, "partial",
                    error ?? $"已核对 {matched} 个定义，本次尚未确认其余定义。"));
                continue;
            }
            outcomes.Add(new(entry, cancelled ? AgentApplicationState.Invalidated : AgentApplicationState.Pending, "failed",
                error ?? "目标文件未写入。"));
        }
        job.RecordApplicationOutcomes(outcomes, source, operation);
        var status = targets.Length == 0 ? "noop"
            : rejected.Length > 0 ? "rejected"
            : applied.Count == targets.Length ? "applied"
            : applied.Count > 0 ? "partial"
            : partial.Count > 0 ? "partial"
            : cancelled ? "invalidated"
            : unchanged.Count == targets.Length ? "noop"
            : "failed";
        return new(applied, failed.Concat(rejected).ToArray(), invalidated, partial, unchanged, files,
            job.Applications(), status);
    }

    /// <summary>GUI 手工撤销已接受的译法（未保存前）时，应用记录退回待审核，便于重新领取。</summary>
    public sealed record Reversals(IReadOnlyList<string> Reverted, IReadOnlyList<string> Skipped);

    public static Reversals Revert(ProjectSnapshot snapshot, AgentJob job, IEnumerable<string> keys, string source)
    {
        var existing = job.Applications().ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var reverted = new List<string>();
        var skipped = new List<string>();
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (!existing.TryGetValue(key, out var entry) || entry.State != AgentApplicationState.Accepted)
            {
                skipped.Add(key);
                continue;
            }
            job.RecordApplicationOutcome(key, entry, AgentApplicationState.Pending, "reverted", source, "工作区撤销了已接受的译法，尚未保存。");
            reverted.Add(key);
        }
        return new(reverted, skipped);
    }

    /// <summary>
    /// 条目的全部目标文件（相对游戏目录）。对话条目就是它所在的 TL 文件；
    /// 共享字符串没有单一文件，取其全部定义所在的 TL 文件，因此任一文件未写入的共享条目只能算部分应用。
    /// </summary>
    internal static Dictionary<string, string[]> TargetPaths(ProjectSnapshot snapshot) =>
        TargetDefinitions(snapshot).ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(unit => TargetOf(unit, snapshot)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.Ordinal);

    private static Dictionary<string, IReadOnlyList<TranslationUnit>> TargetDefinitions(ProjectSnapshot snapshot) =>
        TranslationReadSnapshot.Capture(snapshot).GroupBy(TranslationIdentity.Key, StringComparer.Ordinal)
            .Where(group => !group.Skip(1).Any())
            .ToDictionary(group => group.Key, group => Definitions(group.First()), StringComparer.Ordinal);

    private static IReadOnlyList<TranslationUnit> Definitions(TranslationReadEntry entry) =>
        (IReadOnlyList<TranslationUnit>?)entry.Shared?.Definitions ?? (entry.Unit is { } unit ? [unit] : []);

    private static string? TargetOf(TranslationUnit unit, ProjectSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(unit.FilePath) || !unit.FilePath.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase)) return null;
        var relative = Normalize(Path.GetRelativePath(snapshot.GameDirectory, unit.FilePath));
        return relative.StartsWith($"tl/{snapshot.Language}/", StringComparison.OrdinalIgnoreCase) ? relative : null;
    }

    private static string RelativeToGame(string path, ProjectSnapshot snapshot)
    {
        var relative = Normalize(path);
        var gamePrefix = Normalize(Path.GetRelativePath(snapshot.ProjectRoot, snapshot.GameDirectory)) + "/";
        return relative.StartsWith(gamePrefix, StringComparison.OrdinalIgnoreCase) ? relative[gamePrefix.Length..] : relative;
    }

    internal static bool PathEquals(string? left, string right) =>
        left is not null && left.Replace('\\', '/').TrimStart('/').Equals(right.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
