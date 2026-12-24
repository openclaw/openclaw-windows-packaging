namespace OpenClaw.Launcher;

internal sealed record HostOptions(
    string? PackagedApplicationDirectory,
    string? PackagedNodeArchivePath,
    IReadOnlyList<string> OpenClawArguments)
{
    public static HostOptions Parse(IReadOnlyList<string> arguments) =>
        Parse(arguments, AppContext.BaseDirectory);

    internal static HostOptions Parse(
        IReadOnlyList<string> arguments,
        string baseDirectory)
    {
        string packagedApplicationDirectory = Path.Combine(
            baseDirectory,
            "app");
        string? directApplicationDirectory = File.Exists(Path.Combine(
            packagedApplicationDirectory,
            "openclaw.mjs"))
                ? packagedApplicationDirectory
                : null;
        string? packagedNodeArchivePath = NodeRuntimeInstaller.FindArchivePath(
            Path.Combine(baseDirectory, "runtime"),
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);

        return new HostOptions(
            directApplicationDirectory,
            packagedNodeArchivePath,
            [.. arguments]);
    }

    /// <remarks>
    /// <see cref="Parse(IReadOnlyList{string}, string)"/>
    /// </remarks>
    public string RequirePackagedApplicationDirectory()
    {
        string entryPoint = Path.Combine(
            PackagedApplicationDirectory ?? Path.Combine(AppContext.BaseDirectory, "app"),
            "openclaw.mjs");
        if (PackagedApplicationDirectory is null || !File.Exists(entryPoint))
        {
            throw new FileNotFoundException(
                "The packaged OpenClaw entry point was not found.",
                entryPoint);
        }

        return PackagedApplicationDirectory;
    }

    public string RequirePackagedNodeArchivePath()
    {
        if (PackagedNodeArchivePath is null || !File.Exists(PackagedNodeArchivePath))
        {
            throw new FileNotFoundException(
                "The packaged Node.js runtime archive was not found.",
                PackagedNodeArchivePath ?? Path.Combine(AppContext.BaseDirectory, "runtime"));
        }

        return PackagedNodeArchivePath;
    }
}
