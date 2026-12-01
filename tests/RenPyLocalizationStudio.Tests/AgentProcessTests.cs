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
        // 任务登记写入隔离目录，测试结束后整体删除，不污染真实用户目录。
        var registryRoot = Path.Combine(trial.FullName, "registry");
        var job = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registryRoot, 6000, false, "en", default);
        var state = new AgentJob(registryRoot, job.JobId);
        var execution = new AgentExecution(state);
        var session = execution.GrantTranslationSession(TimeSpan.FromMinutes(2));
        var original = await File.ReadAllBytesAsync(project.TlPath);
        try
        {
            var target = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets.Single();
            var result = new AgentResult(job.JobId, "schinese", 1, target.Key, "你好！", "进程并发测试");
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Empty(state.Review(snapshot, stream, true, default).Errors);
            var cli = CliPath();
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
                start.Environment["RLS_AGENT_REGISTRY"] = registryRoot;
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
            // 两个独立 CLI 进程同时应用同一批译文：跨进程写锁串行化，第二次读取到已应用内容并复用原操作。
            var writers = await Task.WhenAll(Run("apply", "--execute"), Run("apply", "--execute"));
            Assert.All(writers, writer => Assert.True(writer.Code == 0, writer.Error + writer.Output));
            var operations = execution.Operations();
            Assert.Single(operations);
            var operation = operations[0].ToString();
            Assert.Contains("你好！", await File.ReadAllTextAsync(project.TlPath));
            // 重复应用幂等：返回同一操作编号，不追加历史操作。
            var repeat = await Run("apply", "--execute");
            Assert.True(repeat.Code == 0, repeat.Error);
            Assert.Equal(operation, JsonDocument.Parse(repeat.Output).RootElement.GetProperty("operation").GetString());
            Assert.Single(execution.Operations());
            // 撤权后回滚被拒；重新授权后恢复原始字节。
            execution.RevokeAll();
            Assert.NotEqual(0, (await Run("rollback", operation, "--execute")).Code);
            session = execution.GrantTranslationSession(TimeSpan.FromMinutes(1));
            Assert.Equal(0, (await Run("rollback", operation, "--execute")).Code);
            Assert.Equal(original, await File.ReadAllBytesAsync(project.TlPath));
            // 回滚后条目重新可领取，应用记录保留“已回滚”历史。
            // 回滚不改写为 retry 修订标签，可替代的旧标签接受 retry 或 submitted；关键是应用记录重新可领。
            Assert.Contains(Assert.Single(state.Revisions()).State, new[] { "retry", "submitted" });
            Assert.Contains(state.Applications(), entry => entry.State == AgentApplicationState.Pending);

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
            // 重复应用补丁：幂等，返回原操作，磁盘不变。
            var patchRepeat = await Run("apply-patch", proposalId, "--execute");
            Assert.True(patchRepeat.Code == 0, patchRepeat.Error);
            Assert.Equal(patchOp, JsonDocument.Parse(patchRepeat.Output).RootElement.GetProperty("operation").GetString());
            Assert.Equal(0, (await Run("rollback", patchOp, "--execute")).Code);
            Assert.Equal(patchOriginal, await File.ReadAllBytesAsync(patch));
        }
        finally { trial.Delete(true); }
    }

    [Fact]
    public async Task EditsThatStartWhileCliAppliesAreDetectedByTheDesktop()
    {
        // 模拟 GUI 已持有会话/快照后，CLI 应用了外部写入：桌面绑定任务的写入修订号必须变化。
        await using var project = await TestFiles.CreateProjectAsync("label start:\n    \"Hello!\"\n    return\n",
            "# game/script.rpy:2\ntranslate schinese start_a:\n    # \"Hello!\"\n    \"\"\n");
        var snapshot = await TestFiles.AnalyzeAsync(project.Root);
        var trial = Directory.CreateTempSubdirectory();
        var registryRoot = Path.Combine(trial.FullName, "registry");
        try
        {
            var job = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "job"), registryRoot, 6000, false, "en", default);
            var state = new AgentJob(registryRoot, job.JobId);
            var registry = new RenPyLocalizationStudio.App.Services.AgentJobRegistry(registryRoot);
            // 初始：尚未应用任何外部写入，修订号为 0，文件哈希与分析基线一致。
            var before = state.WriteCheckpoint();
            Assert.Equal(0, before);
            Assert.All(snapshot.TlDocuments, document => Assert.Equal(document.File.Sha256, Hash(document.File.FullPath)));

            var target = AgentContext.Batches(snapshot, 6000, false, default).Single().Targets.Single();
            var result = new AgentResult(job.JobId, "schinese", 1, target.Key, "你好！", "外部进程写入");
            using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
                Assert.Empty(state.Review(snapshot, stream, true, default).Errors);
            var execution = new AgentExecution(state);
            var grant = execution.GrantTranslationSession(TimeSpan.FromMinutes(1));
            await execution.ApplyAsync(snapshot, grant, default);

            var after = registry.Probe(snapshot, state);
            Assert.NotNull(after);
            Assert.True(after.Checkpoint > before);
            Assert.Contains(after.Files, file => snapshot.TlDocuments.Any(document => document.RelativePath == file));
        }
        finally { trial.Delete(true); }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static string CliPath()
    {
        var exeDir = new DirectoryInfo(AppContext.BaseDirectory);
        var repo = exeDir;
        while (repo != null && !File.Exists(Path.Combine(repo.FullName, "RenPyLocalizationStudio.sln"))) repo = repo.Parent;
        Assert.NotNull(repo);
        return Path.Combine(repo.FullName, "src", "RenPyLocalizationStudio.Cli", "bin", exeDir.Parent!.Name,
            "net10.0-windows10.0.26100.0", "rls.dll");
    }
}
