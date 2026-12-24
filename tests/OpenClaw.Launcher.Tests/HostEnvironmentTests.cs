using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OpenClaw.Launcher.Mxc;

namespace OpenClaw.Launcher.Tests;

public sealed class HostEnvironmentTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void WindowsIsReportedWithItsUpdateRevision()
    {
        Assert.Equal(
            "10.0.26340.9212 (X64 OS, X64 process)",
            HostEnvironment.DescribeWindows(
                new Version(10, 0, 26340),
                new MxcHostBuild(26340, 9212),
                Architecture.X64,
                Architecture.X64));
    }

    [Fact]
    public void AnUnreadableUpdateRevisionIsNamedRatherThanGuessed()
    {
        Assert.Equal(
            "10.0.26340 (update revision unavailable) (X64 OS, X64 process)",
            HostEnvironment.DescribeWindows(
                new Version(10, 0, 26340),
                null,
                Architecture.X64,
                Architecture.X64));
    }

    [Fact]
    public void AnEmulatedProcessIsDistinguishedFromItsHost()
    {
        Assert.EndsWith(
            "(Arm64 OS, X64 process)",
            HostEnvironment.DescribeWindows(
                new Version(10, 0, 26340),
                new MxcHostBuild(26340, 9212),
                Architecture.Arm64,
                Architecture.X64),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheSdkUnitIsNamedByItsProvenanceAndOwnedContract()
    {
        StageMxcRuntime(_root, provenance: true);

        Assert.Equal(
            $"Microsoft.Mxc.Sdk 1.0.1 {MxcRuntimeLocator.CurrentArchitectureName()}, " +
            $"SDK {ClawCtlBuildMetadata.MxcSdkPackageVersion}, contract 1.0.0",
            HostEnvironment.DescribeMxc(_root));
    }

    [Fact]
    public void OrdinaryRidAssetsAreDescribedWithoutLoadingTheNativeLibrary()
    {
        string directory = Path.Combine(
            _root, "runtimes", $"win-{MxcRuntimeLocator.CurrentArchitectureName()}", "native");
        StageMxcRuntime(directory, provenance: false);

        Assert.Equal(
            $"runtime of unknown provenance, SDK {ClawCtlBuildMetadata.MxcSdkPackageVersion}, contract 1.0.0",
            HostEnvironment.DescribeMxc(_root));
    }

    [Fact]
    public void MetadataDoesNotInferNativeAvailabilityFromFilePresence()
    {
        Assert.Equal(
            $"runtime of unknown provenance, SDK {ClawCtlBuildMetadata.MxcSdkPackageVersion}, contract 1.0.0",
            HostEnvironment.DescribeMxc(_root));
    }

    [Fact]
    public void TheNodeRuntimeIsNamedByTheArchiveTheProcessWouldInstall()
    {
        Assert.Equal(
            "24.20.0",
            HostEnvironment.DescribeNodeJs(
                @"C:\package\runtime\node-v24.20.0-win-x64.zip",
                Architecture.X64));
        Assert.Equal(
            "archive node-v24.20.0-win-x64.zip unrecognized",
            HostEnvironment.DescribeNodeJs(
                @"C:\package\runtime\node-v24.20.0-win-x64.zip",
                Architecture.Arm64));
        Assert.Equal("archive missing", HostEnvironment.DescribeNodeJs(null, Architecture.X64));
    }

    [Theory]
    [InlineData(
        nameof(PackageOrigin.DeveloperUnsigned),
        true,
        @"E:\repo\openclaw-windows-packaging\artifacts\local-package\x64\layout",
        "(Developer Mode loose-layout registration, origin DeveloperUnsigned) at " +
        @"E:\repo\openclaw-windows-packaging\artifacts\local-package\x64\layout")]
    [InlineData(
        nameof(PackageOrigin.DeveloperSigned),
        true,
        @"C:\fixture\layout",
        @"(Developer Mode loose-layout registration, origin DeveloperSigned) at C:\fixture\layout")]
    [InlineData(
        nameof(PackageOrigin.Store),
        false,
        @"C:\Program Files\WindowsApps\fixture",
        @"(Store-signed, origin Store) at C:\Program Files\WindowsApps\fixture")]
    [InlineData(
        nameof(PackageOrigin.DeveloperSigned),
        false,
        @"C:\Program Files\WindowsApps\fixture",
        @"(developer-signed MSIX, origin DeveloperSigned) at C:\Program Files\WindowsApps\fixture")]
    [InlineData(
        nameof(PackageOrigin.LineOfBusiness),
        false,
        @"C:\Program Files\WindowsApps\fixture",
        @"(line-of-business MSIX, origin LineOfBusiness) at C:\Program Files\WindowsApps\fixture")]
    [InlineData(
        nameof(PackageOrigin.DeveloperUnsigned),
        false,
        @"C:\fixture\package",
        @"(unsigned developer registration, origin DeveloperUnsigned) at C:\fixture\package")]
    [InlineData(
        nameof(PackageOrigin.Store),
        null,
        @"C:\fixture\package",
        @"(Store-signed, origin Store, development mode unreadable) at C:\fixture\package")]
    public void EachInstallKindIsNamed(
        string origin,
        bool? developmentMode,
        string installPath,
        string expected)
    {
        const string fullName = "OpenClawFoundation.OpenClawGateway_2026.9.4.1004_x64__rfcbke2p71se2";

        Assert.Equal(
            $"{fullName} {expected}",
            HostEnvironment.DescribePackage(new PackageProvenance(
                fullName,
                Enum.Parse<PackageOrigin>(origin),
                developmentMode,
                installPath)));
    }

    [Fact]
    public void ProvenanceWindowsCouldNotReportIsNamedAsUnreadable()
    {
        Assert.Equal(
            "OpenClaw.Gateway_2026.9.4.1003_x64__kaa03rpbbqef6 " +
            "(origin unreadable, development mode unreadable) at an unreadable location",
            HostEnvironment.DescribePackage(new PackageProvenance(
                "OpenClaw.Gateway_2026.9.4.1003_x64__kaa03rpbbqef6",
                null,
                null,
                null)));
        Assert.Equal("unpackaged", HostEnvironment.DescribePackage(null));
    }

    [Fact]
    public void FailedPackageIdentityReadsAreReportedInDiagnostics()
    {
        Exception[] failures =
        [
            new InvalidOperationException("package identity unavailable"),
            new EntryPointNotFoundException("package API unavailable"),
            new DllNotFoundException("package library unavailable")
        ];

        foreach (Exception failure in failures)
        {
            Assert.Equal(
                $"identity unreadable ({failure.Message})",
                HostEnvironment.DescribeInstalledPackage(() => throw failure));
        }
    }

    [Theory]
    [InlineData(0x00010000u, 0u, false)]
    [InlineData(0u, 0x00010000u, true)]
    [InlineData(0u, 1u, false)]
    public void PackageDevelopmentModeUsesOnlyTheFlagsWord(uint reserved, uint flags, bool expected)
    {
        byte[] header = new byte[2 * sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(sizeof(uint)), flags);
        Assert.Equal(expected, PackageIdentity.PackageInfoHasDevelopmentMode(header));
    }

    [Fact]
    public void AnUnpackagedProcessHasNoProvenance()
    {
        Assert.Null(PackageIdentity.TryReadProvenance());
        Assert.Null(PackageIdentity.TryReadOrigin(
            "OpenClaw.NotInstalled_1.0.0.0_x64__0000000000000"));
        Assert.Null(PackageIdentity.TryReadDevelopmentMode());
        Assert.Null(PackageIdentity.TryReadInstallPath());
    }

    [Fact]
    public void TheDescriptionCarriesTheCompiledBuildIdentity()
    {
        var environment = new HostEnvironment(
            "10.0.26340.9212 (X64 OS, X64 process)",
            "unpackaged",
            "unavailable (missing)",
            "archive missing",
            ".NET fixture");

        Assert.Equal(
            "Windows 10.0.26340.9212 (X64 OS, X64 process); package unpackaged, build " +
            $"{ClawCtlBuildMetadata.PackageVersion} (commit {ClawCtlBuildMetadata.PackageCommit}); " +
            $"OpenClaw payload {ClawCtlBuildMetadata.PayloadVersion} " +
            $"(commit {ClawCtlBuildMetadata.PayloadCommit}); MXC unavailable (missing); " +
            "Node.js archive missing; .NET fixture",
            environment.Describe());
    }

    private static void StageMxcRuntime(string directory, bool provenance)
    {
        Directory.CreateDirectory(directory);
        if (provenance)
        {
            string architecture = MxcRuntimeLocator.CurrentArchitectureName();
            File.WriteAllText(
                Path.Combine(directory, MxcRuntimeLocator.ProvenanceFileName),
                $$"""
                {"package":"Microsoft.Mxc.Sdk","version":"1.0.1","architecture":"{{architecture}}"}
                """);
        }
    }
}
