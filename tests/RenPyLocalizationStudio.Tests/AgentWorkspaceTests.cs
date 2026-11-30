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
            Assert.Single(Directory.GetFiles(Path.Combine(registry, manifest.JobId.ToString("N"), "submissions")));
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
