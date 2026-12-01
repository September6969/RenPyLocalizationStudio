namespace RenPyLocalizationStudio.Core.Agent;

internal sealed class AgentExportContext
{
    private readonly ProjectSnapshot _snapshot;
    private readonly AgentContextRange _range;
    private readonly AgentSourceContext _sourceContext;
    private readonly Dictionary<string, SortedSet<int>> _lines = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _speakers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _originals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _labelLines;

    public IReadOnlyList<AgentCharacter> Characters { get; private set; } = [];
    public IReadOnlyList<FlowNode> Nodes { get; private set; } = [];
    public IReadOnlyList<FlowEdge> Edges { get; private set; } = [];

    public AgentExportContext(ProjectSnapshot snapshot, AgentContextRange range, CancellationToken token)
    {
        _snapshot = snapshot;
        _range = range;
        _sourceContext = new AgentSourceContext(snapshot, token);
        _labelLines = snapshot.Graph.Nodes.Where(node => node.Kind == FlowNodeKind.Label)
            .GroupBy(node => node.Region.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(node => node.Region.StartLine).Distinct().Order().ToArray(),
                StringComparer.OrdinalIgnoreCase);
    }

    public void Add(AgentTarget target)
    {
        if (_range == AgentContextRange.Full) return;
        _originals.Add(target.Original);
        if (target.Speaker is { } speaker) _speakers.Add(speaker);
        var radius = _range == AgentContextRange.Minimal ? 2 : 6;
        foreach (var reference in target.References)
        {
            AddLines(reference.Path, reference.Line, radius);
            if (_range != AgentContextRange.Standard) continue;
            if (_sourceContext.Nearest(reference.Path, reference.Line) is { } scene)
                AddLines(reference.Path, scene.Line, 0);
        }
    }

    public void Complete(CancellationToken token)
    {
        if (_range == AgentContextRange.Full)
        {
            Characters = _sourceContext.Characters;
            Nodes = _snapshot.Graph.Nodes;
            Edges = _snapshot.Graph.Edges;
            return;
        }

        Characters = _sourceContext.Characters.Where(character => _speakers.Contains(character.Identifier)).ToArray();
        foreach (var character in Characters) AddLines(character.Path, character.Line, 0);
        if (_range == AgentContextRange.Minimal) return;

        var regionNodes = _snapshot.Graph.Nodes.Where(node => Includes(node.Region.RelativePath, node.Region.StartLine))
            .Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var branches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in _snapshot.Graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (regionNodes.Contains(edge.FromId)) branches.Add(edge.ToId);
        }
        foreach (var node in _snapshot.Graph.Nodes.Where(node => branches.Contains(node.Id) && node.Kind == FlowNodeKind.Label))
            AddLines(node.Region.RelativePath, node.Region.StartLine, 0);

        Nodes = _snapshot.Graph.Nodes.Where(node => Includes(node.Region.RelativePath, node.Region.StartLine)).ToArray();
        var exported = Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        Edges = _snapshot.Graph.Edges.Where(edge => exported.Contains(edge.FromId) && exported.Contains(edge.ToId)).ToArray();
    }

    public bool IncludesFile(string path) => _range == AgentContextRange.Full || _lines.ContainsKey(path);

    public bool Includes(string path, int line) => _range == AgentContextRange.Full ||
        _lines.TryGetValue(path, out var lines) && lines.Contains(line);

    public bool Includes(TranslationReadEntry row) => _range == AgentContextRange.Full ||
        (row.Unit?.BoundNode?.Region is { } region && Includes(region.RelativePath, region.StartLine)) ||
        (row.Unit is { SourcePath: { } path, SourceLine: { } line } && Includes(path, line)) ||
        row.Shared?.References.Any(reference => Includes(reference.SourcePath, reference.SourceLine)) == true;

    public bool ContainsTerm(string term) => term.Length > 0 &&
        _originals.Any(original => original.Contains(term, StringComparison.OrdinalIgnoreCase));

    internal readonly record struct LineRange(int StartLine, int EndLine);

    public IReadOnlyList<LineRange> Ranges(SourceDocument file)
    {
        var result = new List<LineRange>();
        if (!_lines.TryGetValue(file.RelativePath, out var lines)) return result;
        var text = file.File.Text;
        var lineCount = text.Count(c => c == '\n') + (text.Length > 0 && !text.EndsWith('\n') ? 1 : 0);
        foreach (var line in lines)
        {
            if (line > lineCount) break;
            if (result.Count > 0 && result[^1].EndLine + 1 == line)
                result[^1] = result[^1] with { EndLine = line };
            else result.Add(new(line, line));
        }
        return result;
    }

    public void WriteExcerpts(TextWriter writer, SourceDocument file, IReadOnlyList<LineRange> ranges, CancellationToken token)
    {
        using var source = new StringReader(file.File.Text);
        var line = 0;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            writer.WriteLine($"# 原文件第 {range.StartLine}–{range.EndLine} 行");
            while (line < range.EndLine && source.ReadLine() is { } text)
                if (++line >= range.StartLine) writer.WriteLine(text);
        }
    }

    private void AddLines(string path, int line, int radius)
    {
        if (line <= 0 || string.IsNullOrWhiteSpace(path)) return;
        var start = Math.Max(1, line - radius);
        var end = line + radius;
        if (_labelLines.TryGetValue(path, out var labels))
        {
            // 限制相邻文本，不跨到同一文件中旁边未选中的剧情段。
            var index = Array.BinarySearch(labels, line);
            if (index < 0) index = ~index - 1;
            if (index >= 0) start = Math.Max(start, labels[index]);
            if (index + 1 < labels.Length) end = Math.Min(end, labels[index + 1] - 1);
            if (index >= 0 && radius > 2) AddLine(path, labels[index]);
        }
        for (var selected = start; selected <= end; selected++) AddLine(path, selected);
    }

    private void AddLine(string path, int line)
    {
        if (!_lines.TryGetValue(path, out var lines)) _lines[path] = lines = [];
        lines.Add(line);
    }
}
