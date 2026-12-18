namespace RenPyLocalizationStudio.Core;

/// <summary>组合各源码文件的流程图，并补齐项目级跳转、调用与返回边。</summary>
internal static class ProjectFlowAssemblyStage
{
    public static void Assemble(ProjectSnapshot snapshot)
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

        AddReturnEdges(snapshot.Graph, existing);
    }

    private static void AddReturnEdges(FlowGraph graph, HashSet<(string FromId, string ToId, FlowEdgeKind Kind)> existing)
    {
        var nodesById = graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var returnsByLabel = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var calls = new List<(List<string> ReturnIds, string ContinuationId)>();
        foreach (var (callId, continuationId) in graph.CallContinuations)
        {
            if (!nodesById.TryGetValue(callId, out var call) || call.Target is null ||
                !graph.Labels.TryGetValue(call.Target, out var label)) continue;

            if (!returnsByLabel.TryGetValue(label.Id, out var returnIds))
            {
                returnIds = [];
                returnsByLabel.Add(label.Id, returnIds);
            }
            calls.Add((returnIds, continuationId));
        }

        if (calls.Count == 0) return;

        // 只沿实际父节点收集，按原节点顺序为各调用目标建立一次返回索引。
        foreach (var node in graph.Nodes)
        {
            if (node.Kind != FlowNodeKind.Return) continue;
            var parentId = node.ParentId;
            while (parentId is not null && nodesById.TryGetValue(parentId, out var parent))
            {
                if (returnsByLabel.TryGetValue(parent.Id, out var returnIds))
                    returnIds.Add(node.Id);
                parentId = parent.ParentId;
            }
        }

        // 同一目标的调用共享返回列表，但仍按原调用顺序补边，保留已有文件内边的说明。
        foreach (var (returnIds, continuationId) in calls)
        {
            foreach (var returnId in returnIds)
            {
                if (existing.Add((returnId, continuationId, FlowEdgeKind.Return)))
                    graph.Edges.Add(new FlowEdge(returnId, continuationId, FlowEdgeKind.Return));
            }
        }
    }
}
