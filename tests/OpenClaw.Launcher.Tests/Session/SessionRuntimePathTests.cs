using OpenClaw.SessionHost;

namespace OpenClaw.Launcher.Tests.Session;

/// <summary>
/// Covers the agent's own <c>PATH</c>, which is what makes the packaged Node.js
/// runtime win over a machine-wide installation.
/// </summary>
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

    /// <summary>
    /// Only the guest can compose the agent's <c>NODE_OPTIONS</c>. The host's
    /// environment values are assigned over the agent's, so a value composed
    /// on the host would drop whatever the agent set - and the host's own
    /// <c>NODE_OPTIONS</c> is not the agent's to begin with.
    /// </summary>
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
