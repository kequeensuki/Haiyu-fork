namespace Waves.Core.Contracts;

/// <summary>普通权限无法终止游戏时，由应用层连接已有的高权限宿主重试。</summary>
public interface IGameProcessElevationService
{
    Task StopAsync(IReadOnlyCollection<string> executablePaths);
}
