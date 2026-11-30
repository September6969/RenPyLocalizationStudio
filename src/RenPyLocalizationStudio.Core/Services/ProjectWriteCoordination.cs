namespace RenPyLocalizationStudio.Core.Services;

public static class ProjectWriteCoordination
{
    private static readonly AsyncLocal<string?> ActiveProject = new();

    private static string DirectoryFor(ProjectRoot project)
    {
        var game = Path.GetFullPath(Path.Combine(project.FullPath, ProjectLayout.GameDirectory(project)));
        var key = TranslationIdentity.Hash(Path.TrimEndingDirectorySeparator(game).ToUpperInvariant());
        return Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RenPyLocalizationStudio", "Agent", "locks", key)).FullName;
    }

    public static IDisposable MarkEditing(ProjectRoot project)
    {
        var path = Path.Combine(DirectoryFor(project), $"editor-{Guid.NewGuid():N}.lock");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public static async Task<T> ExclusiveAsync<T>(ProjectRoot project, bool external, Func<Task<T>> work, CancellationToken token)
    {
        var directory = DirectoryFor(project);
        if (ActiveProject.Value == directory) return await work().ConfigureAwait(false);
        using var writer = await OpenExclusiveAsync(Path.Combine(directory, "writer.lock"), token).ConfigureAwait(false);
        if (external) CheckEditors(project);
        ActiveProject.Value = directory;
        try { return await work().ConfigureAwait(false); }
        finally { ActiveProject.Value = null; }
    }

    public static void CheckEditors(ProjectRoot project)
    {
        if (Directory.EnumerateFiles(DirectoryFor(project), "editor-*.lock").Any())
            throw new IOException("桌面会话有未保存的编辑，请保存或撤销后再应用。");
    }

    private static async Task<FileStream> OpenExclusiveAsync(string path, CancellationToken token)
    {
        for (var retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 100)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
    }
}
