using System.ComponentModel;
using ABI.Models;
using ABIRuntime.Runtime;
using Waves.Core.Contracts;

namespace Haiyu.Services;

/// <summary>强制退出的按需提权入口，复用 ABI 的受认证管道和 C# 高权限宿主。</summary>
public sealed class GameProcessElevationService(ABIRuntimeService runtimeService) : IGameProcessElevationService
{
    public async Task StopAsync(IReadOnlyCollection<string> executablePaths)
    {
        if (runtimeService.Runtime is { RunFlage: 0 } sharedRuntime)
        {
            await StopCoreAsync(sharedRuntime, executablePaths);
            return;
        }

        // 未初始化其他高权限工具时，只创建本次退出所需的短生命周期宿主。
        await using var runtime = new PrivilegedRuntime(
            Path.Combine(AppSettings.ABIRuntimeSavePath, "Haiyu.ABI.dll"));
        await StopCoreAsync(runtime, executablePaths);
    }

    private static async Task StopCoreAsync(PrivilegedRuntime runtime, IReadOnlyCollection<string> executablePaths)
    {
        var result = await runtime.InvokeAsync(ABIRuntime.Contract.GameProcessStopContract,
            new GameProcessStopRequest(executablePaths.ToArray()));
        if (runtime.RunFlage == 1223)
            throw new Win32Exception(1223);
        if (!result.IsSuccess || result.Data is not { code: 0 })
            throw new InvalidOperationException(result.Data?.msg ?? result.Message);
    }
}
