using RenPyLocalizationStudio.Core;

namespace RenPyLocalizationStudio.Tests;

public sealed class TranslationBindingStageTests
{
    [Fact]
    public void Bind_行号优先并保留原节点与有序诊断()
    {
        var snapshot = Snapshot();
        var source = Source(snapshot);
        var first = Node("first", FlowNodeKind.Dialogue, 2, "不同原文");
        var second = Node("second", FlowNodeKind.Dialogue, 2, "注释原文");
        var unique = Node("unique", FlowNodeKind.Choice, 14, "独有");
        var composed = Node("composed", FlowNodeKind.Dialogue, 30, "É");
        var decomposed = Node("decomposed", FlowNodeKind.Dialogue, 31, "E\u0301");
        AddNodes(snapshot, source, first, second, unique, composed, decomposed,
            Node("repeat-1", FlowNodeKind.Dialogue, 4, "重复"),
            Node("repeat-2", FlowNodeKind.Dialogue, 5, "重复"));
        source.ScreenRegions.AddRange([new("game/script.rpy", 22, 23), new("game/script.rpy", 16, 40)]);
        var exact = Unit(TranslationUnitKind.Dialogue, 1, 2, original: "e \"注释原文\"");
        var onScreen = Unit(TranslationUnitKind.String, 2, 35, oldText: "独有");
        var ordinal = Unit(TranslationUnitKind.Dialogue, 3, 90, original: "e \"E\u0301\"");
        var ambiguous = Unit(TranslationUnitKind.Dialogue, 4, 91, original: "e \"重复\"");
        Document(snapshot, exact, onScreen, ordinal, ambiguous);

        TranslationBindingStage.Bind(snapshot);

        Assert.Same(first, exact.BoundNode);
        Assert.Same(unique, onScreen.BoundNode);
        Assert.Equal(StringSourceKind.Screen, onScreen.SourceKind);
        Assert.Same(decomposed, ordinal.BoundNode);
        Assert.Null(ambiguous.BoundNode);
        Assert.Equal(
            new[] { ("AMBIGUOUS_BINDING", (int?)4), ("UNBOUND_TRANSLATION", (int?)4) },
            snapshot.Diagnostics.Select(diagnostic => (diagnostic.Code, diagnostic.Line)));
    }

    [Fact]
    public void Bind_共享引用按节点身份和原路径行分阶段去重()
    {
        var snapshot = Snapshot();
        var source = Source(snapshot);
        var choices = Enumerable.Range(0, 10)
            .Select(i => Node($"choice-{i}", FlowNodeKind.Choice, 10 + i, "共享"))
            .ToArray();
        AddNodes(snapshot, source, choices);
        source.StringOccurrences.AddRange([
            new("共享", new("game/script.rpy", 11, 11), StringSourceKind.Screen),
            new("共享", new("game/script.rpy", 20, 20), StringSourceKind.Screen),
            new("共享", new("game/script.rpy", 20, 21), StringSourceKind.Other),
            new("共享", new("GAME/SCRIPT.RPY", 20, 20), StringSourceKind.Other),
            new("共享", new("game/script.rpy", 10, 10), StringSourceKind.Other)
        ]);
        var firstDefinition = Unit(TranslationUnitKind.String, 1, 10, oldText: "共享", translation: "甲");
        var secondDefinition = Unit(TranslationUnitKind.String, 2, 10, oldText: "共享", translation: "乙");
        Document(snapshot, firstDefinition, secondDefinition);

        TranslationBindingStage.Bind(snapshot);

        var shared = Assert.Single(snapshot.SharedStrings);
        Assert.True(shared.HasConflict);
        Assert.Equal("甲", shared.Translation);
        Assert.Same(firstDefinition, shared.Definitions[0]);
        Assert.Same(secondDefinition, shared.Definitions[1]);
        Assert.Same(firstDefinition, shared.References[0].Unit);
        Assert.Same(secondDefinition, shared.References[1].Unit);
        Assert.Same(choices[0], shared.References[0].Node);
        Assert.Same(choices[0], shared.References[1].Node);
        Assert.Equal(choices.Skip(1), shared.References.Skip(2).Take(9).Select(reference => reference.Node!));
        // The bound definitions retain their differently-cased raw SourcePath; line 10
        // from the lowercase source document is therefore a distinct occurrence.
        Assert.Equal(
            new[] { ("game/script.rpy", 20), ("GAME/SCRIPT.RPY", 20), ("game/script.rpy", 10) },
            shared.References.Skip(11).Select(reference => (reference.SourcePath, reference.SourceLine)));
        Assert.Equal("DUPLICATE_STRING_CONFLICT", Assert.Single(snapshot.Diagnostics).Code);
    }

    [Fact]
    public void Bind_同路径的新快照不复用旧绑定对象()
    {
        var before = Snapshot();
        var after = Snapshot();
        var prior = Node("same-id", FlowNodeKind.Dialogue, 2, "原");
        var current = Node("same-id", FlowNodeKind.Dialogue, 2, "改");
        var beforeUnit = Unit(TranslationUnitKind.Dialogue, 1, 2);
        var afterUnit = Unit(TranslationUnitKind.Dialogue, 1, 2);
        AddNodes(before, Source(before), prior);
        AddNodes(after, Source(after), current);
        Document(before, beforeUnit);
        Document(after, afterUnit);

        TranslationBindingStage.Bind(before);
        TranslationBindingStage.Bind(after);

        Assert.Same(prior, beforeUnit.BoundNode);
        Assert.Same(current, afterUnit.BoundNode);
    }

    private static ProjectSnapshot Snapshot() => new()
    {
        ProjectRoot = Path.Combine(Path.GetTempPath(), "binding-fixture"),
        GameDirectory = Path.Combine(Path.GetTempPath(), "binding-fixture", "game"),
        Language = "schinese"
    };

    private static SourceDocument Source(ProjectSnapshot snapshot)
    {
        var source = new SourceDocument
        {
            File = TestFiles.InMemory(string.Empty),
            RelativePath = "game/script.rpy"
        };
        snapshot.Sources.Add(source);
        return source;
    }

    private static FlowNode Node(string id, FlowNodeKind kind, int line, string text) => new()
    {
        Id = id,
        Kind = kind,
        DisplayText = text,
        Region = new SourceRegion("game/script.rpy", line, line),
        OriginalText = text
    };

    private static void AddNodes(ProjectSnapshot snapshot, SourceDocument source, params FlowNode[] nodes)
    {
        source.Graph.Nodes.AddRange(nodes);
        snapshot.Graph.Nodes.AddRange(nodes);
    }

    private static TranslationUnit Unit(
        TranslationUnitKind kind,
        int header,
        int line,
        string? oldText = null,
        string? original = null,
        string translation = "") => new()
        {
            Kind = kind,
            Language = "schinese",
            FilePath = "tl.rpy",
            RelativeTlPath = "game/tl/schinese/tl.rpy",
            HeaderLine = header,
            BlockSpan = new TextSpan(0, 0),
            SourcePath = "Game/Script.rpy",
            SourceLine = line,
            Identifier = kind == TranslationUnitKind.Dialogue ? $"dialogue_{header}" : null,
            OldText = oldText,
            OriginalStatement = original,
            TranslationText = translation
        };

    private static void Document(ProjectSnapshot snapshot, params TranslationUnit[] units)
    {
        var document = new TlDocument
        {
            File = TestFiles.InMemory(string.Empty),
            RelativePath = "game/tl/schinese/tl.rpy",
            Language = snapshot.Language
        };
        document.Units.AddRange(units);
        snapshot.TlDocuments.Add(document);
    }
}
