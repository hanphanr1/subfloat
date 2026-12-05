using System.Text;
using SubFloat.App.Infrastructure.Logging;

namespace SubFloat.App.Infrastructure.Diagnostics;

/// <summary>
/// Renders an exception chain for logs and crash reports: type, HRESULT, redacted message and stack trace for each
/// exception and inner exception. <see cref="Exception.Data"/> is never rendered (it can carry any payload, transcript
/// text included), and neither is a custom <see cref="Exception.ToString"/>.
/// </summary>
public static class ExceptionText
{
    /// <summary>Deeper chains are cut off; this keeps a pathological chain from producing a huge report.</summary>
    public const int MaxDepth = 16;

    public static string Render(Exception exception, LogRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(redactor);

        var text = new StringBuilder();
        Append(text, exception, redactor, depth: 0, prefix: string.Empty);
        return text.ToString().TrimEnd();
    }

    private static void Append(StringBuilder text, Exception exception, LogRedactor redactor, int depth, string prefix)
    {
        if (depth >= MaxDepth)
        {
            text.Append(prefix).AppendLine("(further inner exceptions omitted)");
            return;
        }

        text.Append(prefix)
            .Append(exception.GetType().FullName)
            .Append(" (0x").Append(exception.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)).Append("): ")
            .AppendLine(OneLine(redactor.Redact(SafeMessage(exception))));

        string? stack = SafeStackTrace(exception);
        if (!string.IsNullOrEmpty(stack))
        {
            foreach (string line in stack.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                if (trimmed.Length > 0)
                {
                    text.Append(prefix).Append("  ").AppendLine(redactor.Redact(trimmed.Trim()));
                }
            }
        }

        if (exception is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                Append(text, inner, redactor, depth + 1, prefix + "--> ");
            }
        }
        else if (exception.InnerException is { } inner)
        {
            Append(text, inner, redactor, depth + 1, prefix + "--> ");
        }
    }

    internal static string OneLine(string text) =>
        text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private static string SafeMessage(Exception exception)
    {
        try
        {
            return exception.Message;
        }
        catch (Exception)
        {
            return "(message unavailable)";
        }
    }

    private static string? SafeStackTrace(Exception exception)
    {
        try
        {
            return exception.StackTrace;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
