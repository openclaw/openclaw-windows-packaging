using OpenClaw.SessionHost;

namespace OpenClaw.Launcher.Tests.Session;

public sealed class SessionRuntimePathTests
{
    private const string Runtime =
        @"C:\Users\agent\AppData\Local\OpenClaw\NodeJS\node-v24.15.0-win-x64";

    [Fact]
    public void TheRuntimeComesFirst()
    {
        string result = SessionRuntimeInstaller.BuildPath(
            @"C:\Windows\system32;C:\Program Files\nodejs", Runtime);

        Assert.StartsWith(Runtime + ";", result, StringComparison.Ordinal);
        Assert.Contains(@"C:\Program Files\nodejs", result, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedInstallsDoNotAccumulateEntries()
    {
        string once = SessionRuntimeInstaller.BuildPath(@"C:\Windows\system32", Runtime);
        string twice = SessionRuntimeInstaller.BuildPath(once, Runtime);

        Assert.Equal(once, twice);
    }

    [Fact]
    public void APreviousRuntimeVersionIsRemoved()
    {
        const string previous =
            @"C:\Users\agent\AppData\Local\OpenClaw\NodeJS\node-v22.1.0-win-x64";

        string result = SessionRuntimeInstaller.BuildPath(
            $@"{previous};C:\Windows\system32", Runtime);

        Assert.DoesNotContain(previous, result, StringComparison.Ordinal);
        Assert.StartsWith(Runtime + ";", result, StringComparison.Ordinal);
        Assert.Contains(@"C:\Windows\system32", result, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrelatedEntriesAreLeftAlone()
    {
        string result = SessionRuntimeInstaller.BuildPath(
            @"C:\tools\node-v24.15.0-win-x64;C:\Windows", Runtime);

        Assert.Contains(@"C:\tools\node-v24.15.0-win-x64", result, StringComparison.Ordinal);
        Assert.Contains(@"C:\Windows", result, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyPathBecomesJustTheRuntime()
    {
        Assert.Equal(Runtime, SessionRuntimeInstaller.BuildPath(string.Empty, Runtime));
    }

    [Fact]
    public void ALaunchPutsTheRuntimeAheadOfTheInheritedPath()
    {
        System.Diagnostics.ProcessStartInfo startInfo = new();
        startInfo.Environment["PATH"] = @"C:\Program Files\nodejs";

        SessionProcessLauncher.PrependPath(startInfo, Runtime);

        Assert.Equal(
            $@"{Runtime};C:\Program Files\nodejs",
            startInfo.Environment["PATH"]);
    }

    [Fact]
    public void ALaunchWithoutARuntimeLeavesThePathAlone()
    {
        System.Diagnostics.ProcessStartInfo startInfo = new();
        startInfo.Environment["PATH"] = @"C:\Program Files\nodejs";

        SessionProcessLauncher.PrependPath(startInfo, null);

        Assert.Equal(@"C:\Program Files\nodejs", startInfo.Environment["PATH"]);
    }

    [Fact]
    public void ALaunchAppendsToTheAgentsOwnNodeOptions()
    {
        System.Diagnostics.ProcessStartInfo startInfo = new();
        startInfo.Environment["NODE_OPTIONS"] = "--max-old-space-size=4096";

        SessionProcessLauncher.AppendNodeOptions(startInfo, "--import file:///C:/p/r.mjs");

        Assert.Equal(
            "--max-old-space-size=4096 --import file:///C:/p/r.mjs",
            startInfo.Environment["NODE_OPTIONS"]);
    }

    [Fact]
    public void ALaunchWithoutAgentNodeOptionsUsesJustTheSuffix()
    {
        System.Diagnostics.ProcessStartInfo startInfo = new();
        startInfo.Environment.Remove("NODE_OPTIONS");

        SessionProcessLauncher.AppendNodeOptions(startInfo, "--import file:///C:/p/r.mjs");

        Assert.Equal("--import file:///C:/p/r.mjs", startInfo.Environment["NODE_OPTIONS"]);
    }

    [Fact]
    public void ALaunchWithoutASuffixLeavesTheAgentsNodeOptionsAlone()
    {
        System.Diagnostics.ProcessStartInfo startInfo = new();
        startInfo.Environment["NODE_OPTIONS"] = "--max-old-space-size=4096";

        SessionProcessLauncher.AppendNodeOptions(startInfo, null);

        Assert.Equal("--max-old-space-size=4096", startInfo.Environment["NODE_OPTIONS"]);
    }
}
