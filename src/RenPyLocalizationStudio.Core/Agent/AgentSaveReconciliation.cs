using System.Text;
using RenPyLocalizationStudio.Core.Services;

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
    public sealed record FileRecord(string RelativePath, bool Saved, bool Missing, bool Cancelled, string? Error);

    /// <summary>从保存摘要提取逐文件结果；目标文件未出现在摘要中视为本次未写入。</summary>
    public static IReadOnlyList<FileRecord> FromSummary(IReadOnlyList<SaveFileCommit> commits, IEnumerable<string> targets, ProjectSnapshot snapshot)
    {
        var documents = snapshot.TlDocuments.ToDictionary(document => Normalize(document.RelativePath),
            document => Normalize(Path.GetRelativePath(snapshot.GameDirectory, document.File.FullPath)), StringComparer.OrdinalIgnoreCase);
        var map = commits.GroupBy(commit => documents.GetValueOrDefault(Normalize(commit.RelativePath)) ??
                RelativeToGame(commit.RelativePath, snapshot), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var result = new List<FileRecord>();
        var paths = TargetPaths(snapshot);
        foreach (var path in targets.SelectMany(target => paths.GetValueOrDefault(target) ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!map.TryGetValue(path, out var commit))
            {
                result.Add(new(path, false, true, false, "保存未覆盖该文件。"));
                continue;
            }
            var error = commit.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)?.Message;
            result.Add(new(path, commit.Status == SaveFileStatus.Saved, false, commit.Status == SaveFileStatus.Cancelled, error));
        }
        return result;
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
        // 只对本次保存涉及的悬置条目判定；拒绝条目即使随后被落盘也不改写为已应用。
        var targets = keys.Where(key => existing.TryGetValue(key, out var entry) &&
            entry.State is AgentApplicationState.Accepted or AgentApplicationState.Pending).ToArray();
        var rejected = keys.Where(key => existing.TryGetValue(key, out var entry) && entry.State == AgentApplicationState.Rejected).ToArray();
        var applied = new List<string>();
        var failed = new List<string>();
        var partial = new List<string>();
        var unchanged = new List<string>();
        var outcomes = new List<(AgentApplicationEntry, AgentApplicationState, string, string?)>();
        var paths = TargetPaths(snapshot);
        var filesByPath = files.ToLookup(file => RelativeToGame(file.RelativePath, snapshot), StringComparer.OrdinalIgnoreCase);
        foreach (var key in targets)
        {
            var entry = existing[key];
            var own = (paths.GetValueOrDefault(key) ?? []).SelectMany(path => filesByPath[path]).ToArray();
            // 本次保存没有触达该条目的任何文件（例如未启用的注释刷新）：保存结果不能说明它是否落盘。
            if (own.Length == 0 || own.All(file => file.Missing))
            {
                unchanged.Add(key);
                continue;
            }
            var saved = own.Any(file => file.Saved);
            var error = own.Where(file => !file.Saved).Select(file => file.Error).FirstOrDefault(message => !string.IsNullOrWhiteSpace(message));
            if (saved && own.All(file => file.Saved))
            {
                applied.Add(key);
                outcomes.Add((entry, AgentApplicationState.Applied, "applied", error));
                continue;
            }
            failed.Add(key);
            if (saved)
            {
                // 部分定义已落盘、其余文件失败（或被外部修改而跳过）：既非完整应用，也不能退回待审核掩盖已写入的内容。
                var others = own.Count(file => !file.Saved);
                partial.Add(key);
                outcomes.Add((entry, AgentApplicationState.Partial, "partial",
                    error ?? $"该条目分布在 {own.Length} 个文件中，仍有 {others} 个未写入。"));
                continue;
            }
            var missing = !cancelled && own.All(file => file.Missing);
            var next = missing ? AgentApplicationState.Conflict : cancelled ? AgentApplicationState.Invalidated : AgentApplicationState.Pending;
            outcomes.Add((entry, next, next == AgentApplicationState.Conflict ? "conflict" : "failed",
                error ?? (cancelled ? "保存已取消。" : missing ? "目标文件在保存摘要中不存在。" : "目标文件未写入。")));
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
        return new(applied, failed.Concat(rejected).ToArray(), [], partial, unchanged, files,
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
        TranslationReadSnapshot.Capture(snapshot).GroupBy(TranslationIdentity.Key, StringComparer.Ordinal)
            .Where(group => !group.Skip(1).Any())
            .ToDictionary(group => group.Key, group =>
            {
                var entry = group.First();
                var units = entry.Shared?.Definitions ?? (entry.Unit is { } unit ? [unit] : []);
                return units.Select(unit => TargetOf(unit, snapshot)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }, StringComparer.Ordinal);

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
