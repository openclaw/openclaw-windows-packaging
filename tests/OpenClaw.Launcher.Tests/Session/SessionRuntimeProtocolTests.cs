using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Tests.Session;

/// <summary>
/// The contract for installing the agent's own Node.js runtime.
/// </summary>
public sealed class SessionRuntimeProtocolTests
{
    private static SessionRuntimeInstallRequest Valid() => new()
    {
        RequestId = "r1",
        ArchivePath = @"C:\Package\runtime\node-v24.15.0-win-x64.zip",
        ApplicationDirectory = @"C:\Package\app"
    };

    [Theory]
    [InlineData("")]
    [InlineData(@"runtime\node.zip")]
    [InlineData(@"C:\Package\..\elsewhere\node.zip")]
    public void AnArchivePathThatIsNotFullyQualifiedIsRejected(string archivePath)
    {
        Assert.Throws<SessionLaunchException>(
            () => SessionRuntimeProtocol.ReadRequest(
                SessionRuntimeProtocol.SerializeRequest(
                    Valid() with { ArchivePath = archivePath })));
    }

    [Fact]
    public void ARequestWithoutAnIdIsRejected()
    {
        Assert.Throws<SessionLaunchException>(
            () => SessionRuntimeProtocol.ReadRequest(
                SessionRuntimeProtocol.SerializeRequest(Valid() with { RequestId = null })));
    }

    [Fact]
    public void AMismatchedSchemaVersionIsRejected()
    {
        Assert.Throws<SessionLaunchException>(
            () => SessionRuntimeProtocol.ReadRequest(
                SessionRuntimeProtocol.SerializeRequest(Valid() with
                {
                    SchemaVersion = SessionLaunchProtocol.CurrentSchemaVersion + 1
                })));
    }

    [Fact]
    public void AFailureResultRoundTrips()
    {
        SessionRuntimeInstallResult parsed = SessionRuntimeProtocol.ReadResult(
            SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
            {
                RequestId = "r1",
                Error = "the archive is corrupt"
            }));

        Assert.Equal("the archive is corrupt", parsed.Error);
        Assert.Null(parsed.ExecutablePath);
    }
}

