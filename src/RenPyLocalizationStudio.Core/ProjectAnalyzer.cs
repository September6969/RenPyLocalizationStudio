namespace RenPyLocalizationStudio.Core;

public sealed class ProjectAnalyzer
{
    private readonly RenPySourceParser _sourceParser = new();
    private readonly TlParser _tlParser = new();

    internal ProjectSnapshot Analyze(
        string projectRoot,
        string gameDirectory,
        string language,
        IReadOnlyList<(Utf8TextFile File, string RelativePath)> sourceFiles,
        IReadOnlyList<(Utf8TextFile File, string RelativePath)> translationFiles)
    {
        var snapshot = new ProjectSnapshot
        {
            ProjectRoot = projectRoot,
            GameDirectory = gameDirectory,
            Language = language
        };

        foreach (var source in sourceFiles)
        {
            try
            {
                snapshot.Sources.Add(_sourceParser.Parse(source.File, source.RelativePath));
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "SOURCE_PARSE_FAILED",
                    exception.Message,
                    TextUtilities.NormalizePath(source.RelativePath)));
            }
        }

        foreach (var translation in translationFiles)
        {
            try
            {
                snapshot.TlDocuments.Add(_tlParser.Parse(translation.File, translation.RelativePath, language));
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "TL_PARSE_FAILED",
                    exception.Message,
                    TextUtilities.NormalizePath(translation.RelativePath)));
            }
        }

        MergeGraphs(snapshot);
        DiagnoseDuplicateDialogueIdentifiers(snapshot);
        TranslationBindingStage.Bind(snapshot);
        foreach (var diagnostic in snapshot.Sources.SelectMany(source => source.Diagnostics)
                     .Concat(snapshot.TlDocuments.SelectMany(document => document.Diagnostics)))
        {
            snapshot.Diagnostics.Add(diagnostic);
        }

        return snapshot;
    }

    private static void DiagnoseDuplicateDialogueIdentifiers(ProjectSnapshot snapshot)
    {
        foreach (var group in snapshot.TranslationUnits
                     .Where(unit => unit.Kind == TranslationUnitKind.Dialogue && !string.IsNullOrWhiteSpace(unit.Identifier))
                     .GroupBy(unit => unit.Identifier!, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            foreach (var unit in group)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "DUPLICATE_DIALOGUE_ID",
                    $"dialogue 翻译 ID {group.Key} 存在重复定义，保存前必须修复。",
                    unit.RelativeTlPath,
                    unit.HeaderLine,
                    DiagnosticCategory.Parsing,
                    "请在 Ren’Py 源码或 tl 文件中消除重复 translate ID。"));
            }
        }
    }

    private static void MergeGraphs(ProjectSnapshot snapshot)
    {
        foreach (var source in snapshot.Sources)
        {
            snapshot.Graph.Nodes.AddRange(source.Graph.Nodes);
            snapshot.Graph.Edges.AddRange(source.Graph.Edges);
            foreach (var continuation in source.Graph.CallContinuations)
                snapshot.Graph.CallContinuations[continuation.Key] = continuation.Value;
            foreach (var (name, node) in source.Graph.Labels)
            {
                if (!snapshot.Graph.Labels.TryAdd(name, node))
                {
                    snapshot.Diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        "DUPLICATE_LABEL",
                        $"label {name} 存在重复定义。",
                        node.Region.RelativePath,
                        node.Region.StartLine));
                }
            }
        }

        var existing = snapshot.Graph.Edges.Select(edge => (edge.FromId, edge.ToId, edge.Kind)).ToHashSet();
        foreach (var node in snapshot.Graph.Nodes.Where(node => node.Kind is FlowNodeKind.Jump or FlowNodeKind.Call))
        {
            if (node.Target is not null && snapshot.Graph.Labels.TryGetValue(node.Target, out var target))
            {
                var kind = node.Kind == FlowNodeKind.Jump ? FlowEdgeKind.Jump : FlowEdgeKind.Call;
                if (existing.Add((node.Id, target.Id, kind)))
                {
                    snapshot.Graph.Edges.Add(new FlowEdge(node.Id, target.Id, kind));
                }
            }
            else
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    "UNRESOLVED_LABEL",
                    $"找不到跳转目标：{node.Target}",
                    node.Region.RelativePath,
                    node.Region.StartLine));
            }
        }


        var nodesById = snapshot.Graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        foreach (var (callId, continuationId) in snapshot.Graph.CallContinuations)
        {
            if (!nodesById.TryGetValue(callId, out var call) || call.Target is null ||
                !snapshot.Graph.Labels.TryGetValue(call.Target, out var targetLabel)) continue;

            foreach (var returnNode in snapshot.Graph.Nodes.Where(node =>
                         node.Kind == FlowNodeKind.Return && IsDescendantOf(node, targetLabel.Id, nodesById)))
            {
                if (existing.Add((returnNode.Id, continuationId, FlowEdgeKind.Return)))
                    snapshot.Graph.Edges.Add(new FlowEdge(returnNode.Id, continuationId, FlowEdgeKind.Return));
            }
        }
    }

    private static bool IsDescendantOf(FlowNode node, string ancestorId, IReadOnlyDictionary<string, FlowNode> nodesById)
    {
        var parentId = node.ParentId;
        while (parentId is not null && nodesById.TryGetValue(parentId, out var parent))
        {
            if (parent.Id == ancestorId) return true;
            parentId = parent.ParentId;
        }
        return false;
    }
}
