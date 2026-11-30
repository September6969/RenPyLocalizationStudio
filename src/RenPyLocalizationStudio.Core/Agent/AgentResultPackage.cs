using System.IO.Compression;
using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

public static class AgentResultPackage
{
    private const int MaxEntries = 20000;
    private const long MaxExpandedBytes = 512L * 1024 * 1024;
    private const long MaxResultsBytes = 8L * 1024 * 1024;

    public static AgentReview Import(ProjectSnapshot project, AgentJob job, string package, CancellationToken token)
    {
        // 先合并并验证全部结果，再由同一提交入口登记；ZIP 成员不作为磁盘路径使用。
        var temp = Path.GetTempFileName();
        try
        {
            using (var output = File.Create(temp))
            {
                if (Directory.Exists(package)) ReadDirectory(package, job, output, token);
                else ReadArchive(package, job, output, token);
            }
            return job.Review(project, temp, true, token);
        }
        finally { File.Delete(temp); }
    }

    private static void CopyResult(Stream input, Stream output, CancellationToken token)
    {
        var buffer = new byte[65536];
        int count;
        var last = -1;
        while ((count = input.Read(buffer)) > 0)
        {
            last = buffer[count - 1];
            token.ThrowIfCancellationRequested();
            if (output.Position + count + 1 > MaxResultsBytes) throw new InvalidDataException("单次导入结果超过 8 MiB。");
            output.Write(buffer, 0, count);
        }
        if (last >= 0 && last != '\n') output.WriteByte((byte)'\n');
    }

    private static void CheckManifest(Stream input, long length, AgentJob job)
    {
        if (length > 8 * 1024 * 1024) throw new InvalidDataException("任务清单超限。");
        using var bounded = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            if (bounded.Length + count > length) throw new InvalidDataException("清单长度异常。");
            bounded.Write(buffer, 0, count);
        }
        bounded.Position = 0;
        var manifest = JsonSerializer.Deserialize<AgentManifest>(bounded, AgentPackage.Json);
        if (manifest is null || manifest.SchemaVersion != job.Manifest.SchemaVersion || manifest.JobId != job.Manifest.JobId ||
            manifest.ProjectId != job.Manifest.ProjectId || manifest.Language != job.Manifest.Language ||
            manifest.TargetCount != job.Manifest.TargetCount || manifest.BatchCount != job.Manifest.BatchCount ||
            manifest.SourceLanguage != job.Manifest.SourceLanguage || manifest.Revise != job.Manifest.Revise ||
            manifest.Files == null || manifest.Files.Count != job.Manifest.Files.Count ||
            job.Manifest.Files.Any(pair => manifest.Files.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidDataException("任务包与本地任务不匹配。");
    }

    private static void CheckPayload(Stream stream, long length, string expected, CancellationToken token)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                total += read;
                if (total > length) throw new InvalidDataException("成员实际长度超限。");
                hash.AppendData(buffer, 0, read);
            }
            if (total != length || Convert.ToHexString(hash.GetHashAndReset()) != expected)
                throw new InvalidDataException("任务包只读内容与本地基线不一致。");
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool ResultPath(string name) =>
        name.StartsWith("translation/results/", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.Ordinal) &&
        !name["translation/results/".Length..].Contains('/');

    private static void ReadArchive(string path, AgentJob job, Stream output, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        if (input.Length > MaxExpandedBytes) throw new InvalidDataException("ZIP 文件过大。");
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("ZIP 成员过多。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.TrimEnd('/');
            if (name.Length == 0 || name.Contains('\\') || name.Contains(':') || name.Split('/').Any(p => p is "." or ".." or "") ||
                !names.Add(name) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("ZIP 包含无效路径、重复成员或链接。");
            if (entry.Length < 0 || entry.Length > MaxExpandedBytes - total) throw new InvalidDataException("ZIP 展开大小超限。");
            total += entry.Length;
        }
        var manifest = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("任务包缺少清单。");
        using (var stream = manifest.Open()) CheckManifest(stream, manifest.Length, job);
        foreach (var (name, expected) in job.Manifest.Files)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("任务包缺少已登记成员。");
            using var source = entry.Open();
            CheckPayload(source, entry.Length, expected, token);
        }
        foreach (var entry in archive.Entries.Where(e => ResultPath(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            using var result = entry.Open();
            CopyResult(result, output, token);
        }
    }

    private static void ReadDirectory(string path, AgentJob job, Stream output, CancellationToken token)
    {
        static void Check(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("任务包路径含链接。");
        }
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) Check(dir.FullName);
        var manifest = Path.Combine(path, "manifest.json");
        Check(manifest);
        using (var stream = File.OpenRead(manifest)) CheckManifest(stream, stream.Length, job);
        long total = 0;
        foreach (var (name, expected) in job.Manifest.Files)
        {
            var member = Path.Combine(path, name);
            for (var parent = new FileInfo(member).Directory; parent != null && parent.FullName != Path.GetFullPath(path); parent = parent.Parent)
                Check(parent.FullName);
            Check(member);
            using var source = File.OpenRead(member);
            if (source.Length > MaxExpandedBytes - total) throw new InvalidDataException("任务包大小超限。");
            total += source.Length;
            CheckPayload(source, source.Length, expected, token);
        }
        var translations = Path.Combine(path, "translation");
        var directory = Path.Combine(translations, "results");
        Check(translations);
        Check(directory);
        var paths = Directory.EnumerateFiles(directory, "*.jsonl").Take(MaxEntries + 1).ToArray();
        if (paths.Length > MaxEntries) throw new InvalidDataException("任务包结果文件过多。");
        foreach (var file in paths.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            Check(file);
            using var stream = File.OpenRead(file);
            CopyResult(stream, output, token);
        }
    }
}
