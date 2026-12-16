using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;

namespace RenPyLocalizationStudio.App.Services;

/// <summary>
/// 桌面与 Agent 共用的任务登记目录。除 Core 的默认位置外，允许通过 RLS_AGENT_REGISTRY 指向便携或测试目录；
/// 桌面保存译文后据此把逐文件结果对账到本任务的应用记录。
/// </summary>
public sealed class AgentJobRegistry
{
    public static AgentJobRegistry Default { get; } = new(AgentJob.DefaultRegistry);

    public AgentJobRegistry(string directory) => Directory = Path.GetFullPath(directory);

    public string Directory { get; }

    /// <summary>列出与当前项目、语言匹配的任务登记，按导出时间从旧到新。</summary>
    public IReadOnlyList<AgentJob> Jobs(ProjectSnapshot snapshot)
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        var project = AgentPackage.ProjectId(snapshot);
        var jobs = new List<(DateTime Time, AgentJob Job)>();
        foreach (var path in System.IO.Directory.EnumerateDirectories(Directory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id)) continue;
            if (!File.Exists(Path.Combine(path, "manifest.json"))) continue;
            try
            {
                var job = new AgentJob(Directory, id);
                if (job.Manifest.ProjectId == project && job.Manifest.Language == snapshot.Language)
                    jobs.Add((File.GetLastWriteTimeUtc(Path.Combine(path, "manifest.json")), job));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        return jobs.OrderBy(item => item.Time).Select(item => item.Job).ToArray();
    }

    /// <summary>按任务号查找；不存在或不属于当前快照时返回 null（不抛异常，供 UI 路由）。</summary>
    public AgentJob? Find(ProjectSnapshot snapshot, string? jobId)
    {
        if (!Guid.TryParse(jobId, out var id)) return null;
        var path = Path.Combine(Directory, id.ToString("N"));
        if (!File.Exists(Path.Combine(path, "manifest.json"))) return null;
        try
        {
            var job = new AgentJob(Directory, id);
            return job.Manifest.ProjectId == AgentPackage.ProjectId(snapshot) && job.Manifest.Language == snapshot.Language ? job : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return null; }
    }

    /// <summary>项目切换或对话框选择后读取任务；失败返回 null 并把原因写入状态消息。</summary>
    public AgentJob? Resolve(ProjectSnapshot snapshot, string? jobId, out string message)
    {
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        var job = Find(snapshot, jobId.Trim());
        if (job is null) message = "任务号无效、任务不存在或不属于当前项目与语言。";
        return job;
    }

    /// <summary>
    /// 桌面外部写入检测：比较 task 的写入修订号与 TL 文件哈希。
    /// 只读取磁盘，不获取项目写锁，避免与外部写入互相等待；比较结果过期时由保存时的哈希校验兜底。
    /// </summary>
    public AgentExternalChange? Probe(ProjectSnapshot snapshot, AgentJob job)
    {
        try
        {
            var checkpoint = job.WriteCheckpoint();
            var changed = snapshot.TlDocuments.Where(document => HasChanged(document)).ToArray();
            return changed.Length == 0 ? null : new(checkpoint, changed.Select(document => document.RelativePath).ToArray(), DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    /// <summary>普通项目（无 Agent 任务）的外部写入检测，沿用分析时的文件哈希。</summary>
    public IReadOnlyList<string> Probe(ProjectSnapshot snapshot) =>
        snapshot.TlDocuments.Where(document => HasChanged(document)).Select(document => document.RelativePath).ToArray();

    private static bool HasChanged(TlDocument document) =>
        Hash(document.File.FullPath) != (string.IsNullOrEmpty(document.BaselineSha256) ? document.File.Sha256 : document.BaselineSha256);

    private static string? Hash(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>一次外部写入探测结果；Checkpoint 为本任务写入修订号，Files 为内容与基线不一致的文件。</summary>
public sealed record AgentExternalChange(long Checkpoint, IReadOnlyList<string> Files, DateTime ObservedAt);
