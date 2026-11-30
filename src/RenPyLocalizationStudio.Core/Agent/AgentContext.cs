namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentReference(string Path, int Line, string? NodeId);
public sealed record AgentTarget(string Key, string Original, string Baseline, string OriginalHash,
    string Group, string? Speaker, string? NodeId, AgentReference[] References, string Location);
public sealed record AgentBatch(int Number, string Group, IReadOnlyList<AgentTarget> Targets,
    int EstimatedInput, int EstimatedOutput, string? PreviousKey, string? NextKey);

public static class AgentContext
{
    public static IEnumerable<AgentBatch> Batches(ProjectSnapshot project, int budget, bool revise, CancellationToken token)
    {
        if (budget is < 128 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(budget));
        var storyOrder = FlowProjectionService.Project(project, FlowGroupingMode.StoryPath)
            .Select((row, index) => (row.Key, index)).ToDictionary(pair => pair.Key, pair => pair.index);
        var labels = FlowProjectionService.Project(project, FlowGroupingMode.Label)
            .ToDictionary(row => row.Key, row => row.GroupKey);
        var ordered = TranslationReadSnapshot.Capture(project)
            .Where(row => row.Writable && !row.Raw && !row.Conflict && !string.IsNullOrWhiteSpace(row.Original))
            .OrderBy(row => row.Unit?.BoundNode is { } node ? storyOrder[node.Id] : int.MaxValue)
            .ThenBy(row => row.Path, StringComparer.Ordinal).ThenBy(row => row.Line);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<AgentTarget>();
        var input = 0;
        var output = 0;
        var number = 1;
        string? previous = null;
        foreach (var row in ordered)
        {
            token.ThrowIfCancellationRequested();
            var key = TranslationIdentity.Key(row);
            if (!keys.Add(key)) throw new InvalidDataException($"翻译标识重复：{key}");
            if (!revise && !string.IsNullOrWhiteSpace(row.Translation)) continue;
            var node = row.Unit?.BoundNode;
            var group = node is not null ? node.Region.RelativePath + "/" + labels[node.Id]
                : row.Shared is not null ? "strings/" + row.Path : "dialogue/" + row.Path;
            AgentReference[] references = row.Shared?.References.Select(r => new AgentReference(r.SourcePath, r.SourceLine, r.Node?.Id)).ToArray()
                ?? (node is null ? [] : [new(node.Region.RelativePath, node.Region.StartLine, node.Id)]);
            var target = new AgentTarget(key, row.Original!, row.Translation, TranslationIdentity.Hash(row.Original!),
                group, node?.Speaker, node?.Id, references, row.Impact);
            var cost = 48 + (target.Original.Length + target.Baseline.Length + target.Location.Length) / 2 + references.Length * 12;
            var expected = 16 + target.Original.Length;
            if (batch.Count > 0 && (batch[0].Group != group || cost + expected + input + output > budget))
            {
                yield return new(number++, batch[0].Group, batch, input, output, previous, key);
                previous = batch[^1].Key;
                batch = [];
                input = output = 0;
            }
            batch.Add(target);
            input += cost;
            output += expected;
        }
        if (batch.Count > 0) yield return new(number, batch[0].Group, batch, input, output, previous, null);
    }
}
