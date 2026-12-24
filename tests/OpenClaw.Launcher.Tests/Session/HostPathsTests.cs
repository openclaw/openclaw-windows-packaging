
namespace OpenClaw.Launcher.Tests.Session;

public sealed class HostPathsTests
{
    [Fact]
    public void UnpackagedStateRootLivesUnderLocalApplicationData()
    {
        HostPaths paths = HostPaths.Create(@"C:\Users\test\AppData\Local", null);

        Assert.Equal(
            @"C:\Users\test\AppData\Local\OpenClawGatewayMSIX",
            paths.StateRoot);
        Assert.Null(paths.PackageFamilyName);
    }

    [Fact]
    public void PackagedStateRootLivesInsidePackageLocalState()
    {
        HostPaths paths = HostPaths.Create(
            @"C:\Users\test\AppData\Local",
            "OpenClaw.Gateway_abc123");

        Assert.Equal(
            @"C:\Users\test\AppData\Local\Packages\OpenClaw.Gateway_abc123\LocalState\OpenClawGatewayMSIX",
            paths.StateRoot);
        Assert.Equal("OpenClaw.Gateway_abc123", paths.PackageFamilyName);
    }

    [Fact]
    public void DifferentPackageIdentitiesDoNotShareState()
    {
        HostPaths first = HostPaths.Create(@"C:\local", "Public_abc");
        HostPaths second = HostPaths.Create(@"C:\local", "Internal_xyz");

        Assert.NotEqual(first.StateRoot, second.StateRoot);
        Assert.NotEqual(first.SessionStatePath, second.SessionStatePath);
    }

    [Fact]
    public void DerivedPathsSitUnderTheStateRoot()
    {
        HostPaths paths = HostPaths.Create(@"C:\local", null);

        string rootPrefix = paths.StateRoot + Path.DirectorySeparatorChar;
        string[] files =
        [
            paths.LogPath,
            paths.PreResetReportPath,
            paths.SessionStatePath,
            paths.SetupStatePath,
            paths.GatewayLauncherPath,
            paths.GatewayStatePath,
            paths.GatewayGuidanceStatePath,
            paths.CompletionCachePath,
            paths.GatewayConfigurationPath,
        ];

        Assert.All(files, path => Assert.StartsWith(rootPrefix, Path.GetFullPath(path), StringComparison.Ordinal));
        Assert.NotEqual(paths.LogPath, paths.SessionStatePath);
    }

    [Fact]
    public void RedirectedRootResolvesTheDirectoryAndKeepsThePackageFamily()
    {
        HostPaths paths = HostPaths.ForRoot(@"C:\fixture\scratch\..\state", "OpenClaw.Gateway_abc123");

        Assert.Equal(@"C:\fixture\state", paths.StateRoot);
        Assert.Equal("OpenClaw.Gateway_abc123", paths.PackageFamilyName);
        Assert.Equal(paths.StateRoot, Path.GetDirectoryName(paths.SessionStatePath));
    }

    [Fact]
    public void MissingLocalApplicationDataIsReported()
    {
        Assert.Throws<InvalidOperationException>(
            () => HostPaths.Create(string.Empty, null));
    }

    [Fact]
    public void ApplicationIdCarriesThePackageFamilyNamePrefix()
    {
        Assert.Equal(
            "PFN:OpenClaw.Gateway_abc123",
            PackageIdentity.ToApplicationId("OpenClaw.Gateway_abc123"));
    }

    [Fact]
    public void PackageFamilyNameIsAbsentWhenRunningUnpackaged()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        HostPaths paths = HostPaths.Create();

        Assert.Null(PackageIdentity.TryGetPackageFamilyName());
        Assert.Null(paths.PackageFamilyName);
        Assert.Equal(Path.Combine(localAppData, "OpenClawGatewayMSIX"), paths.StateRoot);
    }

    [Fact]
    public void ApplicationUserModelIdIsAbsentWithoutAnApplicationIdentity()
    {
        Assert.Null(PackageIdentity.TryGetApplicationUserModelId());
    }
}
