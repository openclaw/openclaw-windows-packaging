using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RecoveryDiagnosticLog = OpenClaw.GatewayRecovery.HostDiagnosticLog;

namespace OpenClaw.Launcher.Tests;

public sealed class HostDiagnosticLogTests : IDisposable
{
    private readonly string _testDirectory = TestDirectory.Create();

    [Fact]
    public void WritePersistsTimestampedProcessDiagnostics()
    {
        string path = Path.Combine(_testDirectory, "logs", "host.log");

        using (HostDiagnosticLog log = HostDiagnosticLog.Create(path))
        {
            log.Write("Installing payload.");
        }

        string content = File.ReadAllText(path);
        Assert.Contains($"pid={Environment.ProcessId}", content, StringComparison.Ordinal);
        Assert.Contains("Installing payload.", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ConcurrentInvocationsSerializeCompleteLogRecords()
    {
        string path = Path.Combine(_testDirectory, "logs", "host.log");

        using HostDiagnosticLog first = HostDiagnosticLog.Create(path);
        using HostDiagnosticLog second = HostDiagnosticLog.Create(path);
        Parallel.Invoke(
            () =>
            {
                for (int index = 0; index < 100; index++)
                {
                    first.Write($"First invocation {index}.");
                }
            },
            () =>
            {
                for (int index = 0; index < 100; index++)
                {
                    second.Write($"Second invocation {index}.");
                }
            });

        string[] lines = File.ReadAllLines(path);
        Assert.Equal(200, lines.Length);
        Assert.All(lines, line => Assert.Contains(" invocation ", line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task LauncherAndRecoveryWaitForAnotherProcessToReleaseTheLog()
    {
        string path = Path.Combine(_testDirectory, "logs", "host.log");
        using HostDiagnosticLog launcher = HostDiagnosticLog.Create(path);
        using RecoveryDiagnosticLog recovery = RecoveryDiagnosticLog.Create(path);
        string suffix = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

        using Process holder = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh.exe",
            ArgumentList =
            {
                "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                """
                $ErrorActionPreference = 'Stop'
                $mutex = [Threading.Mutex]::OpenExisting([Console]::ReadLine())
                if (-not $mutex.WaitOne(0)) { throw 'Log mutex already held' }
                try {
                    [Console]::WriteLine('locked')
                    [void][Console]::ReadLine()
                } finally {
                    $mutex.ReleaseMutex()
                    $mutex.Dispose()
                }
                """
            },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Unable to start the log mutex holder.");

        TimeSpan timeout = TimeSpan.FromSeconds(30);
        try
        {
            holder.StandardInput.WriteLine($@"Local\OpenClawGatewayMSIX.Log.{suffix}");
            string? ready = await holder.StandardOutput.ReadLineAsync().WaitAsync(timeout).ConfigureAwait(true);
            Assert.Equal("locked", ready);
            Action<string>[] writers = [launcher.Write, recovery.Write];
            Parallel.ForEach(writers, write =>
            {
                IOException error = Assert.Throws<IOException>(() => write("Blocked."));
                Assert.Equal("Timed out waiting to append to the diagnostic log.", error.Message);
            });
            Assert.False(File.Exists(path));
            holder.StandardInput.Close();
            await holder.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(true);
            Assert.Equal(0, holder.ExitCode);
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill();
                await holder.WaitForExitAsync().ConfigureAwait(true);
            }
        }

        launcher.Write("Launcher after release.");
        recovery.Write("Recovery after release.");
        Assert.Collection(File.ReadAllLines(path),
            line => Assert.EndsWith("Launcher after release.", line, StringComparison.Ordinal),
            line => Assert.EndsWith("Recovery after release.", line, StringComparison.Ordinal));
    }

    [Fact]
    public void WriteRecreatesItsDirectoryAfterInstallationCleanup()
    {
        string directory = Path.Combine(_testDirectory, "logs");
        string path = Path.Combine(directory, "host.log");
        using HostDiagnosticLog log = HostDiagnosticLog.Create(path);
        log.Write("Before cleanup.");
        Directory.Delete(directory, recursive: true);

        log.Write("After cleanup.");

        Assert.Contains("After cleanup.", File.ReadAllText(path), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Directory.Delete(_testDirectory, recursive: true);
        GC.SuppressFinalize(this);
    }
}
