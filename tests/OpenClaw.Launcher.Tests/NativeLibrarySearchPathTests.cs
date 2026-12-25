using System.Reflection;
using System.Runtime.InteropServices;

namespace OpenClaw.Launcher.Tests;

public sealed class NativeLibrarySearchPathTests
{
    [Theory]
    [InlineData(typeof(Program))]
    [InlineData(typeof(OpenClaw.SessionHost.Program))]
    public void UsesSystem32ForNativeImports(Type entryPoint)
    {
        var policy = entryPoint.Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();

        Assert.NotNull(policy);
        Assert.Equal(DllImportSearchPath.System32, policy.Paths);
    }
}
