using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

internal static class AgentBenchmark
{
    private sealed class Quiet : IProgress<ToolOperationProgress> { public void Report(ToolOperationProgress value) { } }

    public static async Task<object> RunAsync(int count)
    {
        var trial = Directory.CreateTempSubdirectory("rls-perf-");
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(trial.FullName, "project", "game")).FullName;
            var tl = Directory.CreateDirectory(Path.Combine(game, "tl", "schinese")).FullName;
            for (var offset = 0; offset < count; offset += 250)
            {
                var name = $"chapter{offset:D6}.rpy";
                using var source = File.CreateText(Path.Combine(game, name));
                using var translations = File.CreateText(Path.Combine(tl, name));
                source.WriteLine($"label chapter{offset}:");
                for (var i = offset; i < Math.Min(offset + 250, count); i++)
                {
                    source.WriteLine($"    e \"Line {i} [name]\"");
                    translations.WriteLine($"# game/{name}:{2 + i - offset}\ntranslate schinese d_{i}:\n    # e \"Line {i} [name]\"\n    e \"\"\n");
                }
                source.WriteLine("    return");
            }
            var watch = Stopwatch.StartNew();
            double Lap() { var elapsed = watch.Elapsed.TotalMilliseconds; watch.Restart(); return elapsed; }
            var result = await new ProjectAnalysisService(new FileSystemService()).ExecuteAsync(new(game, "schinese"), new Quiet(), default);
            var snapshot = result.Value ?? throw new InvalidDataException("分析失败");
            var analysisMs = Lap();
            var batches = AgentContext.Batches(snapshot, 6000, false, default).ToArray();
            var contextAndBatchMs = Lap();
            var registry = Path.Combine(trial.FullName, "state");
            var meta = AgentPackage.Export(snapshot, Path.Combine(trial.FullName, "package.zip"), registry, 6000, false, "en", default);
            var exportMs = Lap();
            var job = new AgentJob(registry, meta.JobId);
            var records = batches.SelectMany(b => b.Targets.Select(t => new AgentResult(meta.JobId, meta.Language,
                b.Number, t.Key, "译文 " + t.Original, "基准"))).ToArray();
            if (records.Length != count) throw new InvalidDataException("基准目标数不正确。");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            double validateMs = 0, submitMs = 0;
            foreach (var chunk in records.Chunk(8000))
            {
                var path = Path.Combine(trial.FullName, "result.jsonl");
                File.WriteAllLines(path, chunk.Select(r => JsonSerializer.Serialize(r, json)));
                watch.Restart();
                if (job.Review(snapshot, path, false, default).Errors.Count != 0) throw new InvalidDataException("校验失败");
                validateMs += Lap();
                if (job.Review(snapshot, path, true, default).Errors.Count != 0) throw new InvalidDataException("提交失败");
                submitMs += Lap();
            }
            var execution = new AgentExecution(job);
            var grant = execution.GrantTranslationSession(TimeSpan.FromMinutes(30));
            watch.Restart();
            var applied = await execution.ApplyAsync(snapshot, grant, default);
            if (applied.Files.Count != snapshot.TlDocuments.Count || applied.Files.Any(f => f.State != "applied"))
                throw new InvalidDataException("批量写入失败");
            var applyMs = Lap();
            return new { count, analysisMs, contextAndBatchMs, exportMs, validateMs, submitMs, applyMs,
                peakWorkingSetMiB = Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0 };
        }
        finally { trial.Delete(true); }
    }
}
