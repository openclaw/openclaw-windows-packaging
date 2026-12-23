using OpenClaw.Launcher.Gateway;

namespace OpenClaw.Launcher.Tests.Gateway;

public sealed class GatewayConfigurationStoreTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Path_ => Path.Combine(_root, "gateway-config.json");

    private GatewayConfigurationStore Store => new(Path_);

    private static string? NoEnvironment(string name) => null;

    [Fact]
    public void AnUnconfiguredInstallationUsesTheSuppliedGuestWorkspace()
    {
        string workspace = Path.Combine(_root, "workspace");
        GatewayLaunchConfiguration resolved = Store.Resolve(workspace, NoEnvironment);

        Assert.Null(resolved.Port);
        Assert.Equal(workspace, resolved.WorkingDirectory);
    }

    [Fact]
    public void AConfiguredPortSurvivesForTheNextSignIn()
    {
        Store.Write(new GatewayLaunchConfiguration { Port = 9100 });

        Assert.Equal(9100, Store.Resolve(_root, NoEnvironment).Port);
    }

    [Fact]
    public void TheEnvironmentOverridesThePortForOneInvocationOnly()
    {
        Store.Write(new GatewayLaunchConfiguration { Port = 9100 });

        GatewayLaunchConfiguration resolved = Store.Resolve(
            _root,
            name => name == GatewayConfigurationStore.PortVariable ? "9200" : null);

        Assert.Equal(9200, resolved.Port);

        Assert.Equal(9100, Store.Read().Configuration!.Port);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("-1")]
    [InlineData("http")]
    public void AnUnusableOverrideIsRefusedRatherThanIgnored(string value)
    {
        string? ReadEnvironment(string name) =>
            name == GatewayConfigurationStore.PortVariable ? value : null;

        Assert.Throws<GatewayConfigurationException>(() => Store.Resolve(_root, ReadEnvironment));

        const int savedPort = System.Net.IPEndPoint.MaxPort;
        Store.Write(new GatewayLaunchConfiguration { Port = savedPort });

        Assert.Throws<GatewayConfigurationException>(() => Store.Resolve(_root, ReadEnvironment));
        Assert.Equal(savedPort, Store.Resolve(_root, NoEnvironment).Port);
    }

    [Fact]
    public void AnUnreadableConfigurationIsAnErrorRatherThanASilentDefault()
    {
        File.WriteAllText(Path_, "{ not json");

        Assert.Throws<GatewayConfigurationException>(
            () => Store.Resolve(_root, NoEnvironment));
    }

    [Fact]
    public void ANewerSchemaIsRefusedRatherThanMisread()
    {
        File.WriteAllText(Path_, """{"schemaVersion":99,"port":9100}""");

        Assert.Equal(
            GatewayConfigurationFault.UnsupportedSchema,
            Store.Read().Fault);
    }

    [Fact]
    public void AnOutOfRangeStoredPortIsReportedAsInvalid()
    {
        File.WriteAllText(Path_, """{"schemaVersion":1,"port":70000}""");

        Assert.Equal(GatewayConfigurationFault.Invalid, Store.Read().Fault);
    }

    [Fact]
    public void AnUnusablePortCannotBeWritten()
    {
        Assert.Throws<GatewayConfigurationException>(
            () => Store.Write(new GatewayLaunchConfiguration { Port = 0 }));
    }

    [Fact]
    public void AMissingConfigurationIsNotAFault()
    {
        GatewayConfigurationResult result = Store.Read();

        Assert.Equal(GatewayConfigurationFault.Missing, result.Fault);
        Assert.Null(result.Detail);
    }

    [Fact]
    public void TheConfigurationRoundTrips()
    {
        Store.Write(new GatewayLaunchConfiguration
        {
            Port = 9100
        });

        GatewayLaunchConfiguration? read = Store.Read().Configuration;

        Assert.NotNull(read);
        Assert.Equal(9100, read.Port);
        Assert.Equal(GatewayConfigurationStore.CurrentSchemaVersion, read.SchemaVersion);
    }
}
