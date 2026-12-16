using System.Text;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Tests;

/// <summary>
/// P2-03：Replace 增量修改与稳定身份。规则按原文推导固定 Id，多轮连续修改不丢失既有规则。
/// </summary>
public sealed class AgentReplaceTests
{
    [Fact]
    public void AppendUpdateRemoveReorderKeepStableIdentity()
    {
        var a = Rule("Lobby", "大厅", 0);
        var b = Rule("Garden", "花园", 1);
        var current = new[] { a, b };

        var appended = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Append, [RuleById(Guid.NewGuid(), "Menu", "菜单")]), current);
        Assert.Equal(["Lobby", "Garden", "Menu"], appended.Select(rule => rule.Source));
        Assert.Equal([0, 1, 2], appended.Select(rule => rule.Order));

        var updated = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Update, [b with { Replacement = "庭园" }]), current);
        Assert.Equal("庭园", updated.Single(rule => rule.Id == b.Id).Replacement);
        Assert.Equal("大厅", updated.Single(rule => rule.Id == a.Id).Replacement);

        var removed = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Remove, Remove: [a.Id]), current);
        Assert.Equal(["Garden"], removed.Select(rule => rule.Source));
        Assert.Equal([0], removed.Select(rule => rule.Order));

        var reordered = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Reorder, Order: [b.Id, a.Id]), current);
        Assert.Equal(["Garden", "Lobby"], reordered.Select(rule => rule.Source));
        Assert.Equal([0, 1], reordered.Select(rule => rule.Order));

        var disabled = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Disable, Disable: [b.Id]), current);
        Assert.False(disabled.Single(rule => rule.Id == b.Id).Enabled);
        var enabled = AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Enable, Rules: [b with { Enabled = false }]), disabled);
        Assert.True(enabled.Single(rule => rule.Id == b.Id).Enabled);
    }

    [Theory]
    [InlineData(AgentReplaceMode.Append)]
    [InlineData(AgentReplaceMode.Update)]
    public void UnknownOrDuplicateIdentityIsRejected(AgentReplaceMode mode)
    {
        var current = new[] { Rule("Lobby", "大厅", 0) };
        // Append 使用已存在 Id；Update 使用未知 Id：都必须在写入前拒绝。
        var rule = mode == AgentReplaceMode.Append ? current[0] with { Source = "Other" } : RuleById(Guid.NewGuid(), "Other", "其他");
        Assert.Throws<InvalidDataException>(() => AgentProjectTools.ApplyReplace(new(mode, [rule]), current));
    }

    [Fact]
    public void ReorderMustListEveryRuleExactlyOnce()
    {
        var current = new[] { Rule("Lobby", "大厅", 0), Rule("Garden", "花园", 1) };
        Assert.Throws<InvalidDataException>(() => AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Reorder, Order: [current[0].Id]), current));
        Assert.Throws<InvalidDataException>(() => AgentProjectTools.ApplyReplace(new(AgentReplaceMode.Reorder, Order: [current[0].Id, current[0].Id]), current));
    }

    [Fact]
    public void DuplicateOrderIsRejectedBeforeGeneration()
    {
        // 顺序重复时生成结果依赖输入顺序：Agent 校验入口必须拒绝，而不是静默排序。
        var first = new ReplacementRule(Guid.NewGuid(), "A", "甲", true, 0);
        var second = new ReplacementRule(Guid.NewGuid(), "B", "乙", true, 0);
        Assert.Throws<InvalidDataException>(() => AgentProjectTools.ValidateOrder([first, second]));
        AgentProjectTools.ValidateOrder([first, second with { Order = 1 }]);
    }

    [Fact]
    public async Task MultiRoundEditsPreserveExistingManagedRules()
    {
        // 真实项目：先写入两条规则，再增量新增一条、调整一条，既有规则与标记外内容保持不变。
        await using var project = await TestFiles.CreateProjectAsync("label start:\n    e \"Hello\"\n    return\n",
            "translate schinese start_a:\n    # e \"Hello\"\n    e \"\"\n");
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(trial.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registry, 6000, false, "en", default);
            var execution = new AgentExecution(new AgentJob(registry, manifest.JobId));
            execution.SetMode(AgentMode.Autonomous);
            var grant = execution.GrantSession(TimeSpan.FromMinutes(3), AgentWriteScope.Replace);
            var first = await execution.ProposePatchAsync(snapshot, new AgentPatchInput(PatchModuleKind.ReplacementRules, null,
                [Rule("Hello", "你好", 0), Rule("World", "世界", 1)], null, "首轮规则"), default);
            var firstReport = await execution.ApplyPatchAsync(snapshot, first.Id, grant, default);
            Assert.Equal("applied", Assert.Single(firstReport.Files).State);

            var current = await TestFiles.AnalyzeAsync(project.Root);
            var existing = new AgentProjectTools().ReadReplacementRules(current);
            Assert.Equal(["Hello", "World"], existing.Select(rule => rule.Source));
            var appended = await execution.ProposePatchAsync(current, new AgentPatchInput(PatchModuleKind.ReplacementRules, null, null, null, "追加规则")
            { Replace = new(AgentReplaceMode.Append, [RuleById(Guid.NewGuid(), "Menu", "菜单")]) }, default);
            Assert.Equal("applied", Assert.Single((await execution.ApplyPatchAsync(current, appended.Id, grant, default)).Files).State);
            var afterAppend = new AgentProjectTools().ReadReplacementRules(await TestFiles.AnalyzeAsync(project.Root));
            Assert.Equal(["Hello", "World", "Menu"], afterAppend.Select(rule => rule.Source));

            var refreshed = await TestFiles.AnalyzeAsync(project.Root);
            var world = new AgentProjectTools().ReadReplacementRules(refreshed).Single(rule => rule.Source == "World");
            var update = await execution.ProposePatchAsync(refreshed, new AgentPatchInput(PatchModuleKind.ReplacementRules, null, null, null, "调整规则")
            { Replace = new(AgentReplaceMode.Update, [world with { Replacement = "世界啊" }]) }, default);
            Assert.Equal("applied", Assert.Single((await execution.ApplyPatchAsync(refreshed, update.Id, grant, default)).Files).State);
            var patch = await File.ReadAllTextAsync(Path.Combine(project.Root, "game", "tl", "schinese", "zzz.rpy"));
            Assert.Contains("World", patch);
            Assert.Contains("世界啊", patch);
            Assert.Contains("Menu", patch);
            Assert.Contains("Hello", patch);
        }
        finally { trial.Delete(true); }
    }

    private static ReplacementRule Rule(string source, string replacement, int order) => RuleById(StableId(source), source, replacement) with { Order = order };

    private static ReplacementRule RuleById(Guid id, string source, string replacement, int order = 0) =>
        new(id, source, replacement, true, order);

    private static Guid StableId(string source) =>
        new(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("rls-replace:" + source)));
}
