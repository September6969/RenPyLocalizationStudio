using System.Text.RegularExpressions;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentExportScope(string? File = null, string? Label = null, string? Scene = null,
    bool QualityOnly = false, IReadOnlySet<string>? Keys = null, AgentContextRange Range = AgentContextRange.Standard)
{
    public string Summary() => $"范围 {Range} · 质量异常仅选 {QualityOnly} · 文件 {File ?? "全部"} · Label {Label ?? "全部"} · 场景 {Scene ?? "全部"}";
}

/// <summary>
/// 上下文范围：精简只给必要上下文；标准为默认，含相关 Label/分支、已有译文与记忆；完整追加全量源码索引、剧情图与全部候选。
/// 翻译目标（哪些条目）与上下文范围相互独立。
/// </summary>
public enum AgentContextRange { Minimal, Standard, Full }

internal sealed record AgentCharacter(string Identifier, string DisplayName, string Path, int Line);
internal sealed record SceneAnchor(string Statement, int Line);
internal sealed class AgentSourceContext
{
    private readonly Dictionary<string, SortedList<int, SceneAnchor?>> _scenes = new(StringComparer.OrdinalIgnoreCase);
    public List<AgentCharacter> Characters { get; } = [];
    private static readonly Regex Character = new("""^define\s+(?<id>[\w.]+)\s*=\s*Character\(\s*"(?<name>(?:\\.|[^"\\])*)"\s*[,)]""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public AgentSourceContext(ProjectSnapshot project, CancellationToken token)
    {
        foreach (var source in project.Sources)
        {
            var scenes = new SortedList<int, SceneAnchor?>();
            _scenes[source.RelativePath] = scenes;
            using var reader = new StringReader(source.File.Text);
            var line = 0;
            while (reader.ReadLine() is { } raw)
            {
                token.ThrowIfCancellationRequested();
                line++;
                var statement = raw.TrimStart();
                if (statement.StartsWith("label ", StringComparison.Ordinal)) scenes.Add(line, null);
                if (statement.StartsWith("scene ", StringComparison.Ordinal)) scenes.Add(line, new(statement, line));
                if (!statement.StartsWith("define ", StringComparison.Ordinal)) continue;
                var match = Character.Match(statement);
                if (match.Success) Characters.Add(new(match.Groups["id"].Value, TextUtilities.UnescapeRenPyString(match.Groups["name"].Value), source.RelativePath, line));
            }
        }
    }

    public SceneAnchor? Nearest(string path, int line)
    {
        if (!_scenes.TryGetValue(path, out var scenes)) return null;
        var lo = 0;
        var hi = scenes.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (scenes.Keys[mid] <= line) lo = mid + 1;
            else hi = mid;
        }
        return lo == 0 ? null : scenes.Values[lo - 1];
    }
}
