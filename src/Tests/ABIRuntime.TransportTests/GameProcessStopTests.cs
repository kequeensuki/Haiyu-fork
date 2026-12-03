using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Text.Json;
using ABI.Models;
using ABIRuntime;
using ABIRuntime.Abstractions;
using Haiyu.ABI.Services;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;

namespace ABIRuntime.TransportTests;

internal static class GameProcessStopTests
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "Haiyu stop service " + Guid.NewGuid().ToString("N"));
        var processes = new List<Process>();
        Directory.CreateDirectory(root);
        try
        {
            var folder = Path.Combine(root, "安装'目录; $()");
            string[] wavesPaths = [Path.Combine(folder, "Wuthering Waves.exe"),
                Path.Combine(folder, @"Client\Binaries\Win64\Client-Win64-Shipping.exe")];
            var bootstrap = Start(wavesPaths[0]);
            var client = Start(wavesPaths[1]);
            var other = Start(Path.Combine(root, "other", "Client-Win64-Shipping.exe"));
            var custom = Start(Path.Combine(folder, "mod-loader.exe"));
            var request = new GameProcessStopRequest(wavesPaths.Select(path => path.ToUpperInvariant()).ToArray());

            var packed = MemoryPackSerializer.Serialize(request, ABIMemoryPack.Options);
            var restored = MemoryPackSerializer.Deserialize<GameProcessStopRequest>(packed, ABIMemoryPack.Options)!;
            Check(restored.ExecutablePaths.SequenceEqual(request.ExecutablePaths), "MemoryPack 路径往返不一致");
            var json = JsonSerializer.Serialize(request, ABIJsonContext.Default.GameProcessStopRequest);
            var decoded = JsonSerializer.Deserialize(json, ABIJsonContext.Default.GameProcessStopRequest)!;
            Check(decoded.ExecutablePaths.SequenceEqual(request.ExecutablePaths), "AOT JSON 路径往返不一致");
            var packedProgress = MemoryPackSerializer.Serialize(new GameProcessStopProgress(2), ABIMemoryPack.Options);
            Check(MemoryPackSerializer.Deserialize<GameProcessStopProgress>(packedProgress, ABIMemoryPack.Options)!.CompletedProcesses == 2,
                "进度序列化不一致");

            var services = new ServiceCollection();
            services.AddBuiltInServices();
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var service = scope.ServiceProvider.GetRequiredKeyedService<
                IPrivilegedService<GameProcessStopRequest, GameProcessStopProgress, RunResult>>(
                Contract.GameProcessStopContract.Operation);
            var progress = new InlineProgress();
            // 其他目录的同名进程不允许申请终止权限，也不应干扰选中的游戏。
            RunResult result;
            using (new DenyTerminationScope(other))
                result = await service.ExecuteAsync(restored, progress, CancellationToken.None);
            Check(result.code == 0, "游戏终止服务返回失败");
            Check(bootstrap.WaitForExit(10000) && client.WaitForExit(10000), "未结束选中安装目录的两个进程");
            Check(!other.HasExited && !custom.HasExited, "误结束其他安装目录或第三方启动器");
            Check(progress.Completed == 2, "终止进度不正确");

            var punishPath = Path.Combine(folder, "PGR.exe");
            var punish = Start(punishPath);
            var otherPunish = Start(Path.Combine(root, "other", "PGR.exe"));
            result = await service.ExecuteAsync(new GameProcessStopRequest([punishPath]), progress, CancellationToken.None);
            Check(result.code == 0 && punish.WaitForExit(10000), "战双终止路径失败");
            Check(!otherPunish.HasExited && !other.HasExited, "战双误结束其他安装或游戏");
            await service.ExecuteAsync(new GameProcessStopRequest([punishPath]), progress, CancellationToken.None);

            foreach (var invalid in new[] { Array.Empty<string>(), ["relative\\PGR.exe"], [custom.MainModule!.FileName] })
            {
                bool rejected = false;
                try { await service.ExecuteAsync(new GameProcessStopRequest(invalid), progress, CancellationToken.None); }
                catch (ArgumentException) { rejected = true; }
                Check(rejected, "未拒绝无效或非游戏路径");
            }
            Check(!custom.HasExited, "验证无效请求时误结束进程");

            var cancelled = Start(wavesPaths[1]);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            bool observedCancellation = false;
            try { await service.ExecuteAsync(new GameProcessStopRequest(wavesPaths), progress, cancellation.Token); }
            catch (OperationCanceledException) { observedCancellation = true; }
            Check(observedCancellation && !cancelled.HasExited, "取消的请求仍执行了终止");
        }
        finally
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(10000);
                    }
                }
                finally { process.Dispose(); }
            }
            Directory.Delete(root, true);
        }

        Process Start(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
                File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), path);
            var process = Process.Start(new ProcessStartInfo(path, "/D /Q /K")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            processes.Add(process);
            Check(!process.WaitForExit(100), "模拟游戏意外退出");
            return process;
        }
    }

    private sealed class DenyTerminationScope : IDisposable
    {
        private readonly SafeProcessHandle handle;
        private readonly byte[] original;

        public DenyTerminationScope(Process process)
        {
            handle = process.SafeHandle;
            GetKernelObjectSecurity(handle, 4, null, 0, out var length);
            original = new byte[checked((int)length)];
            if (!GetKernelObjectSecurity(handle, 4, original, length, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var security = new RawSecurityDescriptor(original, 0);
            using var identity = WindowsIdentity.GetCurrent();
            security.DiscretionaryAcl!.InsertAce(0, new CommonAce(AceFlags.None,
                AceQualifier.AccessDenied, 1, identity.User!, false, null));
            var restricted = new byte[security.BinaryLength];
            security.GetBinaryForm(restricted, 0);
            if (!SetKernelObjectSecurity(handle, 4, restricted))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public void Dispose()
        {
            if (!SetKernelObjectSecurity(handle, 4, original))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetKernelObjectSecurity(SafeProcessHandle handle, uint information,
            byte[]? descriptor, uint length, out uint needed);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetKernelObjectSecurity(SafeProcessHandle handle, uint information, byte[] descriptor);
    }

    private sealed class InlineProgress : IProgress<GameProcessStopProgress>
    {
        public int Completed { get; private set; }
        public void Report(GameProcessStopProgress value) => Completed = value.CompletedProcesses;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
