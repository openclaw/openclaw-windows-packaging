using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using OpenClaw.Launcher.Gateway;
using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Session;
using OpenClaw.SessionHost;
using OpenClaw.SessionProtocol;
using LauncherProgram = OpenClaw.Launcher.Program;

namespace OpenClaw.Launcher.AotSmoke;

// A NativeAOT scenario driver for the launcher's startup path.
//
// Two things cannot be proven by the xUnit suite, because it runs under a JIT
// test host: the alias and root-command names that come from native argv[0],
// and that command-line parsing, help rendering, and completion survive
// trimming and ahead-of-time compilation.
//
// This driver runs the same Program.RunAsync that Main runs, so startup
// diagnostics, argument routing, the operational error boundary, and disposal
// are all exercised. Every collaborator it injects is fixture-owned: the
// diagnostic log is created at an explicit path the driver owns, the writers are
// in-memory, and the Node and launch delegates cannot start a real process.
// Nothing here reads or writes the user's profile.
internal static partial class SmokeProgram
{
    private const string RuntimeImageScenario = "corrupt runtime image repair survives NativeAOT";

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification =
            "This is the scenario harness boundary. A scenario that fails with " +
            "any exception type must be reported as a failed check with a " +
            "nonzero exit code, not crash the driver and hide the remaining " +
            "scenarios.")]
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--package-diagnostics-evidence", string evidenceRoot])
        {
            await WritePackageDiagnosticEvidenceAsync(evidenceRoot).ConfigureAwait(false);
            return 0;
        }
        if (args is ["--invocation-owner-fixture", string request, string ready, string release, string kind])
        {
            return RunInvocationOwnerFixture(request, ready, release, kind);
        }
        if (args is ["--invocation-tree-fixture", string root, string role, string events])
        {
            return RunInvocationTreeFixture(root, role, events);
        }
        (string Name, Func<Task> RunAsync)[] scenarios =
        [
            ("native alias resolves to clawctl", NativeAliasResolvesToControlAsync),
            ("bare clawctl prints help", BareInvocationPrintsHelpAsync),
            ("--help prints help", HelpOptionPrintsHelpAsync),
            ("setup --help prints command help", SetupHelpPrintsCommandHelpAsync),
            ("gateway-service help includes restart", GatewayServiceHelpIncludesRestartAsync),
            ("gateway repair requires confirmation", GatewayRepairRequiresConfirmationAsync),
            ("recovery operations and typed maintenance survive NativeAOT", GatewayRecoveryContractsAsync),
            ("Companion help parses under NativeAOT", CompanionHelpParsesAsync),
            ("Companion failures identify their command", CompanionFailureNamesCommandAsync),
            ("completion --help prints command help", CompletionHelpPrintsCommandHelpAsync),
            ("pwsh help includes execution modes", PowerShellHelpIncludesExecutionModesAsync),
            ("--version reports the launcher", VersionReportsLauncherAssemblyAsync),
            ("unknown command fails", UnknownCommandFailsAsync),
            ("completion directive suggests commands", CompletionDirectiveSuggestsAsync),
            ("unpackaged setup reports identity failure", SetupReportsReadinessAsync),
            ("JSON failures survive NativeAOT", JsonFailureIsStructuredAsync),
            ("version JSON survives NativeAOT", VersionJsonIsStructuredAsync),
            ("Companion JSON survives NativeAOT", CompanionJsonIsStructured),
            ("Companion snapshot and patch survive NativeAOT", CompanionSnapshotAndPatchAreStructured),
            ("state-transfer commands survive NativeAOT", StateTransferCommandsAsync),
            ("state-transfer startup failures identify their command", StateTransferFailureNamesCommandAsync),
            ("state activation and rollback survive NativeAOT", StateActivationAndRollback),
            ("private state archives survive NativeAOT", PrivateStateArchivesAsync),
            ("invalid runtime images repair before launch", InvalidRuntimeImageRepairs),
            ("Spectre renders clawctl output under NativeAOT", SpectreOutputRenders),
            ("gateway narration survives NativeAOT", GatewayNarrationRenders),
            ("pending gateway JSON survives NativeAOT", PendingGatewayJsonIsStructured),
            ("gateway restart handoffs survive NativeAOT", GatewayRestartHandoffsAreStructured),
            ("Windows logon identity survives NativeAOT", WindowsLogonIdentityWorks),
            ("Windows process identity survives NativeAOT", WindowsProcessIdentityWorks),
            ("invocation job interop survives NativeAOT", InvocationJobWorks),
            (RuntimeImageScenario, RuntimeImagePreflightWorks),
            ("MXC SDK loads and validates requests under NativeAOT", MxcSdkWorksInFreshProcessAsync),
            ("package provenance reads survive NativeAOT", PackageProvenanceReadsBind),
            ("diagnostics redaction survives NativeAOT", DiagnosticsRedactionWorks),
            ("package diagnostics ZIP survives NativeAOT", PackageDiagnosticsAreStructuredAsync),
            ("plain helper failure fallback survives NativeAOT", HelperFailureFallbackWorks),
            ("missing application reports diagnostics", MissingApplicationReportsAsync),
            ("openclaw never parses its arguments", AgentNeverParsesItsArgumentsAsync),
            ("first agent launch provisions and forwards arguments", FirstAgentLaunchProvisionsAsync),
            ("prepared agent launch has no setup narration", PreparedAgentLaunchIsQuietAsync),
            ("automatic setup opt-out preserves missing-setup failure", AutomaticSetupOptOutPreservesFailureAsync),
            ("gateway-start opt-out writes the gateway hint to stderr", GatewayStartOptOutWritesHintAsync),
            // Last: it moves this driver into background scheduling for the rest of its life.
            ("payload prewarm background mode and list survive NativeAOT", PayloadPrewarmWorks)
        ];

        if (args is ["--runtime-image-preflight-only"])
        {
            scenarios = [.. scenarios.Where(scenario =>
                scenario.Name is "native alias resolves to clawctl" or RuntimeImageScenario)];
        }
        else if (args is ["--sdk-native-only"])
        {
            scenarios =
            [
                ("MXC SDK loads and validates requests under NativeAOT", MxcSdkWorksAsync)
            ];
        }
        else if (args.Length != 0)
        {
            Console.Error.WriteLine("Unknown NativeAOT scenario selection.");
            return 1;
        }

        int failures = 0;

        // Console writes go through non-async helpers so this harness reports
        // results the same way in the middle of an async scenario loop.
        static void WriteLine(string message) => Console.Out.WriteLine(message);
        static void WriteError(string message) => Console.Error.WriteLine(message);

        foreach ((string name, Func<Task> runAsync) in scenarios)
        {
            try
            {
                await runAsync().ConfigureAwait(false);
                WriteLine($"  ok    {name}");
            }

            catch (Exception exception)
            {
                failures++;
                WriteError($"  FAIL  {name}");
                WriteError($"        {exception.Message}");
            }
        }

        if (failures != 0)
        {
            WriteError($"{failures} NativeAOT scenario(s) failed.");
            return 1;
        }

        WriteLine($"{scenarios.Length} NativeAOT scenarios passed.");
        return 0;
    }

    private static Task GatewayRestartHandoffsAreStructured()
    {
        GatewayRestartHandoffDecision accepted = SessionGatewayRestartHandoff.ReadDecision(
            """
            {"ok":true,"protocol":"openclaw.gateway.restart-handoff","protocolVersion":1,
             "status":"accepted","handoff":{"pid":123,"supervisorMode":"external","restartKind":"full-process"}}
            """, 123);
        Assert(accepted.Restart, "The trimmed handoff parser lost the authorized restart.");
        GatewayRestartHandoffDecision absent = SessionGatewayRestartHandoff.ReadDecision(
            """
            {"ok":true,"protocol":"openclaw.gateway.restart-handoff","protocolVersion":1,
             "status":"none","reason":"missing"}
            """, 123);
        Assert(!absent.Restart, "An ordinary exit became a restart under NativeAOT.");
        return Task.CompletedTask;
    }

    private static async Task GatewayRecoveryContractsAsync()
    {
        using (Fixture fixture = Fixture.CreateWithoutApplication())
        {
            AssertExitCode(0, await fixture.RunAsync(
                ["gateway-service", "repair", "start", "--help"]).ConfigureAwait(false), fixture);
            Assert(fixture.Output.ToString().Contains("--operation-id", StringComparison.Ordinal),
                "The native recovery route lost its required operation identity.");
        }
        string directory = Path.Combine(Path.GetTempPath(), $"clawctl-aot-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new GatewayRecoveryOperationStore(directory);
            var operation = new GatewayRecoveryOperation
            {
                Id = "1234567890abcdef1234567890abcdef",
                Target = new("PFN:fixture", "iso:fixture", "generation", "1.0", directory),
                Outcome = "blocked",
                Phase = "finished",
                Reason = "coverage-unverified",
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            store.Write(operation);
            GatewayRecoveryOperation restored = store.Read(operation.Id)
                ?? throw new InvalidOperationException("The native operation journal disappeared.");
            Assert(restored == operation, "The native recovery journal lost its exact target or state.");
            SessionGatewayMaintenance maintenance = SessionGatewayMaintenanceProtocol.ReadReceipt(
                """
                {"ok":false,"error":{"code":"gateway.maintenance_required","maintenance":{
                "version":1,"direction":"newer","stores":[{"kind":"state","foundVersion":99,"supportedVersion":44}],
                "action":"upgrade"}}}
                """);
            SessionInspectResult inspection = SessionInspectProtocol.ReadResult(
                SessionInspectProtocol.SerializeResult(new SessionInspectResult { Maintenance = maintenance }));
            using var output = new StringWriter();
            ClawCtlJson.WriteResult(output, new GatewayCommandResult(
                "status", GatewayState.Stopped, "Gateway stopped.", null, 1, Maintenance: inspection.Maintenance),
                new GatewayRecoveryCapability(1, 1, null));
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            Assert(document.RootElement.GetProperty("gateway").GetProperty("maintenance")
                .GetProperty("action").GetString() == "upgrade", "Native JSON lost typed maintenance.");
            Assert(document.RootElement.GetProperty("integration").GetProperty("gatewayRecovery")
                .GetProperty("doctorUpdatePhaseProtocol").GetInt32() == 1, "Native capability projection was lost.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Task HelperFailureFallbackWorks()
    {
        foreach (bool collect in new[] { false, true })
        {
            var errors = new StringWriter();
            static string Read(string _) =>
                throw new IOException("""operation denied {"token":"fixture-secret"} at 'C:\private\request.json'""");
            static void Write(string _, string __) =>
                throw new UnauthorizedAccessException("publication denied GATEWAY_TOKEN=fixture-secret");
            int exitCode = collect
                ? SessionCollector.Run("fixture-request.json", Read, Write, errorOutput: errors)
                : SessionRuntimeInstaller.Run("fixture-request.json", Read, Write, errorOutput: errors);
            string output = errors.ToString();
            Assert(exitCode == SessionLaunchProtocol.HelperFailureExitCode,
                "The plain helper did not preserve exit 64.");
            Assert(output.Contains("operation denied", StringComparison.Ordinal) &&
                output.Contains("publication denied", StringComparison.Ordinal),
                "The plain helper lost one of the failures.");
            Assert(output.Contains("<redacted>", StringComparison.Ordinal) &&
                output.Contains(@"C:\private\request.json", StringComparison.Ordinal) &&
                !output.Contains("fixture-secret", StringComparison.Ordinal),
                "The plain helper fallback lost its path or kept a credential under NativeAOT.");
        }
        return Task.CompletedTask;
    }

    private static Task PayloadPrewarmWorks()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"clawctl-aot-prewarm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(directory, "app", "dist"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "app", "dist", "entry.js"), "fixture");
            string listPath = OpenClaw.Launcher.PayloadPrewarm.GetListPath(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
            File.WriteAllText(listPath, """{"schemaVersion":1,"files":["dist/entry.js","../escape.js"]}""");
            var log = new List<string>();

            OpenClaw.Launcher.PayloadPrewarmResult result = OpenClaw.Launcher.PayloadPrewarm.RunRegisteredPass(
                new NamedSessionLock(directory),
                () => { },
                Guid.NewGuid().ToString("N"),
                isCancellationRequested => OpenClaw.Launcher.PayloadPrewarm.RunPass(
                    OpenClaw.Launcher.PayloadPrewarmNative.TryEnterBackgroundMode,
                    listPath,
                    Path.Combine(directory, "app"),
                    OpenClaw.Launcher.PayloadPrewarmLimits.Default,
                    TimeProvider.System,
                    log.Add,
                    CancellationToken.None,
                    isCancellationRequested));

            Assert(result.Outcome == OpenClaw.Launcher.PayloadPrewarmOutcome.Completed &&
                result.FilesRead == 1 &&
                result.FilesSkipped == 1 &&
                log.Count == 1,
                $"The prewarm did not enter background mode or bind its list under NativeAOT: {string.Join(" | ", log)}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task InvocationJobWorks()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        using OpenClaw.Launcher.WindowsInvocationJob job =
            OpenClaw.Launcher.WindowsInvocationJob.Create(identity.User!.Value);
        using var owner = Mutex.OpenExisting(@"Global\OpenClaw.Invocation." +
            OpenClaw.Launcher.WindowsInvocationJob.InvocationId(job.Mode) + ".owner");
        Assert(!owner.WaitOne(0), "The invocation was published before its owner acquired the mutex.");
        job.Stop();
        return Task.CompletedTask;
    }

    private static Task RuntimeImagePreflightWorks()
    {
        const string version = "24.20.0";
        string archiveRoot = $"node-v{version}-win-{MxcRuntimeLocator.CurrentArchitectureName()}";
        string directory = Path.Combine(Path.GetTempPath(), $"clawctl-aot-runtime-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string application = Path.Combine(directory, "app");
            Directory.CreateDirectory(application);
            string archivePath = Path.Combine(directory, archiveRoot + ".zip");
            using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(
                    archive.CreateEntry($"{archiveRoot}/node.exe").Open());
                writer.Write(version);
            }
            string requestPath = Path.Combine(directory, "runtime.json");
            File.WriteAllText(requestPath, SessionRuntimeProtocol.SerializeRequest(
                new SessionRuntimeInstallRequest
                {
                    RequestId = "aot-runtime-image",
                    ArchivePath = archivePath,
                    ApplicationDirectory = application,
                    UpdateUserPath = false
                }));
            int Install() => SessionRuntimeInstaller.Run(
                requestPath, File.ReadAllText, File.WriteAllText,
                getLocalApplicationData: () => directory,
                stageNativeModules: (_, _) => null);
            Assert(Install() == 0, "Initial fixture runtime installation failed.");
            string executablePath = Path.Combine(
                directory, "OpenClawGatewayMSIX", "agent-node", archiveRoot, "node.exe");
            foreach (byte[] invalidImage in new[]
            {
                System.Text.Encoding.UTF8.GetBytes("not an executable"),
                BuildImage(Characteristics.LargeAddressAware),
                BuildImage(Characteristics.ExecutableImage | Characteristics.Dll)
            })
            {
                File.WriteAllBytes(executablePath, invalidImage);
                Assert(Install() == 0, "The corrupt runtime was not repaired under NativeAOT.");
                Assert(File.ReadAllText(executablePath) == version, "The corrupt runtime bytes were retained.");
                SessionRuntimeInstallResult result = SessionRuntimeProtocol.ReadResult(
                    File.ReadAllText(SessionLaunchProtocol.ResultPathFor(requestPath)));
                Assert(result.Version == version && result.Error is null,
                    "Runtime repair did not report the expected successful result.");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
        return Task.CompletedTask;

        static byte[] BuildImage(Characteristics characteristics)
        {
            var image = new BlobBuilder();
            var builder = new ManagedPEBuilder(
                new PEHeaderBuilder(imageCharacteristics: characteristics),
                new MetadataRootBuilder(new MetadataBuilder()),
                new BlobBuilder());
            builder.Serialize(image);
            return image.ToArray();
        }
    }

    private static Task WindowsLogonIdentityWorks()
    {
        string id = WindowsLogonSession.GetCurrentId();
        Assert(
            id.Length == 17 && id[8] == ':' &&
            id.Where(character => character != ':').All(Uri.IsHexDigit),
            $"Unexpected Windows logon identity '{id}'.");
        return Task.CompletedTask;
    }

    private static async Task MxcSdkWorksInFreshProcessAsync()
    {
        var start = new ProcessStartInfo(
            Environment.ProcessPath ?? throw new InvalidOperationException("Native driver path is unavailable."))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--sdk-native-only");
        using Process child = Process.Start(start)
            ?? throw new InvalidOperationException("Native SDK child did not start.");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> error = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().ConfigureAwait(false);
        string stdout = await output.ConfigureAwait(false);
        string stderr = await error.ConfigureAwait(false);
        Assert(child.ExitCode == 0, $"Native SDK child failed: {stdout}{stderr}");
        Assert(!stderr.Contains("could not register the native library resolver", StringComparison.Ordinal),
            $"SDK initialization polluted stderr: {stderr}");
    }

    private static async Task MxcSdkWorksAsync()
    {
        MxcRuntimeLocation runtime = MxcRuntimeLocator.Locate();
        MxcBackendProbe probe = await MxcSdkSessionClient.ProbeBackendAsync(
            runtime, CancellationToken.None).ConfigureAwait(false);
        Assert(!string.IsNullOrWhiteSpace(probe.NativeVersion), "The native MXC version was not observed.");
        const string appId = "PFN:OpenClaw.AotSmoke_fixture";
        Microsoft.Mxc.Sdk.V1.ValidationResult provision = Microsoft.Mxc.Sdk.V1.MxcLifecycle.ValidateProvision(
            MxcSdkSessionClient.CreateProvisionRequest(appId));
        Assert(provision.Warnings is not null, "SDK provision validation returned no warning contract.");

        // Validate the frozen legacy ID shape without creating or starting the
        // synthetic account. Dry runs also exercise the real FFI/JSON boundary.
        const string payload =
            """{"version":1,"agentUserName":"openclaw-aot-fixture-not-an-account","appId":"PFN:OpenClaw.AotSmoke_fixture"}""";
        string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = new Microsoft.Mxc.Sdk.V1.ContainerId("iso:" + encoded);
        _ = Microsoft.Mxc.Sdk.V1.MxcLifecycle.ValidateStart(id);
        _ = Microsoft.Mxc.Sdk.V1.MxcLifecycle.ValidateProcess(
            id, new Microsoft.Mxc.Sdk.V1.ExecutionRequest("echo fixture"));
        _ = Microsoft.Mxc.Sdk.V1.MxcLifecycle.ValidateStop(id);
        _ = Microsoft.Mxc.Sdk.V1.MxcLifecycle.ValidateDeprovision(id);
    }

    // Read-only native queries exercise the same interop as guest inspection.
    // A synthetic denial tests reconciliation without modifying any process DACL.
    private static Task WindowsProcessIdentityWorks()
    {
        using Process process = Process.GetCurrentProcess();
        using var handle = SessionProcessQuery.Open(process.Id);
        DateTimeOffset created = SessionProcessQuery.StartTime(handle);
        Assert(!SessionProcessQuery.HasExited(handle), "The running driver was reported as exited.");
        Assert(created == process.StartTime.ToUniversalTime(), "The pinned creation time changed.");
        Assert(string.Equals(SessionProcessQuery.ImagePath(handle), Environment.ProcessPath,
            StringComparison.OrdinalIgnoreCase), "The pinned process image did not match the driver.");
        Assert(WindowsProcessSnapshot.CaptureCreationTimes()[process.Id] == created,
            "The OS process table disagreed with the pinned identity.");

        var request = new SessionInspectRequest
        {
            RequestId = "aot-process-identity",
            ProcessId = process.Id,
            ProcessStartTimeUtc = created
        };
        SessionInspectResult owned = SessionInspector.ReconcileAccessDenied(request, new Win32Exception(5), null);
        Assert(owned.Error is not null, "Access denial discarded a matching process identity.");
        SessionInspectResult reused = SessionInspector.ReconcileAccessDenied(
            request with { ProcessStartTimeUtc = created.AddTicks(-1) }, new Win32Exception(5), null);
        Assert(reused.Error is null && reused.ProcessFound && !reused.StartTimeMatches,
            "OS creation-time mismatch did not permit stale-record recovery.");
        return Task.CompletedTask;
    }

    // Every host start reads package provenance. The driver is unpackaged, so
    // each read must report absence; a native entry point that does not bind
    // would instead throw here, and in a packaged host fail every command.
    private static Task PackageProvenanceReadsBind()
    {
        Assert(PackageIdentity.TryReadProvenance() is null, "An unpackaged driver reported provenance.");
        Assert(
            PackageIdentity.TryReadOrigin("OpenClaw.NotInstalled_1.0.0.0_x64__0000000000000") is null,
            "An uninstalled package reported an origin.");
        Assert(PackageIdentity.TryReadDevelopmentMode() is null, "An unpackaged driver reported a registration mode.");
        Assert(PackageIdentity.TryReadInstallPath() is null, "An unpackaged driver reported an install path.");
        return Task.CompletedTask;
    }

    // The redactor's patterns run non-backtracking, which the regex source
    // generator serves through a runtime-built engine rather than generated
    // code. Every collect-logs run depends on it, so it must run trimmed.
    private static Task DiagnosticsRedactionWorks()
    {
        const string secret = "ghu_verysecretvalue";
        string redacted = DiagnosticsRedactor.Redact(
            $$"""{"apiKey": "{{secret}}"} http://127.0.0.1:18789/#token={{secret}} """ +
            $"OPENAI_API_KEY={secret} Authorization: Bearer {secret}");
        Assert(
            !redacted.Contains(secret, StringComparison.Ordinal),
            $"A credential survived redaction: {redacted}");
        Assert(
            redacted.Split(DiagnosticsRedactor.Placeholder).Length == 5,
            $"Expected four redactions: {redacted}");
        return Task.CompletedTask;
    }

    // The management entrypoint is selected from the native command line. This
    // is the check the JIT suite cannot make, because there the first argument
    // is the test host rather than clawctl.
    private static Task NativeAliasResolvesToControlAsync()
    {
        HostEntrypoint resolved = HostEntrypointResolver.Resolve();
        Assert(
            resolved == HostEntrypoint.Control,
            $"Expected the native alias to resolve to Control but got {resolved}. " +
            "This driver must run as clawctl.exe.");
        return Task.CompletedTask;
    }

    private static async Task BareInvocationPrintsHelpAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync([]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);

        // The root command name comes from native argv[0]; a JIT host would
        // render the test runner's name here instead.
        AssertContains(fixture.Output.ToString(), "clawctl", fixture);
        AssertContains(fixture.Output.ToString(), "setup", fixture);
        AssertContains(fixture.Output.ToString(), "Node.js", fixture);
        fixture.AssertNoInstallationWorkStarted();
        fixture.AssertLogRecordsStartupAndExit();
    }

    private static async Task HelpOptionPrintsHelpAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["--help"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "setup", fixture);
        AssertContains(fixture.Output.ToString(), "--version", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task SetupHelpPrintsCommandHelpAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["setup", "--help"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "clawctl setup", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task GatewayServiceHelpIncludesRestartAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture
            .RunAsync(["gateway-service", "--help"])
            .ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "restart", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task GatewayRepairRequiresConfirmationAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();
        int exitCode = await fixture.RunAsync(["gateway-service", "repair", "--json"]).ConfigureAwait(false);
        AssertExitCode(1, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "gateway-service repair", fixture);
        AssertContains(fixture.Output.ToString(), "--yes", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task CompanionHelpParsesAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int prepare = await fixture.RunAsync(["companion", "prepare", "--help"])
            .ConfigureAwait(false);
        AssertExitCode(0, prepare, fixture);
        AssertContains(fixture.Output.ToString(), "--port", fixture);
        AssertContains(fixture.Output.ToString(), "--check", fixture);
        fixture.Output.GetStringBuilder().Clear();
        int companion = await fixture.RunAsync(["companion", "--help"])
            .ConfigureAwait(false);
        AssertExitCode(0, companion, fixture);
        AssertContains(fixture.Output.ToString(), "prepare", fixture);
        AssertNotContains(fixture.Output.ToString(), "devices", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task CompanionFailureNamesCommandAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["companion", "prepare", "--check"])
            .ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        AssertContains(fixture.Error.ToString(), "companion prepare", fixture);
        AssertNotContains(fixture.Error.ToString(), "command:", fixture);
        AssertContains(
            fixture.Error.ToString(),
            "scenario driver never performs installation work",
            fixture);
    }

    private static Task CompanionJsonIsStructured()
    {
        using var output = new StringWriter();
        ClawCtlJson.WriteResult(output, new CompanionPrepareResult(
            0, Port: 19001, Token: "fixture-token"));
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert(root.GetProperty("integration").GetProperty("kind").GetString() == "isolated-session",
            "Companion integration was missing from the native JSON document.");
        Assert(root.GetProperty("companion").GetProperty("token").GetString() == "fixture-token",
            "Companion's prepared agent token was missing from the native JSON document.");

        return Task.CompletedTask;
    }

    private static Task CompanionSnapshotAndPatchAreStructured()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();
        string configPath = Path.Combine(fixture.Root, "agent", ".openclaw", "openclaw.json");
        using JsonDocument gateway = JsonDocument.Parse("{}");
        string snapshot = JsonSerializer.Serialize(
            new CompanionConfigSnapshot(gateway.RootElement, configPath, "initial-hash", false),
            CompanionConfigPatchContext.Default.CompanionConfigSnapshot);
        CompanionConfigPatch? patch = null;
        SessionCompanionConfigResult result = SessionCompanionConfig.Configure(
            new SessionCompanionConfigRequest { RequestId = "aot-snapshot", Port = 19001 },
            configPath, File.WriteAllText,
            (_, path) =>
            {
                patch = JsonSerializer.Deserialize(
                    File.ReadAllText(path), CompanionConfigPatchContext.Default.CompanionConfigPatch);
                Assert(patch is not null && patch.ExpectedHash == "initial-hash" &&
                    patch.ExpectedPath == configPath &&
                    !patch.ExpectedGateway.EnumerateObject().Any(),
                    "The conditional patch lost its snapshot identity.");
                string prepared = JsonSerializer.Serialize(
                    patch, CompanionConfigPatchContext.Default.CompanionConfigPatch);
                using JsonDocument preparedDocument = JsonDocument.Parse(prepared);
                snapshot = JsonSerializer.Serialize(new CompanionConfigSnapshot(
                    preparedDocument.RootElement.GetProperty("gateway"), configPath, "written-hash", true),
                    CompanionConfigPatchContext.Default.CompanionConfigSnapshot);
                return 0;
            },
            _ => (0, snapshot));

        Assert(patch is not null && result.Port == 19001 && result.Token == patch.Gateway.Auth.Token,
            "The prepared result did not survive the snapshot/patch round trip.");
        Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(configPath)!).Any(),
            "The temporary credential patch was not removed.");
        return Task.CompletedTask;
    }

    private static async Task CompletionHelpPrintsCommandHelpAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["completion", "--help"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "clawctl completion", fixture);
        AssertContains(fixture.Output.ToString(), "--install", fixture);
        AssertContains(fixture.Output.ToString(), "--uninstall", fixture);
        AssertContains(fixture.Output.ToString(), "--profile", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task PowerShellHelpIncludesExecutionModesAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["pwsh", "--help"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "--command", fixture);
        AssertContains(fixture.Output.ToString(), "--file", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    // This driver's assembly version is 9.9.9.9. The library's built-in action
    // reports the entry assembly, so if the custom action were ever dropped
    // this scenario would print 9.9.9.9 instead of the baked build identity.
    private static async Task VersionReportsLauncherAssemblyAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();
        string driverVersion = DriverVersion();

        int exitCode = await fixture.RunAsync(["--version"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        string reported = fixture.Output.ToString();
        foreach (string expected in new[]
        {
            ClawCtlBuildMetadata.PackageVersion,
            ClawCtlBuildMetadata.PackageCommit,
            ClawCtlBuildMetadata.PayloadVersion,
            ClawCtlBuildMetadata.PayloadCommit
        })
        {
            Assert(
                reported.Contains(expected, StringComparison.Ordinal),
                $"Expected the version report to contain '{expected}'.");
        }

        Assert(
            !string.Equals(reported.Trim(), driverVersion, StringComparison.Ordinal),
            $"Reported this driver's version '{driverVersion}' instead of the launcher's.");
    }

    // The build identity is the one document produced outside the command
    // result path, and it adds a type to the serializer context. Source
    // generation has to cover it ahead of time or this returns an empty object.
    private static async Task VersionJsonIsStructuredAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["--version", "--json"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        using JsonDocument document = JsonDocument.Parse(fixture.Output.ToString());
        JsonElement root = document.RootElement;
        Assert(root.GetProperty("ok").GetBoolean(), "The version document reported failure.");
        Assert(
            root.GetProperty("command").GetString() == "version",
            "The version document did not name the version command.");
        Assert(
            root.GetProperty("package").GetProperty("version").GetString() ==
                ClawCtlBuildMetadata.PackageVersion,
            "The version document did not carry the baked package version.");
        Assert(
            root.GetProperty("payload").GetProperty("commit").GetString() ==
                ClawCtlBuildMetadata.PayloadCommit,
            "The version document did not carry the baked payload commit.");
    }

    private static async Task UnknownCommandFailsAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["bogus"]).ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        AssertContains(fixture.Error.ToString(), "bogus", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task CompletionDirectiveSuggestsAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["[suggest:2]", "se"]).ConfigureAwait(false);

        AssertExitCode(0, exitCode, fixture);
        AssertContains(fixture.Output.ToString(), "setup", fixture);
        fixture.AssertNoInstallationWorkStarted();
    }

    private static async Task SetupReportsReadinessAsync()
    {
        using Fixture fixture = await Fixture
            .CreateWithApplicationAsync(allowInstallationWork: true)
            .ConfigureAwait(false);

        int exitCode = await fixture.RunAsync(["setup"]).ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        string error = FlattenRendered(fixture.Error.ToString());
        AssertContains(
            error,
            "not running from its installed package",
            fixture);
        AssertContains(error, "newer version of Windows", fixture);
        AssertContains(error, "clawctl collect-logs", fixture);

        // The attempted requirement check is visible on standard error, and
        // standard output stays empty when the support check refuses.
        Assert(
            fixture.Error.ToString().Contains(
                "Checking isolated-session support.",
                StringComparison.Ordinal),
            "The failed support check was not narrated on standard error.");
        Assert(
            fixture.Output.ToString().Length == 0,
            "A failed support check wrote to standard output.");
        fixture.AssertLogRecordsStartupAndExit();
        Assert(
            File.Exists(fixture.EntryPoint),
            "The readiness check removed or replaced the fixture entry point.");
    }

    private static async Task JsonFailureIsStructuredAsync()
    {
        foreach (string action in new[] { "start", "stop" })
        {
            using Fixture fixture = Fixture.CreateWithoutApplication();
            int exitCode = await fixture.RunAsync(
                ["gateway-service", action, action == "start" ? "--attempt-id" : "--if-attempt-id", "invalid", "--json"])
                .ConfigureAwait(false);
            AssertExitCode(1, exitCode, fixture);
            Assert((fixture.Output.ToString() + fixture.Error.ToString())
                .Contains("lowercase GUID", StringComparison.Ordinal),
                "The native attempt option did not reject malformed correlation data.");
        }
        foreach (string command in new[] { "setup", "status" })
        {
            using Fixture fixture = Fixture.CreateWithoutApplication();

            int exitCode = await fixture.RunAsync([command, "--json"]).ConfigureAwait(false);

            AssertExitCode(1, exitCode, fixture);
            using JsonDocument document = JsonDocument.Parse(fixture.Output.ToString());
            JsonElement root = document.RootElement;
            Assert(!root.GetProperty("ok").GetBoolean(), "The JSON failure reported success.");
            Assert(
                root.GetProperty("schemaVersion").GetInt32() == 1,
                "The JSON failure did not report schema version 1.");
            Assert(
                root.GetProperty("error").GetProperty("type").GetString() == "cli_error",
                "The JSON failure did not use the cli_error envelope.");
            Assert(root.GetProperty("command").GetString() == command,
                "The JSON failure lost the selected command.");
            Assert(root.GetProperty("integration").GetProperty("kind").GetString() == "isolated-session" &&
                root.GetProperty("integration").GetProperty("version").GetInt32() == 1,
                "The JSON failure hid the package's isolated-session capability.");
            Assert(!root.TryGetProperty("session", out _) && !root.TryGetProperty("companion", out _),
                "The JSON failure fabricated session readiness or Companion credentials.");
        }
    }

    // Spectre.Console composes the renderables; this proves the composition,
    // the ANSI writer, and the no-colour writer all survive trimming and
    // ahead-of-time compilation, and that the two stay textually identical.
    private static Task SpectreOutputRenders()
    {
        var result = new SetupCommandResult(
            0,
            @"C:\package\app",
            "24.20.0",
            new GatewayPersistenceInstallResult(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "ready",
                Changed: true),
            SessionReady: true,
            RuntimeLocation: SetupRuntimeLocation.IsolatedSession);

        using var colored = new StringWriter();
        using var plain = new StringWriter();
        ClawCtlConsole.WriteResult(colored, result, useColor: true);
        ClawCtlConsole.WriteResult(plain, result);

        string coloredText = colored.ToString();
        Assert(
            coloredText.Contains('\u001b', StringComparison.Ordinal),
            "Spectre did not emit an ANSI color sequence.");
        Assert(
            !plain.ToString().Contains('\u001b', StringComparison.Ordinal),
            "The plain renderer leaked an ANSI color sequence.");
        Assert(
            StripAnsi(coloredText) == plain.ToString(),
            "Colored output did not match plain output once ANSI was stripped.");

        using var failure = new StringWriter();
        ClawCtlConsole.WriteUnexpectedFailure(failure, "setup", "no package identity.");
        Assert(
            failure.ToString().Contains("no package identity.", StringComparison.Ordinal),
            "The note callout did not render its message.");

        using var hint = new StringWriter();
        ClawCtlConsole.WriteGatewayHint(
            hint,
            useColor: true,
            useUnicode: true);
        string visibleHint = StripAnsi(hint.ToString());
        Assert(
            visibleHint.Contains("\U0001f980 Hint:", StringComparison.Ordinal) &&
            visibleHint.Contains(
                "Run clawctl gateway-service start",
                StringComparison.Ordinal) &&
            !visibleHint.Contains(
                "'clawctl gateway-service start'",
                StringComparison.Ordinal),
            "The colored gateway hint lost its branding or command formatting.");

        using var readinessJson = new StringWriter();
        ClawCtlJson.WriteResult(
            readinessJson,
            new GatewayCommandResult(
                "status",
                GatewayState.NotStarted,
                "No gateway has been started.",
                null,
                0,
                Readiness: new AgentConfigReadinessStatus(
                    AgentConfigReadinessState.StartupEligible)));
        using JsonDocument readinessDocument =
            JsonDocument.Parse(readinessJson.ToString());
        Assert(
            readinessDocument.RootElement
                .GetProperty("gateway")
                .GetProperty("readiness")
                .GetProperty("state")
                .GetString() == "startup-eligible",
            "The readiness JSON projection did not survive NativeAOT.");
        return Task.CompletedTask;
    }

    // Spectre's live displays and the generic progress plumbing are the parts
    // most likely to depend on something trimming removes, and narration only
    // ever runs on a real start, which no unit test performs end to end.
    private static async Task GatewayNarrationRenders()
    {
        using var narrated = new StringWriter();
        int value = await ClawCtlConsole.NarrateAsync(
            narrated,
            useColor: false,
            narrate: true,
            GatewayStartProgress.Initial,
            progress =>
            {
                progress.Report(new GatewayStartProgress(
                    GatewayStartStage.WaitingForListener,
                    "Waiting for the gateway to start listening."));
                return Task.FromResult(42);
            }).ConfigureAwait(false);

        Assert(value == 42, "Narration did not return the operation's result.");
        Assert(
            narrated.ToString().Contains("start listening", StringComparison.Ordinal),
            "Narration did not report its stage.");

        using var silent = new StringWriter();
        await ClawCtlConsole.NarrateAsync(
            silent,
            useColor: false,
            narrate: false,
            GatewayStartProgress.Initial,
            progress =>
            {
                progress.Report(new GatewayStartProgress(
                    GatewayStartStage.Launching,
                    "Launching the gateway."));
                return Task.FromResult(0);
            }).ConfigureAwait(false);

        Assert(
            silent.ToString().Length == 0,
            "Narration wrote output when it was turned off.");

        using var result = new StringWriter();
        ClawCtlConsole.WriteResult(result, new GatewayCommandResult(
            "start",
            GatewayState.Running,
            "The gateway is running on port 18789.",
            null,
            0,
            18789,
            "http://127.0.0.1:18789/"));
        Assert(
            result.ToString().Contains("http://127.0.0.1:18789/", StringComparison.Ordinal),
            "The gateway result did not report its URL.");
    }

    private static Task PendingGatewayJsonIsStructured()
    {
        const string attemptId = "1234567890abcdef1234567890abcdef";
        foreach (string action in new[] { "start", "restart", "status" })
        {
            using var output = new StringWriter();
            ClawCtlJson.WriteResult(output, new GatewayCommandResult(
                action,
                GatewayState.Starting,
                "The supervised gateway launch was accepted.",
                null,
                0,
                Launch: new GatewayLaunchReceipt(attemptId, action == "status" ? null : "created")));
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            JsonElement root = document.RootElement;
            JsonElement gateway = root.GetProperty("gateway");
            Assert(root.GetProperty("ok").GetBoolean(), "An accepted launch was reported as failed.");
            Assert(root.GetProperty("schemaVersion").GetInt32() == 1, "The JSON schema version changed.");
            Assert(root.GetProperty("integration").GetProperty("gatewayLaunch").GetProperty("version").GetInt32() == 1,
                "The launch-attempt capability was trimmed.");
            Assert(gateway.GetProperty("launch").GetProperty("attemptId").GetString() == attemptId &&
                gateway.GetProperty("launch").GetProperty("version").GetInt32() == 1,
                "The durable launch receipt was trimmed.");
            Assert(root.GetProperty("command").GetString() == $"gateway-service {action}",
                "The accepted launch lost its command identity.");
            Assert(gateway.GetProperty("state").GetString() == "starting",
                "The pending gateway state did not survive NativeAOT.");
            Assert(!gateway.TryGetProperty("port", out _) &&
                !gateway.TryGetProperty("url", out _) &&
                !gateway.TryGetProperty("ownership", out _) &&
                !root.TryGetProperty("error", out _),
                "Pending acceptance claimed readiness or reported an error.");
        }

        using var statusOutput = new StringWriter();
        ClawCtlJson.WriteResult(statusOutput, new StatusCommandResult(
            new SessionStatus(SessionAvailability.Running, null, null, null),
            new GatewayStatusReport(
                GatewayState.Starting,
                new GatewayRecord { Port = 18789, AttemptId = attemptId },
                "The supervised gateway launch is still starting."),
            new GatewayPersistenceStatus(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "Recovery is configured."),
            null));
        using JsonDocument statusDocument = JsonDocument.Parse(statusOutput.ToString());
        JsonElement statusRoot = statusDocument.RootElement;
        JsonElement statusGateway = statusRoot.GetProperty("gateway");
        Assert(statusRoot.GetProperty("ok").GetBoolean(), "Starting made overall status fail.");
        Assert(statusGateway.GetProperty("state").GetString() == "starting",
            "Overall status lost the pending launch.");
        Assert(!statusGateway.TryGetProperty("port", out _) &&
            !statusGateway.TryGetProperty("ownership", out _),
            "Overall status exposed a configured port or ownership as readiness.");
        Assert(statusGateway.GetProperty("launch").GetProperty("attemptId").GetString() == attemptId,
            "Overall status lost the attempt correlation.");

        using var refusedOutput = new StringWriter();
        ClawCtlJson.WriteResult(refusedOutput, new GatewayCommandResult(
            "stop", GatewayState.Unknown, "Launch replaced.", null, 1,
            Launch: new GatewayLaunchReceipt(attemptId, StopOutcome: "refused", Refusal: "attempt-mismatch")));
        using JsonDocument refusal = JsonDocument.Parse(refusedOutput.ToString());
        Assert(!refusal.RootElement.GetProperty("ok").GetBoolean() &&
            refusal.RootElement.GetProperty("error").GetProperty("type").GetString() == "launch_ownership_refused" &&
            refusal.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("stopOutcome").GetString() == "refused",
            "Conditional stop lost its refusal contract.");

        var supervisor = new SessionSupervisorStatus
        {
            RequestId = attemptId,
            ProcessId = 123,
            ProcessStartTimeUtc = DateTimeOffset.UnixEpoch,
            HelperPath = @"C:\fixture\helper.exe"
        };
        Assert(SessionInspectProtocol.ReadStatus(SessionInspectProtocol.SerializeStatus(supervisor)) == supervisor,
            "The supervisor launch receipt did not round-trip.");
        return Task.CompletedTask;
    }

    private static string StripAnsi(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] != '\u001b')
            {
                builder.Append(value[index]);
                continue;
            }

            while (index < value.Length && value[index] != 'm')
            {
                index++;
            }
        }

        return builder.ToString();
    }

    // The operational error boundary is part of startup, not of the parser.
    // It directs users to the diagnostics command instead of exposing an
    // implementation-specific log path.
    private static async Task MissingApplicationReportsAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();

        int exitCode = await fixture.RunAsync(["setup"]).ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        AssertContains(fixture.Error.ToString(), "clawctl collect-logs", fixture);
        Assert(
            !fixture.Output.ToString().Contains("package is ready", StringComparison.Ordinal),
            "A failed readiness check still reported success.");
        fixture.AssertLogRecordsStartupAndExit();
    }

    // The agent entrypoint must never consult System.CommandLine. These tokens
    // are all meaningful to the clawctl parser, so if the parser ever saw them
    // this scenario would render help and exit zero.
    private static async Task AgentNeverParsesItsArgumentsAsync()
    {
        string[] arguments =
            ["--help", "--version", "--", "@response.rsp", "[suggest:1]", "", "a b"];
        using Fixture fixture = Fixture.CreateWithoutApplication(HostEntrypoint.Agent);

        int exitCode = await fixture.RunAsync(arguments).ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        Assert(
            fixture.Output.ToString().Length == 0,
            "The agent entrypoint rendered clawctl output for forwarded arguments.");
        AssertContains(fixture.Error.ToString(), fixture.LogPath, fixture);
        fixture.AssertLogRecordsStartupAndExit();
    }

    private static async Task FirstAgentLaunchProvisionsAsync()
    {
        using Fixture fixture = await Fixture.CreateAgentFixtureAsync().ConfigureAwait(false);
        string[] arguments = ["gateway", "run", "--port", "12345", "--", "a b"];

        int exitCode = await fixture.RunAsync(arguments).ConfigureAwait(false);

        AssertExitCode(7, exitCode, fixture);
        Assert(
            arguments.SequenceEqual(fixture.ForwardedArguments),
            "The agent launch did not preserve the exact argument vector.");
        fixture.AssertSetupCompleted();
        AssertContains(fixture.Error.ToString(), "Setting up OpenClaw", fixture);
        Assert(
            !fixture.Output.ToString().Contains("Setting up OpenClaw", StringComparison.Ordinal),
            "Setup narration leaked to standard output.");
    }

    private static async Task PreparedAgentLaunchIsQuietAsync()
    {
        using Fixture fixture = await Fixture.CreateAgentFixtureAsync().ConfigureAwait(false);

        AssertExitCode(7, await fixture.RunAsync(["status"]).ConfigureAwait(false), fixture);
        fixture.ClearOutput();

        AssertExitCode(7, await fixture.RunAsync(["status"]).ConfigureAwait(false), fixture);
        Assert(
            !fixture.Error.ToString().Contains("Setting up OpenClaw", StringComparison.Ordinal),
            "An already prepared agent launch narrated setup.");
        Assert(
            string.IsNullOrEmpty(fixture.Output.ToString()),
            "Host narration wrote to the child-owned standard output.");
    }

    private static async Task AutomaticSetupOptOutPreservesFailureAsync()
    {
        using Fixture fixture = await Fixture.CreateAgentFixtureAsync().ConfigureAwait(false);

        int exitCode = await fixture.RunAsync(
            ["status"],
            name => name == OpenClawRuntimeEnvironment.AutoSetupVariable ? "0" : null)
            .ConfigureAwait(false);

        AssertExitCode(1, exitCode, fixture);
        AssertContains(fixture.Error.ToString(), "clawctl setup", fixture);
        fixture.AssertNoSetupWorkOccurred();
        Assert(
            string.IsNullOrEmpty(fixture.Output.ToString()),
            "The missing-setup failure wrote to standard output.");
    }

    private static async Task GatewayStartOptOutWritesHintAsync()
    {
        using Fixture fixture = Fixture.CreateWithoutApplication();
        bool started = false;
        var guidance = new AgentGatewayGuidance(
            new NamedSessionLock(Path.Combine(fixture.Root, "gateway-guidance-lock")),
            _ => Task.FromResult(new SessionConfigReadinessResult
            {
                State = SessionConfigReadinessState.StartupEligible,
                Reason = SessionConfigReadinessReason.GatewayModeLocal
            }),
            _ => Task.FromResult(new GatewayStatusReport(
                GatewayState.NotStarted,
                null,
                "The gateway has not been started.")),
            new GatewayGuidanceStateStore(Path.Combine(fixture.Root, "gateway-guidance.json")),
            () => "fixture-logon",
            _ => { },
            writeHint: writer => writer.WriteLine(AgentGatewayGuidance.Hint),
            startGateway: (_, _) =>
            {
                started = true;
                throw new InvalidOperationException("Gateway start must be suppressed.");
            },
            readEnvironmentVariable: name =>
                name == OpenClawRuntimeEnvironment.AutoGatewayStartVariable ? "0" : null);

        await guidance.EvaluateAsync(0, interactive: true, fixture.Error).ConfigureAwait(false);

        Assert(!started, "Gateway start ran despite the opt-out.");
        AssertContains(fixture.Error.ToString(), "clawctl gateway-service start", fixture);
        Assert(
            string.IsNullOrEmpty(fixture.Output.ToString()),
            "Gateway guidance wrote to the child-owned standard output.");
    }

    private static string LauncherVersion() =>
        typeof(HostStartup).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static string FlattenRendered(string value) =>
        string.Join(' ', value.Replace('|', ' ').Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));

    private static string DriverVersion() =>
        typeof(SmokeProgram).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static void AssertExitCode(int expected, int actual, Fixture fixture)
    {
        Assert(
            expected == actual,
            $"Expected exit code {expected} but got {actual}." +
            $"{Environment.NewLine}stdout: {fixture.Output}" +
            $"{Environment.NewLine}stderr: {fixture.Error}");
    }

    private static void AssertContains(string haystack, string needle, Fixture fixture)
    {
        Assert(
            haystack.Contains(needle, StringComparison.Ordinal),
            $"Expected to find '{needle}'." +
            $"{Environment.NewLine}stdout: {fixture.Output}" +
            $"{Environment.NewLine}stderr: {fixture.Error}");
    }

    private static void AssertNotContains(string haystack, string needle, Fixture fixture)
    {
        Assert(
            !haystack.Contains(needle, StringComparison.Ordinal),
            $"Expected not to find '{needle}'." +
            $"{Environment.NewLine}stdout: {fixture.Output}" +
            $"{Environment.NewLine}stderr: {fixture.Error}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task<TException> CaptureExceptionAsync<TException>(
        Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException exception)
        {
            return exception;
        }

        throw new InvalidOperationException(
            $"Expected {typeof(TException).Name} but the operation completed successfully.");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly HostEntrypoint _entrypoint;
        private readonly WorkTrackingLifecycle? _lifecycle;
        private readonly AgentLifecycle? _agentLifecycle;

        private Fixture(
            string root,
            HostEntrypoint entrypoint,
            bool allowInstallationWork,
            AgentLifecycle? agentLifecycle = null)
        {
            Root = root;
            _entrypoint = entrypoint;
            _lifecycle = allowInstallationWork ? null : new WorkTrackingLifecycle();
            _agentLifecycle = agentLifecycle;
            LogPath = Path.Combine(root, "diagnostics", "openclaw.log");
            ApplicationDirectory = Path.Combine(root, "app");
            EntryPoint = Path.Combine(ApplicationDirectory, "openclaw.mjs");
        }

        public string Root { get; }

        public string LogPath { get; }

        public string ApplicationDirectory { get; }

        public string EntryPoint { get; }

        public StringWriter Output { get; } = new();

        public StringWriter Error { get; } = new();

        public static Fixture CreateWithoutApplication(
            HostEntrypoint entrypoint = HostEntrypoint.Control) =>
            new(CreateRoot(), entrypoint, allowInstallationWork: false);

        // Scenarios that must reach the production support check opt in; every
        // other scenario gets a lifecycle that refuses to do real work.
        public static async Task<Fixture> CreateWithApplicationAsync(
            HostEntrypoint entrypoint = HostEntrypoint.Control,
            bool allowInstallationWork = false)
        {
            Fixture fixture = new(CreateRoot(), entrypoint, allowInstallationWork);
            Directory.CreateDirectory(fixture.ApplicationDirectory);
            await File.WriteAllTextAsync(fixture.EntryPoint, "console.log('fixture');")
                .ConfigureAwait(false);
            return fixture;
        }

        public static async Task<Fixture> CreateAgentFixtureAsync()
        {
            string root = CreateRoot();
            AgentLifecycle lifecycle = await AgentLifecycle.CreateAsync(root).ConfigureAwait(false);
            return new Fixture(root, HostEntrypoint.Agent, allowInstallationWork: true, lifecycle);
        }

        public async Task<int> RunAsync(
            string[] args,
            Func<string, string?>? readEnvironmentVariable = null,
            Func<HostOptions, HostEnvironment>? readEnvironment = null)
        {
            HostStartup startup = new()
            {
                Entrypoint = _entrypoint,
                CreateDiagnostics = () => HostDiagnosticLog.Create(LogPath),
                BaseDirectory = Root,
                ArchiveDirectory = Path.Combine(Root, "archives"),
                Output = Output,
                Error = Error,
                InstallationLifecycle =
                    _agentLifecycle ??
                    _lifecycle ??
                    (IInstallationLifecycle)InstallationLifecycle.Production,
                ReadEnvironmentVariable = readEnvironmentVariable ?? (_ => null),
                ReadEnvironment = readEnvironment,
                ProbeReadiness = _agentLifecycle is null
                    ? null
                    : _ => Task.FromResult(new MxcReadinessReport(
                        "fixture",
                        null,
                        null,
                        MxcHostSupport.Supported,
                        null,
                        MxcSupportEvidence.BackendProbe)),
                GetPackageFamilyName =
                    _agentLifecycle is null
                        ? null
                        : () => _agentLifecycle.Runtime.Paths.PackageFamilyName,
                IsInteractive = _agentLifecycle is null ? null : () => false
            };

            return await LauncherProgram.RunAsync(args, startup).ConfigureAwait(false);
        }

        public IReadOnlyList<string> ForwardedArguments =>
            _agentLifecycle?.ForwardedArguments ?? [];

        public void ClearOutput()
        {
            Output.GetStringBuilder().Clear();
            Error.GetStringBuilder().Clear();
        }

        public void AssertSetupCompleted()
        {
            AgentLifecycle lifecycle = _agentLifecycle ??
                throw new InvalidOperationException("The fixture has no agent lifecycle.");
            Assert(
                lifecycle.Runtime.SetupState.Read(lifecycle.Runtime.ApplicationId).Record?.Phase ==
                    SetupPhase.Ready,
                "Implicit setup did not write the fixture setup marker.");
            Assert(
                lifecycle.RecoveryInstalls == 1,
                "Implicit setup did not perform exactly one fixture recovery install.");
        }

        public void AssertNoSetupWorkOccurred()
        {
            AgentLifecycle lifecycle = _agentLifecycle ??
                throw new InvalidOperationException("The fixture has no agent lifecycle.");
            Assert(
                lifecycle.Runtime.SetupState.Read(lifecycle.Runtime.ApplicationId).Record is null,
                "Automatic setup opt-out wrote a setup marker.");
            Assert(lifecycle.RecoveryInstalls == 0, "Automatic setup opt-out installed recovery.");
            Assert(lifecycle.Backend.Calls.Count == 0, "Automatic setup opt-out used the session backend.");
        }

        public void AssertNoInstallationWorkStarted() =>
            Assert(
                _lifecycle is not null && !_lifecycle.WorkStarted,
                "Installation work ran for an invocation that must not start it.");

        public void AssertLogRecordsStartupAndExit()
        {
            Assert(File.Exists(LogPath), $"No diagnostic log was written at '{LogPath}'.");
            string log = File.ReadAllText(LogPath);
            Assert(
                log.Contains("Host started", StringComparison.Ordinal),
                "The diagnostic log has no startup record.");
            Assert(
                log.Contains("Host exiting", StringComparison.Ordinal),
                "The diagnostic log has no exit record.");
        }

        public void Dispose()
        {
            Output.Dispose();
            Error.Dispose();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }

        private sealed class AgentLifecycle : IInstallationLifecycle
        {
            private AgentLifecycle(
                SessionRuntime runtime,
                FixtureMxcSessionClient backend,
                string nodeArchivePath)
            {
                Runtime = runtime;
                Backend = backend;
                NodeArchivePath = nodeArchivePath;
            }

            public SessionRuntime Runtime { get; }

            public FixtureMxcSessionClient Backend { get; }

            public string NodeArchivePath { get; }

            public int RecoveryInstalls { get; private set; }

            public IReadOnlyList<string> ForwardedArguments { get; private set; } = [];

            public static async Task<AgentLifecycle> CreateAsync(string root)
            {
                string applicationDirectory = Path.Combine(root, "app");
                Directory.CreateDirectory(applicationDirectory);
                await File.WriteAllTextAsync(
                    Path.Combine(applicationDirectory, "openclaw.mjs"),
                    "console.log('fixture');").ConfigureAwait(false);

                string runtimeDirectory = Path.Combine(root, "runtime");
                Directory.CreateDirectory(runtimeDirectory);
                string nodeArchivePath = Path.Combine(
                    runtimeDirectory,
                    "node-v24.20.0-win-x64.zip");
                await File.WriteAllTextAsync(nodeArchivePath, "fixture").ConfigureAwait(false);

                string baseDirectory = Path.Combine(root, "base");
                string helperPath = SessionRuntime.ResolveHelperPath(baseDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
                await File.WriteAllTextAsync(helperPath, "fixture").ConfigureAwait(false);

                string workspace = Path.Combine(root, "workspace");
                Directory.CreateDirectory(workspace);
                var backend = new FixtureMxcSessionClient
                {
                    Metadata = new MxcProvisionMetadata(
                        "agent_1",
                        "S-1-5-21-0-0-0-1001",
                        workspace)
                };
                SessionRuntime runtime = SessionRuntime.Create(
                    HostPaths.ForRoot(
                        Path.Combine(root, "state"),
                        "OpenClaw.Gateway_aot-smoke"),
                    () => throw new InvalidOperationException(
                        "The fixture backend must be supplied."),
                    baseDirectory,
                    _ => { },
                    backend);
                var lifecycle = new AgentLifecycle(runtime, backend, nodeArchivePath);
                backend.ExecuteBehavior = lifecycle.HandleExecutionAsync;
                return lifecycle;
            }

            public SessionRuntime CreateRuntime(Action<string> log) => Runtime;

            public Task<GatewayPersistenceInstallResult> InstallRecoveryAsync(
                Action<string> log,
                CancellationToken cancellationToken)
            {
                RecoveryInstalls++;
                return Task.FromResult(new GatewayPersistenceInstallResult(
                    GatewayPersistenceState.Ready,
                    GatewayPersistenceLane.TaskScheduler,
                    "Fixture recovery is configured.",
                    Changed: true));
            }

            public Task EnsureSessionSupportedAsync(
                Action<string> log,
                CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public PackageRuntimeMetadata ValidatePackageRuntime(
                HostOptions options,
                SessionRuntime sessionRuntime) =>
                throw new NotSupportedException();

            public ISessionLockHandle AcquireLifecycleLock(SessionRuntime sessionRuntime) =>
                throw new NotSupportedException();

            public Task<TeardownResult> TeardownAsync(
                HostOptions options,
                SessionRuntime sessionRuntime,
                Action<string> log,
                bool lockAlreadyHeld,
                CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public IInstallationStateCleaner CreateStateCleaner(SessionRuntime sessionRuntime) =>
                throw new NotSupportedException();

            public Task<GatewayPersistenceStatus> GetRecoveryStatusAsync(
                Action<string> log,
                CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            private Task<MxcExecutionResult> HandleExecutionAsync(MxcExecutionRequest request)
            {
                string workspace = Backend.Metadata!.EphemeralWorkspacePath;
                string[] runtimeRequests = Directory.GetFiles(workspace, "runtime-*.json");
                if (runtimeRequests.Length > 0)
                {
                    string requestPath = runtimeRequests.Single();
                    SessionRuntimeInstallRequest runtimeRequest = SessionRuntimeProtocol.ReadRequest(
                        File.ReadAllText(requestPath));
                    File.WriteAllText(
                        SessionLaunchProtocol.ResultPathFor(requestPath),
                        SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
                        {
                            RequestId = runtimeRequest.RequestId,
                            ExecutablePath = Path.Combine(workspace, "node.exe"),
                            Version = "24.20.0",
                            ArchiveName = Path.GetFileName(NodeArchivePath)
                        }));
                    return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
                }

                string[] launchRequests = Directory.GetFiles(workspace, "launch-*.json");
                if (launchRequests.Length > 0)
                {
                    string requestPath = launchRequests.Single();
                    SessionLaunchRequest launchRequest = SessionLaunchProtocol.ReadRequest(
                        File.ReadAllText(requestPath));
                    ForwardedArguments = launchRequest.Arguments is null
                        ? []
                        : [.. launchRequest.Arguments.Skip(1)];
                    File.WriteAllText(
                        SessionLaunchProtocol.ResultPathFor(requestPath),
                        SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                        {
                            RequestId = launchRequest.RequestId,
                            Launched = true,
                            ExitCode = 7
                        }));
                    return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
                }

                string readinessPath = Directory
                    .GetFiles(workspace, "config-readiness-*.json")
                    .Single();
                SessionConfigReadinessRequest readinessRequest =
                    SessionConfigReadinessProtocol.ReadRequest(File.ReadAllText(readinessPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(readinessPath),
                    SessionConfigReadinessProtocol.SerializeResult(new SessionConfigReadinessResult
                    {
                        RequestId = readinessRequest.RequestId,
                        State = SessionConfigReadinessState.Absent,
                        Reason = SessionConfigReadinessReason.ConfigFileMissing
                    }));
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }
        }

        private sealed class FixtureMxcSessionClient : IMxcSessionClient
        {
            private int _provisionCount;

            public List<string> Calls { get; } = [];

            public MxcProvisionMetadata? Metadata { get; init; }

            public Func<MxcExecutionRequest, Task<MxcExecutionResult>>? ExecuteBehavior { get; set; }

            public Task<MxcProvisionResult> ProvisionAsync(
                MxcProvisionRequest request,
                CancellationToken cancellationToken)
            {
                Calls.Add("provision");
                _provisionCount++;
                return Task.FromResult(new MxcProvisionResult(
                    MxcSandboxId.Parse($"iso:fixture{_provisionCount}"),
                    Metadata));
            }

            public Task StartAsync(
                MxcSandboxId sandboxId,
                CancellationToken cancellationToken)
            {
                Calls.Add("start");
                return Task.CompletedTask;
            }

            public Task<MxcExecutionResult> ExecuteAsync(
                MxcSandboxId sandboxId,
                MxcExecutionRequest request,
                CancellationToken cancellationToken)
            {
                Calls.Add("execute");
                return ExecuteBehavior is null
                    ? Task.FromException<MxcExecutionResult>(
                        new InvalidOperationException("Fixture execution is not configured."))
                    : ExecuteBehavior(request);
            }

            public Task<int> ExecuteAttachedAsync(
                MxcSandboxId sandboxId,
                MxcExecutionRequest request,
                CancellationToken cancellationToken) =>
                ExecuteAttachedCoreAsync(request);

            private async Task<int> ExecuteAttachedCoreAsync(MxcExecutionRequest request)
            {
                Calls.Add("execute-attached");
                if (ExecuteBehavior is null)
                {
                    throw new InvalidOperationException("Fixture execution is not configured.");
                }

                MxcExecutionResult result = await ExecuteBehavior(request).ConfigureAwait(false);
                return result.ExitCode;
            }

            public Task StopAsync(
                MxcSandboxId sandboxId,
                CancellationToken cancellationToken) => Task.CompletedTask;

            public Task DeprovisionAsync(
                MxcSandboxId sandboxId,
                CancellationToken cancellationToken) => Task.CompletedTask;
        }

        // Records whether the command reached real installation work, and
        // refuses to perform any. Help, version, rejected input, and a missing
        // application must all fail or finish before touching this.
        private sealed class WorkTrackingLifecycle : IInstallationLifecycle
        {
            public bool WorkStarted { get; private set; }

            private InvalidOperationException Started()
            {
                WorkStarted = true;
                return new InvalidOperationException(
                    "The scenario driver never performs installation work.");
            }

            public SessionRuntime CreateRuntime(Action<string> log) => throw Started();

            public Task EnsureSessionSupportedAsync(
                Action<string> log,
                CancellationToken cancellationToken) =>
                throw Started();

            public PackageRuntimeMetadata ValidatePackageRuntime(
                HostOptions options,
                SessionRuntime sessionRuntime) => throw Started();

            public ISessionLockHandle AcquireLifecycleLock(SessionRuntime sessionRuntime) =>
                throw Started();

            public Task<TeardownResult> TeardownAsync(
                HostOptions options,
                SessionRuntime sessionRuntime,
                Action<string> log,
                bool lockAlreadyHeld,
                CancellationToken cancellationToken) => throw Started();

            public IInstallationStateCleaner CreateStateCleaner(
                SessionRuntime sessionRuntime) => throw Started();

            public Task<GatewayPersistenceInstallResult> InstallRecoveryAsync(
                Action<string> log,
                CancellationToken cancellationToken) => throw Started();

            public Task<GatewayPersistenceStatus> GetRecoveryStatusAsync(
                Action<string> log,
                CancellationToken cancellationToken) => throw Started();
        }

        private static string CreateRoot()
        {
            // Scenario state lives under the driver's own output directory
            // rather than %TEMP%. The gate script publishes into a directory it
            // owns and deletes, so this stays isolated without reading an
            // environment variable a caller could point somewhere else.
            string path = Path.Combine(
                AppContext.BaseDirectory,
                "scenarios",
                $"clawctl-aot-scenario-{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }
    }
}
