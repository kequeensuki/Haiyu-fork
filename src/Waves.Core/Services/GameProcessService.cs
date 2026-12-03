using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Waves.Core.Models.Options;

namespace Waves.Core.Services;

internal readonly record struct GameProcessState(bool IsRunning, DateTime? StartTime, bool IsAvailable = true);

/// <summary>
/// 按安装目录中的完整路径识别和终止游戏进程，不将第三方启动器或其他目录的同名程序视为游戏。
/// </summary>
internal static class GameProcessService
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    internal static string[] GetExecutablePaths(string gameFolder, GameType gameType)
    {
        if (string.IsNullOrWhiteSpace(gameFolder) || !Path.IsPathFullyQualified(gameFolder))
            throw new ArgumentException("游戏安装目录无效", nameof(gameFolder));

        var executables = gameType switch
        {
            GameType.Waves => StartGameOption.GetWavesExes,
            GameType.Punish => StartGameOption.GetPunishExes,
            _ => throw new ArgumentOutOfRangeException(nameof(gameType)),
        };
        return executables.Select(exe => Path.GetFullPath(Path.Combine(gameFolder, exe))).ToArray();
    }

    internal static GameProcessState GetState(IReadOnlyCollection<string> executablePaths)
    {
        if (!TryGetGameProcessSnapshot(executablePaths, out var processes))
            return new(false, null, false);
        DateTime? earliestStartTime = null;
        foreach (var process in processes)
        {
            if (process.StartTimeUtc is { } startTime
                && (!earliestStartTime.HasValue || startTime < earliestStartTime.Value))
                earliestStartTime = startTime;
        }
        return new(processes.Length > 0, earliestStartTime);
    }

    internal static bool IsGameRunning(IReadOnlyCollection<string> executablePaths)
    {
        if (!TryGetGameProcessSnapshot(executablePaths, out var processes))
            throw new InvalidOperationException("无法查询游戏进程状态");
        return processes.Length > 0;
    }

    private static bool TryGetGameProcessSnapshot(IReadOnlyCollection<string> executablePaths,
        out ProcessScan.ProcessSnapshot[] processes)
    {
        processes = [];
        if (executablePaths.Count == 0)
            return true;
        var targets = executablePaths as string[] ?? executablePaths.ToArray();
        var paths = new string[targets.Length];
        var pathCount = 0;
        foreach (var target in targets)
        {
            if (ProcessScan.TryGetNativePath(target) is { } path)
                paths[pathCount++] = path;
        }
        if (pathCount == 0 || !ProcessScan.TryGetProcessSnapshot(out var snapshot, targets))
            return false;
        var count = 0;
        foreach (var process in snapshot)
        {
            // 直接比较原生路径 span，不为每个候选进程复制完整路径字符串。
            if (ProcessScan.ProcessImagePathMatches(process.Id, paths.AsSpan(0, pathCount)))
                snapshot[count++] = process;
        }
        if (count == 0)
            return true;
        if (count != snapshot.Length)
            Array.Resize(ref snapshot, count);
        processes = snapshot;
        return true;
    }

    internal static async Task<bool> StopAsync(IReadOnlyCollection<string> executablePaths,
        IGameProcessElevationService? elevationService = null)
    {
        if (!TryGetGameProcessSnapshot(executablePaths, out var processes))
            throw new InvalidOperationException("无法查询游戏进程状态");
        if (processes.Length == 0)
            return false;

        var nativePaths = executablePaths.Select(path => ProcessScan.TryGetNativePath(path)
            ?? throw new InvalidOperationException("无法解析游戏进程路径")).ToArray();
        var requiresElevation = false;
        foreach (var process in processes)
        {
            try
            {
                // 只有明确强制退出时才申请终止/有限查询权限；被动检测仍不打开进程句柄。
                TryTerminate(process.Id, nativePaths);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                requiresElevation = true;
            }
        }

        // 被拒绝的进程可能已自行退出，重新检查后再请求高权限宿主。
        if (requiresElevation && IsGameRunning(executablePaths))
        {
            if (elevationService is null)
                throw new Win32Exception(5);
            await elevationService.StopAsync(executablePaths);
        }

        // 终止请求返回后，等待系统快照中的游戏进程完成清理。
        if (!await WaitForExitAsync(executablePaths, TimeSpan.FromSeconds(10)))
            throw new InvalidOperationException("游戏进程仍在运行");
        return true;
    }

    internal static async Task<bool> WaitForExitAsync(IReadOnlyCollection<string> executablePaths, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (!IsGameRunning(executablePaths))
                return true;
            var remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return false;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>仅供用户确认的强制退出操作使用，不参与运行状态检测。</summary>
    internal static bool TryTerminate(uint processId, IReadOnlyCollection<string> nativePaths)
    {
        using var handle = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 87) // 枚举后进程已退出。
                return false;
            throw new Win32Exception(error);
        }

        // 使用同一个句柄复核完整路径并终止，避免 PID 在快照后复用而误杀其他程序。
        var path = GetImagePath(handle);
        if (!nativePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            return false;
        if (!TerminateProcess(handle, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return true;
    }

    private static string GetImagePath(SafeProcessHandle handle)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = buffer.Length;
            if (QueryFullProcessImageName(handle, 1, buffer, ref length))
                return new string(buffer, 0, length);
            var error = Marshal.GetLastWin32Error();
            if (error != 122 || buffer.Length == 32768)
                throw new Win32Exception(error);
            buffer = new char[Math.Min(buffer.Length * 2, 32768)];
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] imagePath, ref int size);
}
