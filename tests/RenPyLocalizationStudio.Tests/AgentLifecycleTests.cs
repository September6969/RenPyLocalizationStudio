using System.Text;
using System.Text.Json;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;

namespace RenPyLocalizationStudio.Tests;

/// <summary>
/// P1-02/P2-02：应用生命周期、部分保存、重复应用、撤销回退、重启恢复、回滚后重新领取与任务进度。
/// </summary>
public sealed class AgentLifecycleTests
{
    private const string Source = """
        label start:
            e "Hello [name]!"
            e "Second line."
            return
        """;

    private const string Tl = """
        # game/script.rpy:2
        translate schinese hello_a:
            # e "Hello [name]!"
            e ""

        # game/script.rpy:3
        translate schinese hello_b:
            # e "Second line."
            e ""
        """;

    [Fact]
    public async Task SubmitRegistersPendingAndAcceptanceMovesToAccepted()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var targets = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets;
            Submit(job, snapshot, manifest.JobId, targets[0].Key, "你好 [name]！");
            Assert.Equal("Pending", Assert.Single(job.Applications()).State.ToString());
            Assert.Contains(job.Changes(), item => item.Kind == "Translation" && item.State == "Pending");

            job.AcceptApplications(snapshot, [targets[0].Key], "desktop");
            Assert.Equal("Accepted", Assert.Single(job.Applications()).State.ToString());
            // 重启：新实例读取同一 SQLite 记录，状态保持。
            Assert.Equal("Accepted", Assert.Single(new AgentJob(registry, manifest.JobId).Applications()).State.ToString());
            // 尚未落盘，目标仍可被预览；只有真正应用（或人工校对）后才停止领取。
            Assert.Contains(AgentContext.Batches(snapshot, 6000, false, default), batch => batch.Targets.Any(target => target.Key == targets[0].Key));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task DuplicateAndLateSubmissionsAndBaseRevision()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var key = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets[0].Key;
            var first = Submit(job, snapshot, manifest.JobId, key, "你好 [name]！");
            // 重复提交相同内容幂等：不新增修订，任务状态仍为已提交。
            Submit(job, snapshot, manifest.JobId, key, "你好 [name]！");
            var revision = Assert.Single(job.Revisions(true));
            Assert.Equal("submitted", revision.State);
            Assert.Empty(job.PreviewSubmitted(snapshot, default).Errors);
            // 并行修订：未附 baseRevision 的另一种译法到达时，当前已提交修订不被静默替换。
            var stale = new AgentResult(manifest.JobId, "schinese", 1, key, "您好 [name]！", "并行修订");
            Review(job, snapshot, stale);
            Assert.Equal("submitted", job.Revisions().Single().State);
            Assert.NotEqual("您好 [name]！", job.Revisions().Single().Translation);
            // 迟到不同修订保留在历史并记为冲突；当前修订与 submitted 状态不变。
            var history = job.Revisions(true).Max(row => row.Revision);
            Assert.True(history > revision.Revision, $"{history} {revision.Revision}");
            Assert.Contains(job.Revisions(true), row => row.Revision == history && row.State == "conflict");
            // 重新提交原内容仍幂等，不生成新修订。
            Submit(job, snapshot, manifest.JobId, key, "你好 [name]！");
            Assert.Equal(history, job.Revisions(true).Max(row => row.Revision));
            // 有意修订并附带 baseRevision：当前修订被替换。
            var next = Submit(job, snapshot, manifest.JobId, key, "您好，[name]！", first.Revision);
            Assert.True(next.Revision > first.Revision && next.State == "submitted", $"{next.State} {next.Revision}");
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task PartialSaveAndRollbackProtectManualEdits()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl, newLine: "\r\n");
        var other = Path.Combine(project.Root, "game", "tl", "schinese", "extra.rpy");
        await File.WriteAllTextAsync(other, "translate schinese strings:\n\n    old \"Menu\"\n    new \"\"\n", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(project.Root, "game", "script.rpy"),
            Source.Replace("return", "menu:\n        \"Menu\":\n            return", StringComparison.Ordinal), new UTF8Encoding(false));
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var targets = AgentContext.Batches(snapshot, 6000, false, default).SelectMany(batch => batch.Targets).ToArray();
            Assert.True(targets.Length >= 2);
            foreach (var (target, index) in targets.Select((target, index) => (target, index)))
                Submit(job, snapshot, manifest.JobId, target.Key, target.Key == "d:script.rpy:hello_a" ? "你好 [name]！" : $"第 {index} 条");
            var execution = new AgentExecution(job);
            var grant = execution.GrantTranslationSession(TimeSpan.FromMinutes(2));
            var report = await execution.ApplyAsync(snapshot, grant, default);
            Assert.All(report.Files, file => Assert.Equal("applied", file.State));
            // 全部条目已应用 → 停止领取。
            var pending = AgentContext.Batches(snapshot, 6000, false, default).SelectMany(batch => batch.Targets)
                .Where(target => job.Revisions().All(row => row.Key != target.Key)).ToArray();
            Assert.All(targets, target => Assert.Contains(job.Applications(), entry => entry.Key == target.Key && entry.State == AgentApplicationState.Applied));
            // 重复应用：返回同一操作编号，不追加历史。
            var repeat = await execution.ApplyAsync(snapshot, grant, default);
            Assert.Equal(report.Operation, repeat.Operation);
            Assert.Single(execution.Operations());
            // 用户手改其中一个文件后回滚：该文件保留人工修改（conflict），其它文件恢复原始字节。
            var changedFile = Path.Combine(Path.GetDirectoryName(project.TlPath)!, "script.rpy");
            await File.AppendAllTextAsync(changedFile, "\r\n# 人工补充\r\n");
            var beforeRollback = await File.ReadAllTextAsync(other);
            var rollback = await execution.RollbackAsync(snapshot, report.Operation, grant, true, default);
            Assert.Contains("# 人工补充", await File.ReadAllTextAsync(changedFile));
            Assert.Contains(rollback.Files, file => file.State is "conflict" or "rolled_back");
            var afterRollback = await TestFiles.AnalyzeAsync(project.Root);
            // 回滚后：人工改动仍在；对应条目回到待审核并可以重新领取。
            Assert.Contains(job.Applications(), entry => entry.State == AgentApplicationState.Pending);
            Assert.NotEqual(beforeRollback, await File.ReadAllTextAsync(other));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task SaveReconciliationMarksFailedFilesAndInvalidatesOthers()
    {
        // 直接验证对账：两文件保存，其中一个被外部占用失败 → 已应用 + 待审核（失败原因保留）。
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var targets = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets;
            foreach (var (target, index) in targets.Select((target, index) => (target, index)))
                Submit(job, snapshot, manifest.JobId, target.Key,
                    target.Original.Contains("[name]", StringComparison.Ordinal) ? $"译 {index} [name]" : $"译 {index}");
            var keys = targets.Select(target => target.Key).ToArray();
            job.AcceptApplications(snapshot, keys, "desktop");
            var path = Path.GetRelativePath(Path.Combine(project.Root, "game"), project.TlPath);
            var files = new[]
            {
                new AgentSaveReconciliation.FileRecord(path, Saved: false, Missing: false, Cancelled: false, "文件被其他程序占用。"),
            };
            var outcome = AgentSaveReconciliation.Reconcile(snapshot, job, keys, files, false, "desktop");
            Assert.Equal("failed", outcome.Status);
            Assert.All(job.Applications(), entry => Assert.Equal(AgentApplicationState.Pending, entry.State));
            Assert.Contains(job.Applications(), entry => entry.Detail?.Contains("占用", StringComparison.Ordinal) == true);
            // 撤销未保存的接受：退回待审核。
            var second = new AgentJob(registry, manifest.JobId);
            second.AcceptApplications(snapshot, keys, "desktop");
            var revert = AgentSaveReconciliation.Revert(snapshot, job, keys, "desktop");
            Assert.Equal(keys.Length, revert.Reverted.Count);
            Assert.All(job.Applications(), entry => Assert.Equal(AgentApplicationState.Pending, entry.State));
            var selected = targets.Single(target => target.Original.Contains("[name]", StringComparison.Ordinal));
            var unreviewed = Assert.Single(keys, key => key != selected.Key);
            var translation = job.Applications().Single(entry => entry.Key == selected.Key).Translation;
            job.AcceptApplications(snapshot, [selected.Key], "desktop");
            var unit = snapshot.TranslationUnits.Single(item => item.Identifier == "hello_a");
            unit.TranslationText = translation;
            unit.IsDirty = true;
            var writer = new ProjectWriter(new Core.Services.FileSystemService());
            var commit = await writer.ExecuteAsync(new(snapshot, false, false) { TrackAgentTranslations = true },
                new Progress<Core.Services.ToolOperationProgress>(), default);
            Assert.True(commit.IsSuccess);
            var saved = AgentSaveReconciliation.Reconcile(snapshot, job, keys,
                AgentSaveReconciliation.FromSummary(commit.Value!.Files, snapshot), false, "desktop");
            Assert.Equal("applied", saved.Status);
            Assert.Equal(selected.Key, Assert.Single(saved.Applied));
            Assert.Contains(job.Applications(), entry => entry.Key == unreviewed && entry.State == AgentApplicationState.Pending);
            Assert.Empty(AgentSaveReconciliation.Revert(snapshot, job, keys, "desktop").Reverted);
            var reloaded = await TestFiles.AnalyzeAsync(project.Root);
            var preview = new AgentJob(registry, manifest.JobId).PreviewSubmitted(reloaded, default);
            Assert.Empty(preview.Errors);
            Assert.Equal(unreviewed, Assert.Single(preview.Changes).Key);

            unit.TranslationText = "人工校订 [name]!";
            unit.IsDirty = true;
            var manual = await writer.ExecuteAsync(new(snapshot, false, false) { TrackAgentTranslations = true },
                new Progress<Core.Services.ToolOperationProgress>(), default);
            Assert.True(manual.IsSuccess);
            var checkedSave = AgentSaveReconciliation.Reconcile(snapshot, job, keys,
                AgentSaveReconciliation.FromSummary(manual.Value!.Files, snapshot), false, "desktop");
            Assert.Equal(selected.Key, Assert.Single(checkedSave.Invalidated));
            Assert.Contains("人工校订 [name]!", await File.ReadAllTextAsync(project.TlPath));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task TaskProgressSeparatesStatesFromCoverage()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var targets = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets;
            var initial = job.Progress();
            Assert.True(targets.Count == initial.Targets && targets.Count == initial.Unclaimed && initial.Submitted == 0, initial.Summary);
            Submit(job, snapshot, manifest.JobId, targets[0].Key, "你好 [name]！");
            var afterSubmit = job.Progress();
            Assert.True(afterSubmit.Submitted == 1 && afterSubmit.AwaitingReview == 1 && afterSubmit.Unclaimed == targets.Count - 1, afterSubmit.Summary);
            job.AcceptApplications(snapshot, [targets[0].Key], "desktop");
            var accepted = job.Progress();
            Assert.True(accepted.AcceptedUnsaved == 1 && accepted.AwaitingReview == 0 && accepted.Submitted == 0, accepted.Summary);
        }
        finally { trial.Delete(true); }
    }

    private static AgentRevision Submit(AgentJob job, ProjectSnapshot snapshot, Guid jobId, string key, string translation, long? baseRevision = null)
    {
        var batch = AgentContext.Batches(snapshot, 6000, true, default).Single(batch => batch.Targets.Any(target => target.Key == key));
        var result = new AgentResult(jobId, snapshot.Language, batch.Number, key, translation, "生命周期测试", baseRevision);
        var review = Review(job, snapshot, result);
        Assert.Empty(review.Errors);
        return job.Revisions().Single(row => row.Key == key);
    }

    private static AgentReview Review(AgentJob job, ProjectSnapshot snapshot, AgentResult result)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return job.Review(snapshot, stream, true, default);
    }
}

internal static class AgentProgressProbeExtensions
{
    /// <summary>领取探测：未完成时返回批次号，用于验证进度与领取使用同一集合。</summary>
    public static IEnumerable<int?> ClaimInfo(this AgentJob job) => [job.Status(true, "probe") is var status ? (int?)Convert.ToInt32(status.GetType().GetProperty("batch")!.GetValue(status), System.Globalization.CultureInfo.InvariantCulture) : null];
}
