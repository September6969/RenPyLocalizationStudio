using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RenPyLocalizationStudio.Core.Services;

/// <summary>
/// 项目写入协调：编辑租约与外部写入共用同一个互斥文件（writer.lock）。
/// 桌面编辑只在持有该锁的瞬间声明“有未保存编辑”，外部写入在拿到同一把锁后才检查租约，
/// 因此不存在“检查通过 → 另一进程开始编辑 → 覆盖”的窗口。锁按项目 game 目录的规范化路径和卷序列号命名。
/// </summary>
public static class ProjectWriteCoordination
{
    private static readonly AsyncLocal<string?> ActiveProject = new();
    private static readonly AsyncLocal<bool> ExternalCommit = new();
    internal static bool IsAgentCommit => ExternalCommit.Value;

    internal static void CheckWritePath(string path)
    {
        for (FileSystemInfo? item = new FileInfo(path); item != null; item = Directory.GetParent(item.FullName))
        {
            if (item.LinkTarget != null || item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Agent 写入路径含链接或重解析点。");
        }
    }

    /// <summary>锁目录：按 game 目录规范化大写路径与卷身份哈希。</summary>
    internal static string DirectoryFor(ProjectRoot project)
    {
        // Agent 锁根目录可经 RLS_AGENT_LOCK_ROOT 覆盖；默认位于用户本地应用数据。
        var baseDirectory = Environment.GetEnvironmentVariable("RLS_AGENT_LOCK_ROOT");
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Path.IsPathRooted(baseDirectory))
            baseDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenPyLocalizationStudio", "Agent", "locks");
        var game = Path.GetFullPath(Path.Combine(project.FullPath, ProjectLayout.GameDirectory(project)));
        game = Path.TrimEndingDirectorySeparator(game);
        var key = TranslationIdentity.Hash(VolumeSerial(game) + "|" + game.ToUpperInvariant());
        return Directory.CreateDirectory(Path.Combine(baseDirectory, key)).FullName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetVolumeInformation(string rootPathName, StringBuilder? volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags, StringBuilder? fileSystemNameBuffer, int fileSystemNameSize);

    /// <summary>读取路径所在卷的序列号，区分复用同一盘符的不同卷。</summary>
    private static string VolumeSerial(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path) ?? string.Empty;
            if (root.Length > 0 && GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0))
                return $"{root.ToUpperInvariant()}:{serial:X8}";
            return root.ToUpperInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 声明桌面会话存在未保存编辑：写入带 PID 的租约文件后立即释放项目锁，不把写锁持有到编辑结束。
    /// 外部写入拿到写锁后检查租约；进程已退出（PID 不再存活）的残留租约会被清理，因此异常退出可恢复。
    /// </summary>
    public static IDisposable MarkEditing(ProjectRoot project) => MarkEditing(DirectoryFor(project), Environment.ProcessId);

    /// <summary>测试与进程模拟使用：在指定项目锁目录、以指定 PID 写出租约，验证残留清理与跨进程判定。</summary>
    internal static IDisposable MarkEditingForTest(ProjectRoot project, int pid) => MarkEditing(DirectoryFor(project), pid);

    public static IDisposable? TryMarkEditing(ProjectRoot project)
    {
        try { return MarkEditing(DirectoryFor(project), Environment.ProcessId, TimeSpan.Zero); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static IDisposable MarkEditing(string directory, int pid, TimeSpan? timeout = null)
    {
        using var writer = OpenWriterLock(directory, timeout ?? TimeSpan.FromMinutes(1), CancellationToken.None);
        var path = Path.Combine(directory, $"editor-{pid}-{Guid.NewGuid():N}.lock");
        File.WriteAllText(path, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (pid == Environment.ProcessId) BeginHeartbeat(directory);
        return new EditLease(path);
    }

    /// <summary>
    /// 编辑租约心跳：会话仍处于编辑状态时周期性更新租约时间戳，
    /// 使外部检查能区分“仍在编辑”与“进程崩溃后残留”。
    /// </summary>
    private static void BeginHeartbeat(string directory)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(2000);
                try
                {
                    var touched = false;
                    foreach (var file in Directory.EnumerateFiles(directory, $"editor-{Environment.ProcessId}-*.lock"))
                    {
                        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); touched = true; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    if (!touched) return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { return; }
            }
        })
        { IsBackground = true, Name = "RLS 编辑租约心跳" };
        thread.Start();
    }

    private sealed class EditLease(string path) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static async Task<T> ExclusiveAsync<T>(ProjectRoot project, bool external, Func<Task<T>> work, CancellationToken token)
    {
        var directory = DirectoryFor(project);
        if (ActiveProject.Value == directory) return await work().ConfigureAwait(false);
        // 锁是进程级独占句柄；在独立线程上同步等待打开，避免 UI 线程上的异步续体与锁所有者互相等待。
        var previousProject = ActiveProject.Value;
        var previousExternal = ExternalCommit.Value;
        return await Task.Factory.StartNew(() =>
        {
            using var writer = OpenExclusiveAsync(directory, token);
            if (external) CheckEditors(project, token);
            ActiveProject.Value = directory;
            ExternalCommit.Value = external;
            try { return work().GetAwaiter().GetResult(); }
            finally { ActiveProject.Value = previousProject; ExternalCommit.Value = previousExternal; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
    }

    public static void CheckEditors(ProjectRoot project) => CheckEditors(project, CancellationToken.None);

    public static void CheckEditors(ProjectRoot project, CancellationToken token)
    {
        var directory = DirectoryFor(project);
        if (!HasLiveEditors(directory, token)) return;
        throw new IOException("桌面会话有未保存的编辑，请保存或撤销后再应用。");
    }

    /// <summary>判断是否存在仍存活的编辑租约；失效残留（进程已退出）会被删除，不阻塞写入。</summary>
    internal static bool HasLiveEditors(string directory, CancellationToken token)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "editor-*.lock"))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(path);
            var parts = name.Split('-');
            if (parts.Length < 2 || !int.TryParse(parts[1], out var pid))
            {
                // 无法识别所有者的租约视为活跃，宁可不写也不覆盖未保存编辑。
                return true;
            }
            if (pid == Environment.ProcessId) return true;
            if (IsAlive(pid)) return true;
            // 进程已不存活：只在租约文件超过心跳宽限后清理，避免 PID 复用前的瞬时误判。
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(5)) return true;
                File.Delete(path);
            }
            catch (FileNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>探测性读取项目锁（测试与诊断使用）：返回当前能否立即获得写锁。</summary>
    public static bool IsWriterLockFree(ProjectRoot project)
    {
        try
        {
            using var handle = new FileStream(Path.Combine(DirectoryFor(project), "writer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return true;
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return false; }
    }

    private sealed class WriterLock(FileStream handle) : IDisposable
    {
        public void Dispose() => handle.Dispose();
    }

    private static WriterLock OpenExclusiveAsync(string directory, CancellationToken token)
    {
        // 以“能否打开”作为竞态判据：只对短暂的共享冲突重试，超时按条件而不是固定次数。
        var path = Path.Combine(directory, "writer.lock");
        var delay = TimeSpan.FromMilliseconds(10);
        var deadline = Stopwatch.StartNew();
        var limit = TimeSpan.FromMinutes(2);
        var retry = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new WriterLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None)); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && deadline.Elapsed < limit)
            {
                token.WaitHandle.WaitOne(delay);
                if (++retry % 8 == 7) delay = TimeSpan.FromMilliseconds(Math.Min(250, delay.TotalMilliseconds * 2));
            }
        }
    }

    private static FileStream OpenWriterLock(string directory, TimeSpan timeout, CancellationToken token)
    {
        // 声明编辑时短暂持有写锁；正常情况下立即成功，超时说明外部写入长时间占用。
        var path = Path.Combine(directory, "writer.lock");
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && deadline.Elapsed < timeout)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>项目锁目录（测试与诊断使用）。</summary>
    internal static string LockDirectory(ProjectRoot project) => DirectoryFor(project);

    /// <summary>锁身份指纹：机器名与 PID，用于日志中区分不同进程的同类操作。</summary>
    internal static string LockIdentity() => $"{Environment.MachineName}/{Environment.ProcessId}";
}
