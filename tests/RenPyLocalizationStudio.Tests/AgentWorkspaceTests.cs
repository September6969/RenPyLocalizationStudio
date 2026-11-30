using System.IO.Compression;
using System.Text.Json;
using RenPyLocalizationStudio.Core.Agent;

namespace RenPyLocalizationStudio.Tests;

public sealed class AgentWorkspaceTests
{
    private const string Source = """
        label start:
            e "Hello [name]!"
            e "Hello [name]!"
            return
        """;
    private const string Tl = """
        # game/script.rpy:2
        translate schinese hello_a:
            # e "Hello [name]!"
            e ""

        # game/script.rpy:3
        translate schinese hello_b:
            # e "Hello [name]!"
            e "已有 [name]"
        """;

    [Fact]
    public async Task AuthorizedTranslationUsesWriterAndRollbackPreservesLaterEdits()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl, true, "\r\n");
        var original = await File.ReadAllBytesAsync(project.TlPath);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var output = Directory.CreateTempSubdirectory();
        try
        {
            var registry = Path.Combine(output.FullName, "state");
            var manifest = AgentPackage.Export(snapshot, Path.Combine(output.FullName, "job"), registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var item = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets.Single();
            var data = new AgentResult(manifest.JobId, "schinese", 1, item.Key, "你好 [name]！", "普通译文");
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Empty(job.Review(snapshot, stream, true, default).Errors);
            var execution = new AgentExecution(job);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => execution.ApplyAsync(snapshot, null, default));
            var grant = execution.GrantTranslationSession(TimeSpan.FromMinutes(2));
            using (RenPyLocalizationStudio.Core.Services.ProjectWriteCoordination.MarkEditing(new(project.Root)))
                await Assert.ThrowsAsync<IOException>(() => execution.ApplyAsync(snapshot, grant, default));
            var applied = await execution.ApplyAsync(snapshot, grant, default);
            Assert.Equal("applied", Assert.Single(applied.Files).State);
            var changed = await File.ReadAllBytesAsync(project.TlPath);
            await File.AppendAllTextAsync(project.TlPath, "\r\n# 人工补充\r\n");
            var conflict = await execution.RollbackAsync(snapshot, applied.Operation, grant, true, default);
            Assert.Equal("conflict", Assert.Single(conflict.Files).State);
            Assert.Contains("人工补充", await File.ReadAllTextAsync(project.TlPath));
            await File.WriteAllBytesAsync(project.TlPath, changed);
            var rollback = await execution.RollbackAsync(snapshot, applied.Operation, grant, true, default);
            Assert.Equal("rolled_back", Assert.Single(rollback.Files).State);
            Assert.Equal(original, await File.ReadAllBytesAsync(project.TlPath));
            execution.RevokeAll();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => execution.ApplyAsync(snapshot, grant, default));
        }
        finally { output.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageMatchesRegisteredTargetsAndRetainsStory(bool zip)
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var output = Directory.CreateTempSubdirectory();
        try
        {
            var dest = Path.Combine(output.FullName, zip ? "job.zip" : "job");
            var registry = Path.Combine(output.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, dest, registry, 1024, false, "en", default);
            Assert.Equal(1, manifest.TargetCount);
            if (zip)
            {
                using var archive = ZipFile.OpenRead(dest);
                Assert.All(manifest.Files.Keys, key => Assert.NotNull(archive.GetEntry(key)));
            }
            else Assert.All(manifest.Files.Keys, key => Assert.True(File.Exists(Path.Combine(dest, key))));
            var targets = AgentContext.Batches(snapshot, 128, true, default).SelectMany(batch => batch.Targets).ToArray();
            Assert.Equal(2, targets.Length);
            Assert.NotEqual(targets[0].Key, targets[1].Key);
            Assert.Equal(targets[0].Original, targets[1].Original);
            Assert.All(targets, target => Assert.NotNull(target.NodeId));
        }
        finally { output.Delete(true); }
    }

    [Fact]
    public async Task ReviewUsesPrivateBaselineAndSubmissionIsIdempotent()
    {
        await using var project = await TestFiles.CreateProjectAsync(Source, Tl);
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var output = Directory.CreateTempSubdirectory();
        try
        {
            var dest = Path.Combine(output.FullName, "package");
            var registry = Path.Combine(output.FullName, "registry");
            var manifest = AgentPackage.Export(snapshot, dest, registry, 6000, false, "en", default);
            var job = new AgentJob(registry, manifest.JobId);
            var batch = AgentContext.Batches(snapshot, 6000, false, default).Single();
            var result = new AgentResult(manifest.JobId, "schinese", batch.Number, batch.Targets.Single().Key, "你好 [name]！", "保留角色称呼");
            var path = Path.Combine(output.FullName, "result.jsonl");
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            void Input(params AgentResult[] entries) => File.WriteAllLines(path, entries.Select(row => JsonSerializer.Serialize(row, options)));
            File.WriteAllText(Path.Combine(dest, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(dest, "permissions.json"), "{\"apply\":true}");
            foreach (var invalid in new[] { result with { JobId = Guid.NewGuid() }, result with { Language = "fr" },
                result with { Key = "unknown" }, result with { Batch = 3 }, result with { Translation = "你好" } })
            {
                Input(invalid);
                Assert.NotEmpty(job.Review(snapshot, path, true, default).Errors);
            }
            Input(result, result);
            Assert.NotEmpty(job.Review(snapshot, path, true, default).Errors);
            Input(result);
            Assert.Empty(job.Review(snapshot, path, true, default).Errors);
            Assert.Empty(new AgentJob(registry, manifest.JobId).Review(snapshot, path, true, default).Errors);
            Assert.Single(job.Revisions(true));
            Assert.Equal("", snapshot.TranslationUnits.First().TranslationText);
            snapshot.TranslationUnits.First().TranslationText = "人工编辑";
            Assert.NotEmpty(job.Review(snapshot, path, true, default).Errors);
            await File.AppendAllTextAsync(Path.Combine(project.Root, "game", "script.rpy"), "\n# 新版本");
            var changed = await TestFiles.AnalyzeAsync(project.Root);
            Assert.Throws<InvalidDataException>(() => job.Review(changed, path, true, default));
        }
        finally { output.Delete(true); }
    }
}
