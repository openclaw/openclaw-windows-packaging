namespace OpenClaw.Launcher.Session;

// Only the trusted open of the expected staged path may produce this diagnostic.
internal sealed class StagedSessionHelperMissingException : SessionException
{
    internal const string Reason = "staged-helper-missing";
    internal const string Description = "The isolated-session helper has not been staged for this package version. " +
        "Gateway state is unknown. Inspect the existing session before taking recovery action.";

    public StagedSessionHelperMissingException() : base(Description) { }
    public StagedSessionHelperMissingException(string message) : base(message) { }
    public StagedSessionHelperMissingException(string message, Exception innerException) : base(message, innerException) { }
}
