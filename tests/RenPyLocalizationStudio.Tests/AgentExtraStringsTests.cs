using System.Text;
using System.Text.Json;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Tests;

/// <summary>
/// P1-01：额外文本的增量语义。真实临时项目覆盖首用两项、第三项新增、改一项、删一项、
/// 重扫共享状态、官方 TL 空译文优先、外部修改冲突、原始字节与相邻内容保留。
/// </summary>
public sealed class AgentExtraStringsTests
{
    private const string Source = """
        label start:
            scene bg lobby
            e "Welcome [name]."
            menu:
                "Garden":
                    e "Let us go."
                "Stay":
                    e "Maybe later."
            $ renpy.notify("Saved!")
            $ _("Menu")
            $ _("Stay")
            return

        screen main_menu():
            textbutton "Quit?" action Quit(confirm=False)
            textbutton "Ready!" action Start()
        """;

    /// <summary>官方 TL：Garden 与 Stay 是空译文（首选回填）；Match 已有有效译文。均不包含本测试要新增的提示与界面文本。</summary>
    private const string Tl = """
        # game/script.rpy:3
        translate schinese start_a1:
            # e "Welcome [name]."
            e ""

        translate schinese strings:
            # game/script.rpy:5
            old "Garden"
            new ""

            # game/script.rpy:7
            old "Stay"
            new ""

            # game/script.rpy:10
            old "Menu"
            new "菜单"

            # game/script.rpy:11
            old "Match"
            new "匹配"
        """;

    private const string UserHeader = "# 用户维护区，必须原样保留。\r\n\r\n";
    private const string UserFooter = "\r\n# 相邻用户代码\r\ndefine config.window = \"auto\"\r\n";

    [Fact]
    public async Task IncrementalOperationsPreserveHistoryAndUserContent()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl, bom: true, newLine: "\r\n");
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var (execution, grant, package) = await RegisterAsync(snapshot, project, trial.FullName);
            var path = Path.Combine(project.Root, "game", "tl", "schinese", AgentExtraStrings.ModuleFile);

            // 首用两项：来源必须是真实可扫描的源码。“Saved!”来自 start 标签，“Quit?”来自主菜单 screen；两者均无官方 TL 条目。
            var firstScan = await new AgentProjectTools().ExtraAsync(snapshot, default);
            var saved = Assert.Single(firstScan.Candidates, item => item.Text == "Saved!");
            Assert.Equal(ExtraTextKind.Notification, saved.Kind);
            Assert.False(saved.AlreadyTranslated);
            Assert.False(saved.EmptyNative);
            Assert.Contains(firstScan.Candidates, item => item.Text == "Quit?" && item.Kind == ExtraTextKind.ScreenText && !item.EmptyNative);
            var first = await execution.ProposeExtraStringsAsync(snapshot, [
                new(AgentExtraOperation.Add, "Saved!", "已保存！"),
                new(AgentExtraOperation.Add, "Quit?", "退出？")
            ], "首用两项", false, null, default);
            // 两边统一规范为 / 后比较：受管路径在 Windows 上可能以 \ 给出。
            Assert.Equal(AgentExtraStrings.RelativePath("schinese").Replace('\\', '/'), first.Preview.RelativePath.Replace('\\', '/'));
            Assert.Equal(["Saved!", "Quit?"], first.Preview.ModuleEntries["EXTRASTRINGS"]);
            // 官方 TL 已有空译文的原文必须回到翻译任务回填，不允许再写额外字符串。
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Garden", "花园")], "空译文必须优先回填", false, null, default));
            var response = await execution.ApplyPatchAsync(snapshot, first.Id, grant, default);
            Assert.Equal("applied", Assert.Single(response.Files).State);
            Assert.Equal(["Saved!", "Quit?"], execution.ExtraState(await TestFiles.AnalyzeAsync(project.Root)).Entries.Select(entry => entry.Old));

            // 相邻用户内容与 BOM：手工写入用户维护区后再追加。
            await PrependAndAppendAsync(path);
            var current = await TestFiles.AnalyzeAsync(project.Root);

            // “Match”在官方 TL 中已有有效译文，不能作为额外字符串新增；“Menu”源字符串不在本源码中。
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(current,
                [new(AgentExtraOperation.Add, "Match", "匹配")], "有效译文必须回到翻译任务", false, null, default));
            // 纯新增第三项（主菜单提示）：仅新增“Ready!”，首轮两条必须原样保留。
            var added = await execution.ProposeExtraStringsAsync(current, [
                new(AgentExtraOperation.Add, "Ready!", "就绪！")
            ], "新增第三项", false, null, default);
            Assert.Equal(["Saved!", "Quit?", "Ready!"], added.Preview.ModuleEntries["EXTRASTRINGS"]);
            Assert.Contains("old \"Saved!\"", added.Preview.UpdatedText);
            Assert.Contains("old \"Quit?\"", added.Preview.UpdatedText);
            Assert.Equal("applied", Assert.Single((await execution.ApplyPatchAsync(current, added.Id, grant, default)).Files).State);
            Assert.Equal(["Saved!", "Quit?", "Ready!"], execution.ExtraState(await TestFiles.AnalyzeAsync(project.Root)).Entries.Select(entry => entry.Old));

            // 改一项、删一项：全部基于读取时的真实条目与预期译文。
            var afterAdd = await TestFiles.AnalyzeAsync(project.Root);
            var second = await execution.ProposeExtraStringsAsync(afterAdd, [
                new(AgentExtraOperation.Update, "Quit?", "要退出吗？", Expected: "退出？"),
                new(AgentExtraOperation.Remove, "Saved!", Expected: "已保存！")
            ], "第二批调整", false, null, default);
            var text = second.Preview.UpdatedText;
            Assert.Contains("要退出吗？", text);
            Assert.DoesNotContain("已保存！", text);
            Assert.Equal(["Quit?", "Ready!"], second.Preview.ModuleEntries["EXTRASTRINGS"]);
            var applied = await execution.ApplyPatchAsync(afterAdd, second.Id, grant, default);
            Assert.Equal("applied", Assert.Single(applied.Files).State);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            var written = await File.ReadAllTextAsync(path);
            Assert.StartsWith(UserHeader, written);
            Assert.Contains(UserFooter.TrimEnd('\r', '\n'), written);
            Assert.EndsWith(UserFooter, written);
            // 历史条目只保留删除后剩余的项：已删的“Saved!”与未获准新增的“Match”都不得出现在第三轮文件中。
            Assert.Equal(2, written.Split("old \"", StringSplitOptions.None).Length - 1);
            Assert.Single(written.Split("old \"Ready!\"", StringSplitOptions.None).Skip(1));
            Assert.Contains("old \"Quit?\"", written);
            Assert.DoesNotContain("old \"Saved!\"", written);
            Assert.Contains("new \"要退出吗？\"", written);
            Assert.DoesNotContain("old \"Match\"", written);

            // 外部修改冲突：预期值变化后拒绝覆盖，文件不变。
            var stale = await execution.ProposeExtraStringsAsync(afterAdd, [
                new(AgentExtraOperation.Update, "Quit?", "是否退出？", Expected: "要退出吗？")
            ], "过期基线", false, null, default);
            await File.WriteAllTextAsync(path, written.Replace("要退出吗？", "外部改译", StringComparison.Ordinal), new UTF8Encoding(true));
            var before = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ApplyPatchAsync(afterAdd, stale.Id, grant, default));
            Assert.Equal(before, await File.ReadAllBytesAsync(path));

            // ReplaceAll 必须明示范围，按修改后的真实条目核对当前译文。
            var refreshed = await TestFiles.AnalyzeAsync(project.Root);
            AgentExtraEntry[] resetEntries = [new(AgentExtraOperation.Update, "Quit?", "要退出吗？", Expected: "外部改译")];
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(refreshed,
                resetEntries, "无范围", true, null, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(refreshed,
                resetEntries, "范围不全", true, ["Ready!"], default));
            var replaceAll = await execution.ProposeExtraStringsAsync(refreshed,
                resetEntries, "范围明确", true, ["Quit?", "Ready!"], default);
            Assert.Equal(["Quit?", "Ready!"], replaceAll.Preview.ReplaceAffected.Order(StringComparer.Ordinal));
            Assert.Equal(["Quit?", "Ready!"], replaceAll.Preview.ModuleEntries["EXTRASTRINGS"]);
            var reset = await execution.ApplyPatchAsync(refreshed, replaceAll.Id, grant, default);
            Assert.Equal("applied", Assert.Single(reset.Files).State);
            var final = await File.ReadAllTextAsync(path);
            Assert.StartsWith(UserHeader, final);
            Assert.DoesNotContain("old \"Match\"", final);
            Assert.DoesNotContain("old \"Saved!\"", final);
            Assert.Contains("old \"Ready!\"", final);
            Assert.Contains("old \"Quit?\"", final);
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task EmptyNativeTranslationIsPreferredOverExtraStrings()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var scan = await new AgentProjectTools().ExtraAsync(snapshot, default);
        // “Stay”的源码原文被官方 TL 以空译文收录：必须保留 EmptyNative 标记，且不得算作已翻译。
        var stay = Assert.Single(scan.Candidates, candidate => candidate.Text == "Stay" && candidate.Line > 0);
        Assert.True(stay.EmptyNative);
        Assert.False(stay.AlreadyTranslated);
        // 官方 TL 中已有有效译法的原文标记为已翻译，且不再进入额外字符串候选。
        await File.WriteAllTextAsync(project.TlPath, Tl.ReplaceLineEndings("\n").Replace("old \"Stay\"\n    new \"\"", "old \"Stay\"\n    new \"留下\"", StringComparison.Ordinal)
            .Replace("old \"Garden\"\n    new \"\"", "old \"Garden\"\n    new \"花园\"", StringComparison.Ordinal), new UTF8Encoding(false));
        var again = await TestFiles.AnalyzeAsync(project.Root);
        var rescan = await new AgentProjectTools().ExtraAsync(again, default);
        Assert.Contains(rescan.Candidates, candidate => candidate.Text == "Stay" && candidate.AlreadyTranslated && !candidate.EmptyNative);

        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var (execution, _, _) = await RegisterAsync(snapshot, project, trial.FullName);
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Stay", "留下")], "空译文必须优先回填", false, null, default));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task SharedTranslationsAndOfficialTlAreRescannedAfterApply()
    {
        const string shared = """
            label start:
                $ renpy.notify("Saved!")
                $ renpy.notify("Finished!")
                $ _("Repeat me")
                return
            """;
        // 共享诊断需要两个真实 TL 文件：同一 old 的官方译法在 script.rpy 与 extra.rpy 中各定义一次。
        // 源码没有 Menu：Menu 只出现在官方 TL 中，作为真实空 native 回填项（不写译文）。
        await using var project = await TestFiles.CreateProjectAsync(shared, """
            translate schinese strings:
                # game/a.rpy:2
                old "Saved!"
                new ""

                # game/b.rpy:2
                old "Repeat me"
                new "重复"

                # game/c.rpy:3
                old "Menu"
                new ""
            """);
        var extraTlPath = Path.Combine(project.Root, "game", "tl", "schinese", "extra.rpy");
        await File.WriteAllTextAsync(extraTlPath, """
            translate schinese strings:
                # game/c.rpy:2
                old "Repeat me"
                new "重复"
            """, new UTF8Encoding(false));
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var scan = await new AgentProjectTools().ExtraAsync(snapshot, default);
        Assert.Contains(scan.Candidates, candidate => candidate.Text == "Repeat me" && candidate.AlreadyTranslated);
        // 同一 old 的官方译法在多个 TL 中出现时只保留一次 Eileen 式诊断，不重复提示。
        Assert.Single(scan.Diagnostics.Where(diagnostic => diagnostic.Code == "EXTRA_TEXT_SHARED_TRANSLATION"), diagnostic => diagnostic.Message.Contains("Repeat me", StringComparison.Ordinal));
        // “Menu”只出现在官方 TL 中且译法为空：fallback 候选由 TL 生成并保留 EmptyNative（“Saved!”有源码候选，不重复生成）。
        var native = Assert.Single(scan.Candidates, candidate => candidate.Text == "Menu");
        Assert.Equal(0, native.Line);
        Assert.True(native.EmptyNative);
        Assert.False(native.AlreadyTranslated);
        Assert.Single(scan.Candidates, candidate => candidate.Text == "Saved!" && candidate.Line > 0);
        Assert.Single(scan.Candidates, candidate => candidate.Text == "Saved!" && candidate.Line > 0 && candidate.EmptyNative);
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var (execution, grant, _) = await RegisterAsync(snapshot, project, trial.FullName);
            // 空 TL 优先走原生回填：新增请求必须在提案阶段被拒绝，不能写入受管额外字符串。
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Menu", "菜单")], "空译文必须优先回填", false, null, default));
            Assert.Empty(execution.ExtraState(snapshot).Entries);
            // 不可重复生成：同一请求再次提交仍被拒绝，受管文件始终不出现。
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Menu", "菜单")], "重复提交", false, null, default));
            Assert.Empty(execution.ExtraState(await TestFiles.AnalyzeAsync(project.Root)).Entries);
            Assert.Empty(execution.PatchIds());
            Assert.False(File.Exists(Path.Combine(project.Root, "game", "tl", "schinese", AgentExtraStrings.ModuleFile)));
            // 提案后官方 TL 新添有效译文时，应用必须重新扫描并拒绝，避免同一 old 两处定义。
            var proposal = await execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Finished!", "完成！")], "扫描后回填", false, null, default);
            Assert.Equal(["Finished!"], proposal.Preview.ModuleEntries["EXTRASTRINGS"]);
            await File.AppendAllTextAsync(project.TlPath, "\n\n    old \"Finished!\"\n    new \"处理完毕\"\n", new UTF8Encoding(false));
            var current = await TestFiles.AnalyzeAsync(project.Root);
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ApplyPatchAsync(current, proposal.Id, grant, default));
            Assert.False(File.Exists(Path.Combine(project.Root, "game", "tl", "schinese", AgentExtraStrings.ModuleFile)));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task ExtraStringsCannotBeWrittenToZzzModule()
    {
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Task.Run(() => AgentExtraStrings.ValidateTarget("game/tl/schinese/zzz.rpy", "schinese")));
        Assert.Equal("game/tl/schinese/rls_extra_strings.rpy", AgentExtraStrings.ValidateTarget("game\\tl\\schinese\\rls_extra_strings.rpy", "schinese"));
    }

    [Fact]
    public void DesktopAndAgentShareTheSameManagedFile()
    {
        // 桌面额外文本工作区与 Agent 都必须写入同一个受管文件，否则同一 old 会出现两份定义。
        Assert.Equal(AgentExtraStrings.RelativePath("schinese"), ProjectLayout.UnderGame(new ProjectRoot("."), "tl", "schinese", "rls_extra_strings.rpy"));
        var entries = AgentExtraStrings.Merge(
            [("Saved!", "旧")],
            [new(AgentExtraOperation.Add, "Garden", "花园"), new(AgentExtraOperation.Update, "Saved!", "新", "旧")], "schinese");
        Assert.Equal([("Saved!", "新"), ("Garden", "花园")], entries.Entries);
        Assert.Equal(["add", "update"], entries.Outcomes.Select(outcome => outcome.State));
    }

    [Fact]
    public async Task DuplicateOldInManagedModuleBlocksMerge()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var path = Path.Combine(project.Root, "game", "tl", "schinese", AgentExtraStrings.ModuleFile);
        var module = new ManagedPatchService(new FileSystemService()).CreateExtraStringsModule("schinese",
            [("Notice board", "公告板"), ("Notice board", "公告牌")]);
        var fs = new FileSystemService();
        var root = fs.ValidateProjectRoot(project.Root).Value!;
        var preview = await new ManagedPatchService(fs).PreviewAsync(new(root, "game/tl/schinese/rls_extra_strings.rpy", [module]),
            new Progress<ToolOperationProgress>(), default);
        Assert.True(preview.IsSuccess);
        await File.WriteAllTextAsync(path, "# RLS-ZZZ-BEGIN EXTRASTRINGS\ntranslate schinese strings:\n\n    old \"Notice board\"\n    new \"公告板\"\n\n    old \"Notice board\"\n    new \"公告牌\"\n# RLS-ZZZ-END EXTRASTRINGS\n", new UTF8Encoding(false));
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var state = new AgentProjectTools().ReadExtraStrings(snapshot);
        Assert.Contains(state.Diagnostics, diagnostic => diagnostic.Code == "EXTRA_STRINGS_DUPLICATE");
        var trial = Directory.CreateTempSubdirectory();
        try
        {
            var (execution, _, _) = await RegisterAsync(snapshot, project, trial.FullName);
            await Assert.ThrowsAsync<InvalidDataException>(() => execution.ProposeExtraStringsAsync(snapshot,
                [new(AgentExtraOperation.Add, "Saved!", "已保存！")], "重复条目", false, null, default));
        }
        finally { trial.Delete(true); }
    }

    private static async Task PrependAndAppendAsync(string path)
    {
        var text = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, UserHeader + text + UserFooter, new UTF8Encoding(true));
    }

    private static async Task<(AgentExecution Execution, string Grant, string Package)> RegisterAsync(ProjectSnapshot snapshot,
        TemporaryProject project, string output)
    {
        var registry = Path.Combine(output, "state");
        var manifest = AgentPackage.Export(snapshot, Path.Combine(output, "job"), registry, 6000, false, "en", default);
        var execution = new AgentExecution(new AgentJob(registry, manifest.JobId));
        execution.SetMode(AgentMode.Autonomous);
        var grant = execution.GrantSession(TimeSpan.FromMinutes(5), AgentWriteScope.ExtraStrings);
        _ = project;
        return (execution, grant, Path.Combine(output, "job"));
    }
}
