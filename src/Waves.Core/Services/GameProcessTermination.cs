using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace Waves.Core.Services;

/// <summary>仅供用户确认的强制退出操作使用，不参与运行状态检测。</summary>
internal static class GameProcessTermination
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;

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
