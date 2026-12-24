namespace OpenClaw.Launcher.Tests;

internal sealed class RecordingProgress : IProgress<ClawCtlProgress>
{
    public List<string> Messages { get; } = [];

    public void Report(ClawCtlProgress value) => Messages.Add(value.Message);
}
