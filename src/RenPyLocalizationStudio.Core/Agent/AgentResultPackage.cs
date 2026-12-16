using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>容错导入结果：合法条目数与逐项拒绝原因；不阻塞其他合法成果。</summary>
public sealed record AgentImportOutcome(string Package, int Accepted, int Rejected, IReadOnlyList<string> Errors, string Summary);
public sealed record AgentCompleteImport(AgentImportOutcome Translations, AgentProposalOutcome Proposals);

/// <summary>包中一个待读取的成员（ZIP 成员或文件夹文件）。路径以 '/' 分隔；数据按需打开并就地核验。</summary>
internal sealed record PackageMember(string Path, long Length, Func<CancellationToken, Stream> Open);

/// <summary>一份离线包：清单与只读基线在建包时已校验哈希，结果与提案成员按路径塑形后交调用方分类。</summary>
internal sealed record PackageSource(IReadOnlyList<PackageMember> Results, IReadOnlyList<PackageMember> Proposals, ZipArchive? Archive = null) : IDisposable
{
    public void Dispose() => Archive?.Dispose();
}

public static class AgentResultPackage
{
    private const int MaxEntries = 20000;
    private const long MaxExpandedBytes = 512L * 1024 * 1024;
    private const long MaxResultsBytes = 8L * 1024 * 1024;

    public static async Task<AgentCompleteImport> ImportCompleteAsync(ProjectSnapshot project, AgentJob job, string package, CancellationToken token)
    {
        using var source = Read(package, job, token);
        var translations = ImportTolerant(project, job, package, token, source);
        var proposals = await new AgentProposalImporter(job).ImportAsync(project, package, source, token).ConfigureAwait(false);
        return new(translations, proposals);
    }

    public static AgentReview Import(ProjectSnapshot project, AgentJob job, string package, CancellationToken token)
    {
        // 先合并并验证全部结果，再由同一提交入口登记；ZIP 成员不作为磁盘路径使用。
        var temp = Path.GetTempFileName();
        try
        {
            using (var output = File.Create(temp))
            {
                using var source = Read(package, job, token);
                foreach (var member in source.Results)
                {
                    using var result = member.Open(token);
                    CopyResult(result, output, token);
                }
            }
            return job.Review(project, temp, true, token);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>包中最多保留的单行结果长度（字符），与提交入口一致。</summary>
    private const int MaxLineChars = 128 * 1024;

    /// <summary>
    /// 容错导入：只读成员与清单仍必须与本地任务完全一致；结果逐行校验，
    /// 合法行登记为修订，损坏行或越界行单独报告，不阻塞其他合法成果。
    /// </summary>
    public static AgentImportOutcome ImportTolerant(ProjectSnapshot project, AgentJob job, string package, CancellationToken token)
    {
        using var source = Read(package, job, token);
        return ImportTolerant(project, job, package, token, source);
    }

    private static AgentImportOutcome ImportTolerant(ProjectSnapshot project, AgentJob job, string package, CancellationToken token, PackageSource source)
    {
        var lines = ReadResultLines(source, token);
        var accepted = new List<AgentResult>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nonEmpty = lines.Count(entry => entry.Line.Trim().Length > 0);
        foreach (var (line, number) in lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Trim().Length == 0) continue;
            if (line.Length > MaxLineChars) { errors.Add($"第 {number} 行超长，已跳过。"); continue; }
            AgentResult? result;
            try { result = JsonSerializer.Deserialize<AgentResult>(line.TrimStart('\uFEFF'), AgentPackage.Json); }
            catch (JsonException ex) { errors.Add($"第 {number} 行不是合法结果：{ex.Message}"); continue; }
            if (result is null) { errors.Add($"第 {number} 行无效，已跳过。"); continue; }
            if (!seen.Add($"{result.JobId:N}|{result.Key}|{result.Translation}")) { errors.Add($"第 {number} 行与本包内其他结果重复，已跳过。"); continue; }
            accepted.Add(result);
        }
        var review = accepted.Count == 0
            ? new AgentReview([], [])
            : job.ImportValidRows(project, accepted, token);
        errors.AddRange(review.Errors);
        var ok = review.Changes.Count;
        var rejected = Math.Max(0, nonEmpty - ok);
        var summary = errors.Count == 0 ? $"导入 {ok} 条合法结果。" : $"导入 {ok} 条，逐项拒绝 {rejected} 条。";
        return new AgentImportOutcome(package, ok, rejected, errors, summary);
    }

    private static IReadOnlyList<(string Line, int Number)> ReadResultLines(PackageSource source, CancellationToken token)
    {
        var temp = Path.GetTempFileName();
        try
        {
            using (var output = File.Create(temp))
            {
                foreach (var member in source.Results)
                {
                    using var result = member.Open(token);
                    CopyResult(result, output, token);
                }
            }
            using var reader = new StreamReader(temp, new UTF8Encoding(false, true));
            var lines = new List<(string, int)>();
            var number = 0;
            while (reader.ReadLine() is { } line) lines.Add((line, ++number));
            return lines;
        }
        finally { File.Delete(temp); }
    }

    /// <summary>校验单个离线结果文件（任意位置），用于 GUI 直接选择 JSONL；逐行解析错误在提交入口报告。</summary>
    public static AgentReview ImportResultFile(ProjectSnapshot project, AgentJob job, string file, CancellationToken token)
    {
        var info = new FileInfo(file);
        if (!info.Exists) throw new FileNotFoundException("找不到结果文件。", file);
        if (info.Length > MaxResultsBytes) throw new InvalidDataException("单次导入结果超过 8 MiB。");
        var attributes = info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("结果文件是链接，已拒绝。");
        for (var parent = info.Directory; parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("结果文件路径包含链接，已拒绝。");
        using var stream = File.OpenRead(file);
        return job.Review(project, stream, true, token);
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

    /// <summary>
    /// 统一成员读取入口（ZIP 或文件夹）：清单与只读哈希在此校验，结果与提案成员按路径塑形。
    /// 译文导入与提案登记共用这一入口，包结构、清单与只读内容的可信校验只有这一份实现。
    /// job 为空时只校验清单自身结构（任务登记 inbox），不与本地任务比对。
    /// </summary>
    internal static PackageSource Read(string path, AgentJob? job, CancellationToken token) =>
        Directory.Exists(path) ? ReadDirectory(path, job, token) : ReadArchive(path, job, token);

    /// <summary>读取并校验任务清单：协议版本、任务标识与成员哈希格式，与本地任务比对时各项必须一致。</summary>
    private static AgentManifest ReadManifest(Stream input, long length, AgentJob? job)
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
        if (job is null)
        {
            // 任务包清单只使用相对路径；绝对路径、反斜杠、冒号与 . / .. 段一律拒绝。
            if (manifest is null || manifest.SchemaVersion is < 1 or > AgentPackage.SchemaVersion || manifest.JobId == Guid.Empty ||
                string.IsNullOrWhiteSpace(manifest.ProjectId) || string.IsNullOrWhiteSpace(manifest.Language) || manifest.TargetCount < 0 ||
                manifest.BatchCount < 0 || manifest.Files is null ||
                manifest.Files.Any(pair => pair.Key.Contains('\\') || pair.Key.Contains(':') ||
                    pair.Key.Split('/').Any(segment => segment is "." or ".." or "") || !IsHash(pair.Value)))
                throw new InvalidDataException("任务清单无效。");
            return manifest;
        }
        if (manifest is null || manifest.SchemaVersion != job.Manifest.SchemaVersion || manifest.JobId != job.Manifest.JobId ||
            manifest.ProjectId != job.Manifest.ProjectId || manifest.Language != job.Manifest.Language ||
            manifest.TargetCount != job.Manifest.TargetCount || manifest.BatchCount != job.Manifest.BatchCount ||
            manifest.SourceLanguage != job.Manifest.SourceLanguage || manifest.Revise != job.Manifest.Revise ||
            manifest.Files == null || manifest.Files.Count != job.Manifest.Files.Count ||
            job.Manifest.Files.Any(pair => manifest.Files.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidDataException("任务包与本地任务不匹配。");
        return manifest;
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>流式读取并核对只读成员 SHA-256；实际字节数必须与清单登记的展开长度一致。</summary>
    internal static void CheckPayload(Stream stream, long length, string expected, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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

    private static bool ProposalPath(string name) => AgentProposalPaths.TryClassify(name, out _, out _);

    /// <summary>
    /// 成员路径必须是规范相对路径：'/' 分隔，无空段、'.'、'..'、反斜杠与冒号，且大小写不敏感地唯一。
    /// 任一成员不合格即整体拒绝，避免读取到包外路径或以大小写差异冒充成员。
    /// </summary>
    private static void ValidateNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (name.Length == 0 || name.Contains('\\') || name.Contains(':') || name.Split('/').Any(p => p is "." or ".." or ""))
                throw new InvalidDataException("包包含无效路径。");
            if (!seen.Add(name)) throw new InvalidDataException("包包含重复成员。");
        }
    }

    /// <summary>ZIP 成员头自洽性：长度非负且不超过展开上限，非空成员的压缩长度必须为正，防止伪造长度导致的展开炸弹。</summary>
    private static void CheckZipMember(long compressed, long length)
    {
        if (length < 0 || length > MaxExpandedBytes) throw new InvalidDataException("ZIP 展开大小超限。");
        if (length > 0 && compressed <= 0) throw new InvalidDataException("ZIP 成员头无效。");
    }

    private static PackageSource ReadArchive(string path, AgentJob? job, CancellationToken token)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到任务包文件。", path);
        var input = File.OpenRead(path);
        ZipArchive? archive = null;
        try
        {
            if (input.Length > MaxExpandedBytes) throw new InvalidDataException("ZIP 文件过大。");
            archive = new ZipArchive(input, ZipArchiveMode.Read);
            return ReadArchiveContents(archive, job, token);
        }
        catch
        {
            if (archive is null) input.Dispose();
            else archive.Dispose();
            throw;
        }
    }

    private static PackageSource ReadArchiveContents(ZipArchive archive, AgentJob? job, CancellationToken token)
    {
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("ZIP 成员过多。");
        ValidateNames(archive.Entries.Select(entry => entry.FullName.TrimEnd('/')));
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("ZIP 包含链接。");
            CheckZipMember(entry.CompressedLength, entry.Length);
            if (entry.Length > MaxExpandedBytes - total) throw new InvalidDataException("ZIP 展开大小超限。");
            total += entry.Length;
        }
        var manifestEntry = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("任务包缺少清单。");
        AgentManifest manifest;
        using (var stream = manifestEntry.Open()) manifest = ReadManifest(stream, manifestEntry.Length, job);
        foreach (var name in manifest.Files.Keys.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("任务包缺少已登记成员。");
            CheckZipMember(entry.CompressedLength, entry.Length);
            using (var source = entry.Open()) CheckPayload(source, entry.Length, manifest.Files[name], token);
        }
        // 已登记为只读基线的成员不得同时出现在结果或提案目录中，否则无法区分其可信来源。
        var baseline = manifest.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        PackageMember Member(ZipArchiveEntry entry)
        {
            if (baseline.Contains(entry.FullName)) throw new InvalidDataException($"成员与只读基线同名，无法核验：{entry.FullName}");
            CheckZipMember(entry.CompressedLength, entry.Length);
            return new(entry.FullName, entry.Length, tick =>
            {
                tick.ThrowIfCancellationRequested();
                return entry.Open();
            });
        }
        var results = archive.Entries.Where(entry => ResultPath(entry.FullName))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).Select(Member).ToArray();
        var proposals = archive.Entries.Where(entry => ProposalPath(entry.FullName))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).Select(Member).ToArray();
        return new(results, proposals, archive);
    }

    private static PackageSource ReadDirectory(string path, AgentJob? job, CancellationToken token)
    {
        static void Check(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("任务包路径含链接。");
        }
        var root = SyncPath(path);
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent) Check(dir.FullName);
        // 先完整列出成员再读取：列目录后发现符号链接即拒绝，不跟随链接进入包外。
        var files = new List<(string Name, string Full)>();
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(root));
        while (directories.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = directories.Pop();
            foreach (var child in current.EnumerateDirectories().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                Check(child.FullName);
                directories.Push(child);
            }
            foreach (var file in current.EnumerateFiles().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                Check(file.FullName);
                if (files.Count >= MaxEntries) throw new InvalidDataException("任务包成员过多。");
                files.Add((Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), file.FullName));
            }
        }
        if (files.Count > MaxEntries) throw new InvalidDataException("任务包成员过多。");
        ValidateNames(files.Select(file => file.Name));
        var manifestFile = files.FirstOrDefault(file => file.Name == "manifest.json");
        if (manifestFile.Full is null) throw new InvalidDataException("任务包缺少清单。");
        AgentManifest manifest;
        using (var stream = File.OpenRead(manifestFile.Full)) manifest = ReadManifest(stream, stream.Length, job);
        // 成员名按 Ordinal 精确匹配：Windows 文件系统大小写不敏感，但清单登记的名字才是可信成员。
        var listed = files.ToDictionary(file => file.Name, file => file.Full, StringComparer.Ordinal);
        long total = 0;
        foreach (var (name, expected) in manifest.Files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var member = listed.GetValueOrDefault(name) ?? throw new InvalidDataException("任务包缺少已登记成员。");
            for (var parent = new FileInfo(member).Directory; parent != null && SyncPath(parent.FullName) != root; parent = parent.Parent)
                Check(parent.FullName);
            Check(member);
            using var source = File.OpenRead(member);
            if (source.Length > MaxExpandedBytes - total) throw new InvalidDataException("任务包大小超限。");
            total += source.Length;
            CheckPayload(source, source.Length, expected, token);
        }
        var baseline = manifest.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        PackageMember Member(string name)
        {
            if (baseline.Contains(name)) throw new InvalidDataException($"成员与只读基线同名，无法核验：{name}");
            var full = listed[name];
            var length = new FileInfo(full).Length;
            if (length > MaxExpandedBytes) throw new InvalidDataException("任务包成员超限。");
            return new(name, length, tick =>
            {
                tick.ThrowIfCancellationRequested();
                Check(full);
                for (var parent = new FileInfo(full).Directory; parent is not null; parent = parent.Parent) Check(parent.FullName);
                var fresh = File.OpenRead(full);
                if (fresh.Length != length)
                {
                    fresh.Dispose();
                    throw new InvalidDataException("成员长度在读入时发生变化。");
                }
                return fresh;
            });
        }
        var results = files.Where(file => ResultPath(file.Name)).Select(file => Member(file.Name)).ToArray();
        var proposals = files.Where(file => ProposalPath(file.Name)).Select(file => Member(file.Name)).ToArray();
        return new(results, proposals);
    }

    /// <summary>目录规范化：与 Path.Combine/Parent 的写法对齐（盘符根仍保留分隔符）。</summary>
    private static string SyncPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
