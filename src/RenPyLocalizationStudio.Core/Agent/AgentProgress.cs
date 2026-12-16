namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>
/// 任务进度：与项目覆盖率相互独立的十一个可信计数，GUI、CLI 与 MCP 共用同一统计来源。
/// 每个目标同时属于“待领取”和后续处理轨道之一；各状态由账本修订与应用记录推导，不按文件计数。
/// </summary>
public sealed record AgentTaskProgress(
    int Targets,
    int Unclaimed,
    int InProgress,
    int Submitted,
    int AwaitingReview,
    int AcceptedUnsaved,
    int Applied,
    int Rejected,
    int Conflict,
    int Retry,
    int RolledBack,
    int Proofread,
    int Remaining)
{
    public static readonly string[] Labels =
    [
        "目标", "待领取", "处理中", "已提交", "待审核", "已接受待保存", "已应用", "拒绝", "冲突", "重试", "回滚", "人工校对"
    ];

    /// <summary>按固定顺序输出计数，供三端显示（不含剩余）。</summary>
    public IReadOnlyList<(string Label, int Count)> Parts() =>
        [("目标", Targets), ("待领取", Unclaimed), ("处理中", InProgress), ("提交", Submitted), ("待审核", AwaitingReview),
            ("已接受待保存", AcceptedUnsaved), ("已应用", Applied), ("拒绝", Rejected), ("冲突", Conflict), ("重试", Retry),
            ("回滚", RolledBack), ("人工校对", Proofread)];

    public string Summary => string.Join(" · ", Parts().Where(part => part.Count > 0 || part.Label is "目标" or "待领取" or "已应用")
        .Select(part => $"{part.Label} {part.Count}"));
}

public sealed record AgentLeaseInfo(int Batch, string Worker, DateTimeOffset Expires);

public static class AgentTaskStats
{
    public const int LeaseSeconds = 900;

    /// <summary>
    /// 计算任务进度。批次数从 targets 基线推导；处理中为当前租约内领取且仍未完成的条目。
    /// 已完成目标 = 已提交 + 已接受待保存 + 已应用 + 待审核 + 拒绝 + 人工校对（不含冲突/重试/回滚，它们需要再次领取）。
    /// </summary>
    public static AgentTaskProgress Compute(AgentJob job, IReadOnlyList<LeaseRow> leases, DateTimeOffset now)
    {
        var targets = job.TrustedTargets.Values.ToArray();
        var batchOf = targets.ToDictionary(target => target.Target.Key, target => target.Batch, StringComparer.Ordinal);
        var revisions = job.Revisions();
        var applications = job.Applications();
        var states = applications.ToDictionary(entry => entry.Key, entry => entry.State, StringComparer.Ordinal);
        // 仍有效的租约：该批次被具名工作者领取，尚未提交。
        var leased = leases.Where(lease => lease.Expires > now).Select(lease => lease.Batch).ToHashSet();
        var submitted = revisions.Where(row => row.State == "submitted" &&
            (!states.TryGetValue(row.Key, out var state) || state == AgentApplicationState.Pending))
            .Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        int Count(Func<AgentApplicationState, bool> predicate) => applications.Count(entry => predicate(entry.State));

        var conflict = Count(state => state is AgentApplicationState.Conflict or AgentApplicationState.Invalidated);
        var rejected = Count(state => state == AgentApplicationState.Rejected);
        var proofread = Count(state => state == AgentApplicationState.Proofread);
        var accepted = Count(state => state == AgentApplicationState.Accepted);
        var applied = Count(state => state == AgentApplicationState.Applied);
        var awaiting = Count(state => state is AgentApplicationState.Pending or AgentApplicationState.RolledBack);
        var retry = revisions.Count(row => row.State == "retry");
        // 已进入处理轨道（提交、接受、应用、校对、拒绝）的条目不再属于待领取；拒绝条目可再次领取。
        var touched = submitted.Count + accepted + applied + rejected + proofread;
        var unclaimed = Math.Max(0, targets.Length - touched);
        var inProgress = applications.Count(entry => entry.State is AgentApplicationState.Pending or AgentApplicationState.Rejected &&
            batchOf.TryGetValue(entry.Key, out var batch) && leased.Contains(batch));
        var done = submitted.Count + accepted + applied + rejected + proofread;
        return new AgentTaskProgress(targets.Length, unclaimed, inProgress, submitted.Count, awaiting, accepted, applied, rejected,
            conflict, retry, Count(state => state == AgentApplicationState.RolledBack), proofread, Math.Max(0, targets.Length - done));
    }
}

/// <summary>租约行；由 AgentLedger 读取。</summary>
public sealed record LeaseRow(int Batch, string Worker, DateTimeOffset Expires);

/// <summary>质量报告：结构问题、术语命中、覆盖率与需要人工语义复核的条目数；结构通过不代表语义通过。</summary>
public sealed record AgentQualityReport(int Structural, int Terminology, int EmptyTranslations, int OverBudget, int NeedsHumanReview, string Note = "结构通过不能替代语义校对。");
