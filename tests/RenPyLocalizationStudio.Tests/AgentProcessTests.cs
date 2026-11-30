using System.Diagnostics;
using System.Text.Json;
using RenPyLocalizationStudio.Core.Agent;

namespace RenPyLocalizationStudio.Tests;

public sealed class AgentProcessTests
{
    [Fact]
    public async Task IndependentCliWritersSerializeAndRevokedSessionCannotRollback()
    {
        await using var project = await TestFiles.CreateProjectAsync("label start:\n    \"Hello!\"\n    return\n",
            "# game/script.rpy:2\ntranslate schinese start_a:\n    # \"Hello!\"\n    \"\"\n");
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        var job = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), AgentJob.DefaultRegistry, 6000, false, "en", default);
        var state = new AgentJob(AgentJob.DefaultRegistry, job.JobId);
        var execution = new AgentExecution(state);
        var session = execution.GrantTranslationSession(TimeSpan.FromMinutes(2));
        var registry = Path.Combine(AgentJob.DefaultRegistry, job.JobId.ToString("N"));
        var original = await File.ReadAllBytesAsync(project.TlPath);
        try
        {
            var target = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets.Single();
            var result = new AgentResult(job.JobId, "schinese", 1, target.Key, "你好！", "进程并发测试");
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Empty(state.Review(snapshot, stream, true, default).Errors);
            var exeDir = new DirectoryInfo(AppContext.BaseDirectory);
            var repo = exeDir;
            while (repo != null && !File.Exists(Path.Combine(repo.FullName, "RenPyLocalizationStudio.sln"))) repo = repo.Parent;
            var cli = Path.Combine(repo!.FullName, "src", "RenPyLocalizationStudio.Cli", "bin", exeDir.Parent!.Name,
                "net10.0-windows10.0.26100.0", "rls.dll");
            async Task<(int Code, string Output, string Error)> Run(string action, params string[] tail)
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.Environment["RLS_AGENT_SESSION"] = session;
                var group = action is "propose" or "apply-patch" ? "patch" : "changes";
                var command = action == "apply-patch" ? "apply" : action;
                foreach (var arg in new[] { cli, group, command, project.Root, "schinese", job.JobId.ToString() }.Concat(tail))
                    start.ArgumentList.Add(arg);
                using var child = Process.Start(start)!;
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
                finally { if (!child.HasExited) child.Kill(true); }
                return (child.ExitCode, await output, await error);
            }
            var writers = await Task.WhenAll(Run("apply", "--execute"), Run("apply", "--execute"));
            Assert.All(writers, writer => Assert.True(writer.Code == 0, writer.Error + writer.Output));
            var operation = Assert.Single(execution.Operations()).ToString();
            Assert.Contains("你好！", await File.ReadAllTextAsync(project.TlPath));
            execution.RevokeAll();
            Assert.NotEqual(0, (await Run("rollback", operation, "--execute")).Code);
            session = execution.GrantTranslationSession(TimeSpan.FromMinutes(1));
            Assert.Equal(0, (await Run("rollback", operation, "--execute")).Code);
            Assert.Equal(original, await File.ReadAllBytesAsync(project.TlPath));

            var patch = Path.Combine(Path.GetDirectoryName(project.TlPath)!, "zzz.rpy");
            const string userContent = "# 保留这段用户注释\r\n\r\n";
            await File.WriteAllTextAsync(patch, userContent, new System.Text.UTF8Encoding(true));
            var patchOriginal = await File.ReadAllBytesAsync(patch);
            execution.SetMode(AgentMode.Autonomous);
            session = execution.GrantSession(TimeSpan.FromMinutes(2), AgentWriteScope.StandardPatch);
            var request = Path.Combine(trial.FullName, "patch.json");
            await File.WriteAllTextAsync(request, """{"kind":"defaultLanguage","reason":"验证受管模块落盘"}""");
            var proposed = await Run("propose", request);
            Assert.True(proposed.Code == 0, proposed.Error);
            using var proposal = JsonDocument.Parse(proposed.Output);
            var proposalId = proposal.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(0, (await Run("apply-patch", proposalId)).Code);
            Assert.Equal(patchOriginal, await File.ReadAllBytesAsync(patch));
            var patchResult = await Run("apply-patch", proposalId, "--execute");
            Assert.True(patchResult.Code == 0, patchResult.Error);
            Assert.StartsWith(userContent, await File.ReadAllTextAsync(patch));
            Assert.Contains("RLS-ZZZ-BEGIN DEFAULTLANGUAGE", await File.ReadAllTextAsync(patch));
            using var patchReport = JsonDocument.Parse(patchResult.Output);
            var patchOp = patchReport.RootElement.GetProperty("operation").GetString()!;
            Assert.Equal(0, (await Run("rollback", patchOp, "--execute")).Code);
            Assert.Equal(patchOriginal, await File.ReadAllBytesAsync(patch));
        }
        finally
        {
            trial.Delete(true);
            Directory.Delete(registry, true);
        }
    }
}
