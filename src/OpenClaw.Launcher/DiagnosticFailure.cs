using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Session;

namespace OpenClaw.Launcher;

/// <remarks>
/// Users are shown <see cref="Exception.Message"/>.
/// </remarks>
internal static class DiagnosticFailure
{
    private const int MaximumDepth = 8;

    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var builder = new StringBuilder();
        Append(builder, exception, depth: 0);
        return builder.ToString();
    }

    public static string DescribeWithStackTrace(Exception exception)
    {
        var builder = new StringBuilder(Describe(exception));
        bool wroteFrames = false;
        AppendStackTraces(builder, exception, depth: 0, ref wroteFrames);
        return builder.ToString();
    }

    private static void AppendStackTraces(
        StringBuilder builder,
        Exception exception,
        int depth,
        ref bool wroteFrames)
    {
        if (depth + 1 < MaximumDepth)
        {
            foreach (Exception cause in CausesOf(exception))
            {
                AppendStackTraces(builder, cause, depth + 1, ref wroteFrames);
            }
        }

        if (string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            return;
        }

        if (wroteFrames)
        {
            builder.AppendLine();
            builder.Append("   --- End of inner exception stack trace ---");
        }

        builder.AppendLine();
        builder.Append(exception.StackTrace.TrimEnd());
        wroteFrames = true;
    }

    private static ReadOnlyCollection<Exception> CausesOf(Exception exception) =>
        exception is AggregateException aggregate
            ? aggregate.InnerExceptions
            : new ReadOnlyCollection<Exception>(
                exception.InnerException is { } inner ? [inner] : []);

    private static void Append(StringBuilder builder, Exception exception, int depth)
    {
        builder.Append(exception.GetType().Name);
        string message = SingleLine(exception.Message);
        if (message.Length > 0)
        {
            builder.Append(": ").Append(message);
        }

        if (DescribeCodes(exception) is { } codes)
        {
            builder.Append(" [").Append(codes).Append(']');
        }

        ReadOnlyCollection<Exception> causes = CausesOf(exception);
        if (causes.Count == 0)
        {
            return;
        }

        builder.Append(" ---> ");
        if (depth + 1 >= MaximumDepth)
        {
            builder.Append("...");
            return;
        }

        if (causes.Count == 1)
        {
            Append(builder, causes[0], depth + 1);
            return;
        }

        builder.Append(string.Create(CultureInfo.InvariantCulture, $"{causes.Count} causes: "));
        for (int index = 0; index < causes.Count; index++)
        {
            builder.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"{(index == 0 ? string.Empty : "; ")}({index + 1}) "));
            Append(builder, causes[index], depth + 1);
        }
    }

    private static string? DescribeCodes(Exception exception) =>
        exception switch
        {
            MxcException mxc => string.Join(
                "; ",
                new[]
                {
                    $"code {mxc.Code}",
                    mxc.BackendCode is { Length: > 0 } backendCode
                        ? $"backend code {backendCode}"
                        : null,
                    mxc.Operation is { Length: > 0 } operation
                        ? $"operation {operation}"
                        : null,
                    mxc.NativeCode is { Length: > 0 } nativeCode
                        ? $"native code {nativeCode}"
                        : null,
                    mxc.Remediation is { Length: > 0 } remediation
                        ? $"remediation {SingleLine(remediation)}"
                        : null
                }.Where(static part => part is not null)),
            SessionStateException state => $"fault {state.Fault}",

            Win32Exception win32 => string.Create(
                CultureInfo.InvariantCulture,
                $"Win32 error {win32.NativeErrorCode}"),
            IOException or UnauthorizedAccessException or ExternalException =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"HRESULT 0x{exception.HResult:X8}"),
            _ => null
        };

    internal static string SingleLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var builder = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char character in text)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }
}
