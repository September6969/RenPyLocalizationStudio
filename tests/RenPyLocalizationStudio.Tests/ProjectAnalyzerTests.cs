using RenPyLocalizationStudio.Core;

namespace RenPyLocalizationStudio.Tests;

public sealed class ProjectAnalyzerTests
{
    [Fact]
    public async Task Analyze_相同Old共享译文并覆盖Menu与Screen引用()
    {
        const string source = """
label start:
    menu:
        "确定":
            jump next

screen confirmation():
    textbutton _("确定")

label next:
    return
""";
        const string tl = """
translate schinese strings:
    # game/script.rpy:3
    old "确定"
    new "确认"
""";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);

        var entry = Assert.Single(snapshot.SharedStrings);
        Assert.Equal("确认", entry.Translation);
        Assert.Contains(entry.References, reference => reference.SourceKind == StringSourceKind.Menu);
        Assert.Contains(entry.References, reference => reference.SourceKind == StringSourceKind.Screen);
        entry.Translation = "好";
        Assert.All(entry.Definitions, definition => Assert.Equal("好", definition.TranslationText));
    }

    [Fact]
    public async Task Analyze_解析跨文件Jump但不连接跨文件自然落入()
    {
        const string source = """
label start:
    jump second
""";
        const string tl = """
translate schinese strings:
""";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);
        var secondPath = Path.Combine(project.Root, "game", "second.rpy");
        await File.WriteAllTextAsync(secondPath, "label second:\n    return\n", new System.Text.UTF8Encoding(false));

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var jump = Assert.Single(snapshot.Graph.Nodes, node => node.Kind == FlowNodeKind.Jump);
        var target = snapshot.Graph.Labels["second"];

        Assert.Contains(snapshot.Graph.Edges, edge => edge.FromId == jump.Id && edge.ToId == target.Id && edge.Kind == FlowEdgeKind.Jump);
        var firstEnd = Assert.Single(snapshot.Graph.Nodes, node => node.Kind == FlowNodeKind.EndOfFile && node.Region.RelativePath == "game/script.rpy");
        Assert.DoesNotContain(snapshot.Graph.Edges, edge => edge.FromId == firstEnd.Id && edge.ToId == target.Id);
    }

    [Fact]
    public async Task Analyze_字符串行号偏移时按唯一Old绑定菜单选项()
    {
        const string source = """
label start:
    menu:
        "Keep it friendly":
            return
""";
        const string tl = """
translate schinese strings:
    # game/script.rpy:4
    old "Keep it friendly"
    new "友好一点"
""";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var choice = Assert.Single(snapshot.Graph.Nodes, node => node.Kind == FlowNodeKind.Choice);
        var unit = Assert.Single(snapshot.TranslationUnits);

        Assert.Same(choice, unit.BoundNode);
        Assert.DoesNotContain(snapshot.Diagnostics, diagnostic => diagnostic.Code == "UNBOUND_TRANSLATION");
    }

    [Fact]
    public async Task Analyze_普通字符串不应被诊断为未绑定剧情翻译()
    {
        const string source = """
label start:
    return
""";
        const string tl = """
translate schinese strings:
    # game/script.rpy:1
    old "Timo"
    new "提莫"
""";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);

        Assert.Single(snapshot.SharedStrings);
        Assert.DoesNotContain(snapshot.Diagnostics, diagnostic => diagnostic.Code == "UNBOUND_TRANSLATION");
    }

    [Fact]
    public async Task Analyze_样式翻译块不应被诊断为未绑定剧情翻译()
    {
        const string source = """
label start:
    return
""";
        const string tl = """
translate schinese style endscene_stats is text:
    font "tl/schinese/fonts/font.ttf"
""";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);

        Assert.DoesNotContain(snapshot.TranslationUnits, unit => unit.IsUnboundFlowTranslation);
        Assert.DoesNotContain(snapshot.Diagnostics, diagnostic => diagnostic.Code == "UNBOUND_TRANSLATION");
    }

    [Fact]
    public async Task Analyze_重复DialogueId生成阻断诊断()
    {
        const string source = "label start:\n    \"A\"\n    \"B\"\n";
        const string tl = "# game/script.rpy:2\ntranslate schinese duplicate_id:\n    \"甲\"\n";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);
        await File.WriteAllTextAsync(Path.Combine(project.Root, "game", "tl", "schinese", "second.rpy"),
            "# game/script.rpy:3\ntranslate schinese duplicate_id:\n    \"乙\"\n");

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);

        Assert.Equal(2, snapshot.Diagnostics.Count(diagnostic => diagnostic.Code == "DUPLICATE_DIALOGUE_ID"));
        Assert.Contains(new ProjectWriter(new RenPyLocalizationStudio.Core.Services.FileSystemService()).Validate(snapshot),
            diagnostic => diagnostic.Code == "DUPLICATE_DIALOGUE_ID");
    }

    [Fact]
    public async Task Analyze_跨文件Call的Return连接调用继续点()
    {
        const string source = """
label start:
    call sub
    "Continue"
""";
        const string tl = "translate schinese strings:\n";
        await using var project = await TestFiles.CreateProjectAsync(source, tl);
        await File.WriteAllTextAsync(Path.Combine(project.Root, "game", "sub.rpy"),
            "label sub:\n    \"Sub\"\n    return\n");

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var returnNode = Assert.Single(snapshot.Graph.Nodes, node => node.Kind == FlowNodeKind.Return);
        var continuation = Assert.Single(snapshot.Graph.Nodes, node => node.OriginalText == "Continue");

        Assert.Contains(snapshot.Graph.Edges, edge =>
            edge.FromId == returnNode.Id && edge.ToId == continuation.Id && edge.Kind == FlowEdgeKind.Return);
    }

    [Fact]
    public async Task Analyze_重复跨文件Call按调用与Return顺序补边且保留文件内边说明()
    {
        const string caller = """
            label start:
                call sub
                "First"
                call sub
                "Second"
            """;
        const string callee = """
            label sub:
                if flag:
                    return
                return

            label .unused:
                return

            label local:
                call sub
                "Local"
            """;
        await using var project = await TestFiles.CreateProjectAsync(caller, "translate schinese strings:\n");
        await File.WriteAllTextAsync(Path.Combine(project.Root, "game", "sub.rpy"), callee);

        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var first = snapshot.Graph.Nodes.Single(node => node.OriginalText == "First").Id;
        var second = snapshot.Graph.Nodes.Single(node => node.OriginalText == "Second").Id;
        var local = snapshot.Graph.Nodes.Single(node => node.OriginalText == "Local").Id;
        const string nestedReturn = "game/sub.rpy:3:Return";
        const string plainReturn = "game/sub.rpy:4:Return";

        Assert.Equal(
            new[]
            {
                new FlowEdge(nestedReturn, local, FlowEdgeKind.Return, $"return → {local}"),
                new FlowEdge(plainReturn, local, FlowEdgeKind.Return, $"return → {local}"),
                new FlowEdge(nestedReturn, first, FlowEdgeKind.Return),
                new FlowEdge(plainReturn, first, FlowEdgeKind.Return),
                new FlowEdge(nestedReturn, second, FlowEdgeKind.Return),
                new FlowEdge(plainReturn, second, FlowEdgeKind.Return)
            },
            snapshot.Graph.Edges.Where(edge => edge.Kind == FlowEdgeKind.Return).ToArray());
    }
}
