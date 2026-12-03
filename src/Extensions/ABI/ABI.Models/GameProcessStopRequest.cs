using MemoryPack;

namespace ABI.Models;

[MemoryPackable]
public sealed partial record GameProcessStopRequest(string[] ExecutablePaths);

[MemoryPackable]
public sealed partial record GameProcessStopProgress(int CompletedProcesses);
