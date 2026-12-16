using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

internal static class AgentEditorialTerms
{
    // 桌面设置是人工术语的持久化来源；只投影当前项目与语言的术语字段。
    private sealed record Settings(IReadOnlyList<Workspace>? TranslationWorkspaces);
    private sealed record Workspace(string? ProjectPath, string? Language, IReadOnlyList<GlossaryTerm>? Glossary);

    public static IReadOnlyList<GlossaryTerm> Read(ProjectSnapshot project)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenPyLocalizationStudio", "settings.json");
        if (!File.Exists(path)) return [];
        using var input = File.OpenRead(path);
        var settings = JsonSerializer.Deserialize<Settings>(input);
        foreach (var workspace in settings?.TranslationWorkspaces ?? [])
        {
            if (workspace.Language != project.Language || string.IsNullOrWhiteSpace(workspace.ProjectPath)) continue;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.ProjectPath));
            var game = Path.GetFileName(root).Equals("game", StringComparison.OrdinalIgnoreCase) ? root : Path.Combine(root, "game");
            if (game.Equals(Path.TrimEndingDirectorySeparator(project.GameDirectory), StringComparison.OrdinalIgnoreCase))
                return workspace.Glossary ?? [];
        }
        return [];
    }
}
