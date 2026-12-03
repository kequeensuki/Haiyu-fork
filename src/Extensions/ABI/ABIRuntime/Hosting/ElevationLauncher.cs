using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ABIRuntime.Runtime;

internal static class ElevationLauncher
{
    internal static int Start(string pipeName, string secret, string coreDllPath)
    {
        string rundll32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "rundll32.exe");
        string coreDll = Path.IsPathFullyQualified(coreDllPath)
            ? Path.GetFullPath(coreDllPath)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, coreDllPath));

        if (!File.Exists(rundll32))
            throw new FileNotFoundException("找不到 rundll32.exe。", rundll32);
        if (!File.Exists(coreDll))
            throw new FileNotFoundException("找不到 NativeAOT Core DLL。", coreDll);

        string arguments = $"\"{coreDll}\",ElevatedEntry {pipeName} {secret}";
        var info = new NativeMethods.ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<NativeMethods.ShellExecuteInfo>(),
            fMask = NativeMethods.SeeMaskNoCloseProcess,
            lpVerb = "runas",
            lpFile = rundll32,
            lpParameters = arguments,
            lpDirectory = Path.GetDirectoryName(coreDll),
            nShow = NativeMethods.SwHide,
        };

        if (!NativeMethods.ShellExecuteEx(ref info))
        {
            // 保留用户取消 UAC 等原生错误，调用方才能区分取消与业务失败。
            int error = Marshal.GetLastWin32Error();
            return error != 0 ? error : -1;
        }
        if (info.hProcess != 0)
        {
            NativeMethods.CloseHandle(info.hProcess);
        }
        return 0;
    }
}
