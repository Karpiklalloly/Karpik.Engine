using Karpik.Engine.Shared.Modding.Lua;
using Xunit;

internal sealed class LuaCaptureFactAttribute : FactAttribute
{
    public LuaCaptureFactAttribute() => Skip = LuaCaptureSupport.SkipReason;
}

internal sealed class LuaCaptureTheoryAttribute : TheoryAttribute
{
    public LuaCaptureTheoryAttribute() => Skip = LuaCaptureSupport.SkipReason;
}

internal static class LuaCaptureSupport
{
    internal static string? SkipReason => LuaSourceCapture.IsSupported ? null : "Native Lua source capture requires Linux or Windows.";
}

internal sealed class LinuxOnlyFactAttribute : FactAttribute
{
    public LinuxOnlyFactAttribute() => Skip = OperatingSystem.IsLinux() ? null : "This test requires Linux.";
}

internal sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "This test requires Windows.";
}
