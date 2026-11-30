using System.Text;
using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentChange(string Key, string Original, string Before, string After, string Reason, string Evidence);
public sealed record AgentReview(IReadOnlyList<AgentChange> Changes, IReadOnlyList<string> Errors);

public sealed class AgentJob
{
    public static string DefaultRegistry => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RenPyLocalizationStudio", "Agent", "jobs");
    private readonly string _directory;
    public AgentManifest Manifest { get; }

    public AgentJob(string registry, Guid job)
    {
        _directory = Path.Combine(registry, job.ToString("N"));
        Manifest = JsonSerializer.Deserialize<AgentManifest>(File.ReadAllText(Path.Combine(_directory, "manifest.json")), AgentPackage.Json)
            ?? throw new InvalidDataException("任务登记损坏。");
        if (Manifest.JobId != job || Manifest.SchemaVersion != 1) throw new InvalidDataException("任务协议或标识不匹配。");
    }

    private Dictionary<string, AgentPackage.TrustedTarget> LoadTargets() =>
        File.ReadLines(Path.Combine(_directory, "targets.jsonl")).Select(line =>
            JsonSerializer.Deserialize<AgentPackage.TrustedTarget>(line, AgentPackage.Json) ?? throw new InvalidDataException("任务基线损坏。"))
            .ToDictionary(entry => entry.Target.Key, StringComparer.Ordinal);

    public AgentReview Review(ProjectSnapshot snapshot, string resultPath, bool submit, CancellationToken token)
    {
        if (AgentPackage.ProjectId(snapshot) != Manifest.ProjectId || snapshot.Language != Manifest.Language)
            throw new InvalidDataException("项目或目标语言不匹配。");
        var sources = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(_directory, "sources.json")), AgentPackage.Json)
            ?? throw new InvalidDataException("任务源码基线损坏。");
        if (sources.Count != snapshot.Sources.Count || snapshot.Sources.Any(source => sources.GetValueOrDefault(source.RelativePath) != source.File.Sha256))
            throw new InvalidDataException("任务创建后项目源码已变化，请重新导出任务。");
        var targets = LoadTargets();
        var current = TranslationReadSnapshot.Capture(snapshot).ToLookup(TranslationIdentity.Key, StringComparer.Ordinal);
        var changes = new List<AgentChange>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accepted = new List<AgentResult>();
        using var stream = new FileStream(resultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("单次提交上限为 8 MiB，请分批提交。");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false);
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            token.ThrowIfCancellationRequested();
            if (lineNumber > 100_000 || line.Length > 128 * 1024) throw new InvalidDataException("结果行数或单行长度超限。");
            var result = JsonSerializer.Deserialize<AgentResult>(line.TrimStart('\uFEFF'), AgentPackage.Json)
                ?? throw new InvalidDataException($"第 {lineNumber} 行无效。");
            if (result.JobId != Manifest.JobId || result.Language != Manifest.Language || string.IsNullOrWhiteSpace(result.Key) ||
                !targets.TryGetValue(result.Key, out var entry) || result.Batch != entry.Batch || !seen.Add(result.Key))
            {
                errors.Add($"第 {lineNumber} 行的任务、语言、批次或条目标识无效或重复。");
                continue;
            }
            var rows = current[result.Key].Take(2).ToArray();
            if (rows.Length != 1 || !rows[0].Writable || rows[0].Conflict || rows[0].Raw ||
                rows[0].Original != entry.Target.Original || rows[0].Translation != entry.Target.Baseline ||
                string.IsNullOrWhiteSpace(result.Translation) || string.IsNullOrWhiteSpace(result.Reason))
            {
                errors.Add($"{result.Key}：条目基线已变化、不可编辑或缺少译文与理由。");
                continue;
            }
            var proposal = TranslationEditPlanner.Proposal(rows[0], result.Translation, result.Reason);
            if (!proposal.CanApply)
            {
                errors.Add($"{result.Key}：{proposal.SkipReason}");
                continue;
            }
            changes.Add(new(result.Key, entry.Target.Original, entry.Target.Baseline, result.Translation, result.Reason, entry.Target.Location));
            accepted.Add(result);
        }
        if (lineNumber == 0) errors.Add("提交文件为空。");
        if (submit && errors.Count == 0)
        {
            var directory = Directory.CreateDirectory(Path.Combine(_directory, "submissions"));
            var payload = JsonSerializer.Serialize(accepted, AgentPackage.Json);
            var path = Path.Combine(directory.FullName, TranslationIdentity.Hash(payload) + ".json");
            if (!File.Exists(path))
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, payload);
                    token.ThrowIfCancellationRequested();
                    try { File.Move(temporary, path); }
                    catch (IOException) when (File.Exists(path)) { }
                }
                finally { File.Delete(temporary); }
            }
        }
        return new(changes, errors);
    }

    public object Status(bool nextOnly)
    {
        var completed = new HashSet<string>(StringComparer.Ordinal);
        var directory = Path.Combine(_directory, "submissions");
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
                foreach (var result in JsonSerializer.Deserialize<AgentResult[]>(File.ReadAllText(path), AgentPackage.Json)!)
                    completed.Add(result.Key);
        var pending = LoadTargets().Values.Where(entry => !completed.Contains(entry.Target.Key)).OrderBy(entry => entry.Batch);
        var next = pending.FirstOrDefault()?.Batch;
        return nextOnly ? new { Manifest.JobId, batch = next, targets = pending.TakeWhile(entry => entry.Batch == next).Select(entry => entry.Target) }
            : new { Manifest.JobId, Manifest.TargetCount, submitted = completed.Count, remaining = Manifest.TargetCount - completed.Count, next };
    }
}
