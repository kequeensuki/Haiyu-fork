using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ABI.Models;
using ABIRuntime.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace Haiyu.ABI.Services;

/// <summary>UAC 完成后重新枚举并按完整路径终止游戏，不接受缓存 PID。</summary>
public sealed class GameProcessStopService
    : IPrivilegedService<GameProcessStopRequest, GameProcessStopProgress, RunResult>
{
    private static readonly HashSet<string> ExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Wuthering Waves.exe", "Client-Win64-Shipping.exe", "PGR.exe",
    };

    public PrivilegedServiceContract<GameProcessStopRequest, GameProcessStopProgress, RunResult> Contract =>
        ABIRuntime.Contract.GameProcessStopContract;

    public ValueTask<RunResult> ExecuteAsync(GameProcessStopRequest request,
        IProgress<GameProcessStopProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ExecutablePaths);
        ArgumentNullException.ThrowIfNull(progress);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ExecutablePaths.Length is < 1 or > 2
            || request.ExecutablePaths.Any(path => string.IsNullOrWhiteSpace(path)
                || !Path.IsPathFullyQualified(path)
                || !ExecutableNames.Contains(Path.GetFileName(path))))
            throw new ArgumentException("游戏进程路径无效", nameof(request));

        var paths = request.ExecutablePaths.Select(Path.GetFullPath).ToArray();
        var nativePaths = paths.Select(GetNativePath).ToArray();
        var names = paths.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase);
        var completed = 0;
        foreach (var name in names)
        {
            // 只在明确强制退出的高权限重试中枚举，运行检测不依赖此服务。
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        // 原生快照克隆没有执行线程，不属于运行中的游戏。
                        if (process.Threads.Count == 0
                            || !MatchesNativePath((uint)process.Id, nativePaths))
                            continue;
                        if (TryTerminate((uint)process.Id, nativePaths))
                            progress.Report(new GameProcessStopProgress(++completed));
                    }
                    catch (Win32Exception) when (process.HasExited)
                    {
                        // 枚举后自行退出，无需再处理。
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }
        return ValueTask.FromResult(RunResult.Success);
    }

    // 对照本地 System Informer 的 SYSTEM_PROCESS_ID_INFORMATION（信息类 88）。
    // 先无句柄筛选路径，避免为其他安装目录的同名进程申请终止权限。
    private static bool MatchesNativePath(uint processId, string[] nativePaths)
    {
        var capacity = 512;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(capacity * sizeof(char));
            try
            {
                var information = new ProcessIdInformation
                {
                    ProcessId = (IntPtr)processId,
                    ImageName = new NativeUnicodeString
                    {
                        MaximumLength = checked((ushort)(capacity * sizeof(char))),
                        Buffer = buffer,
                    },
                };
                var status = NtQuerySystemInformation(88, ref information,
                    (uint)Marshal.SizeOf<ProcessIdInformation>(), out _);
                if (status is unchecked((int)0xC0000004) or unchecked((int)0xC0000023))
                {
                    if (capacity == 32767)
                        return false;
                    capacity = Math.Min(32767, Math.Max(capacity * 2,
                        (information.ImageName.MaximumLength + 1) / sizeof(char)));
                    continue;
                }
                if (status < 0 || information.ImageName.Buffer != buffer
                    || information.ImageName.Length == 0
                    || (information.ImageName.Length & 1) != 0
                    || information.ImageName.Length > capacity * sizeof(char))
                    return false;
                var path = Marshal.PtrToStringUni(buffer, information.ImageName.Length / sizeof(char));
                return path is not null && nativePaths.Contains(path, StringComparer.OrdinalIgnoreCase);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static bool TryTerminate(uint processId, string[] nativePaths)
    {
        const uint processTerminate = 0x0001;
        const uint processQueryLimitedInformation = 0x1000;
        using var handle = OpenProcess(processTerminate | processQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 87)
                return false;
            throw new Win32Exception(error);
        }

        var buffer = new char[512];
        while (true)
        {
            var length = buffer.Length;
            if (QueryFullProcessImageName(handle, 1, buffer, ref length))
            {
                if (!nativePaths.Contains(new string(buffer, 0, length), StringComparer.OrdinalIgnoreCase))
                    return false;
                if (!TerminateProcess(handle, 1))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return true;
            }
            var error = Marshal.GetLastWin32Error();
            if (error != 122 || buffer.Length == 32768)
                throw new Win32Exception(error);
            buffer = new char[Math.Min(buffer.Length * 2, 32768)];
        }
    }

    private static string GetNativePath(string path)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)
                || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path[4..];
            if (path.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path[4..];
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\Device\Mup" + path[1..];
            if (path.Length < 3 || path[1] != ':')
                throw new ArgumentException("游戏进程路径无效", nameof(path));
            var buffer = new char[32768];
            if (QueryDosDevice(path[..2], buffer, buffer.Length) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var end = Array.IndexOf(buffer, '\0');
            if (end <= 0)
                throw new InvalidOperationException("无法解析游戏进程路径");
            var native = new string(buffer, 0, end) + path[2..];
            if (!native.StartsWith(@"\??\", StringComparison.Ordinal))
                return native;
            path = native[4..]; // SUBST 盘符继续解析，限制循环次数。
        }
        throw new InvalidOperationException("无法解析游戏进程路径");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIdInformation
    {
        public IntPtr ProcessId;
        public NativeUnicodeString ImageName;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass,
        ref ProcessIdInformation information, uint length, out uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] imagePath, ref int size);

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, [Out] char[] targetPath, int maximumLength);
}
