using System.Collections;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Diagnostics;
using SubFloat.Core.Settings;

namespace SubFloat.App.Infrastructure.Logging;

/// <summary>
/// Logger provider that renders each entry itself (instead of trusting the framework's formatter) so it can omit
/// transcript-tagged fields (<see cref="LogPrivacy"/>), mask credential fields, escape line breaks in values, and
/// pass the finished line through <see cref="LogRedactor"/> before it reaches the sink. Scopes are never written.
/// Logging never throws into the caller.
/// </summary>
public sealed class RedactingLoggerProvider : ILoggerProvider
{
    /// <summary>The level the app writes to <c>subfloat.log</c>: lifecycle Information and above.</summary>
    public const LogLevel AppMinimumLevel = LogLevel.Information;

    private const string OriginalFormatKey = "{OriginalFormat}";
    private const int MaxCollectionItems = 32;

    private readonly ILogSink _sink;
    private readonly LogPrivacy _privacy;
    private readonly LogRedactor _redactor;
    private readonly LogLevel _minimum;
    private readonly TimeProvider _time;

    public RedactingLoggerProvider(ILogSink sink, LogPrivacy privacy, LogRedactor redactor, LogLevel minimum, TimeProvider time)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _privacy = privacy ?? throw new ArgumentNullException(nameof(privacy));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _minimum = minimum;
    }

    /// <summary>
    /// The app's log: <see cref="RollingFileLogSink"/> (<c>subfloat.log</c>) in <paramref name="logsDirectory"/> at
    /// <see cref="AppMinimumLevel"/>. Transcripts stay omitted unless <paramref name="privacy"/> switches them on.
    /// </summary>
    public static RedactingLoggerProvider CreateForApp(string logsDirectory, LogPrivacy privacy, LogRedactor redactor, TimeProvider time) =>
        new(new RollingFileLogSink(logsDirectory), privacy, redactor, AppMinimumLevel, time);

    public ILogger CreateLogger(string categoryName) => new RedactingLogger(this, categoryName ?? string.Empty);

    /// <summary>Disposes the sink.</summary>
    public void Dispose() => _sink.Dispose();

    private bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minimum;

    private void Write<TState>(string category, LogLevel level, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            var line = new StringBuilder(128);
            line.Append(_time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
                .Append(' ').Append(LevelCode(level))
                .Append(' ').Append(category).Append(": ");

            string message = state is IReadOnlyList<KeyValuePair<string, object?>> values && TryGetTemplate(values, out string? template, out int templateIndex)
                ? Render(template, values, templateIndex)
                : formatter(state, null) ?? string.Empty;
            line.Append(_redactor.Redact(ExceptionText.OneLine(message)));

            if (exception is not null)
            {
                line.AppendLine().Append(ExceptionText.Render(exception, _redactor));
            }

            _sink.Write(line.ToString());
        }
        catch (Exception)
        {
            // Logging is best effort: a full disk or a throwing ToString must not break the caller.
        }
    }

    private static bool TryGetTemplate(IReadOnlyList<KeyValuePair<string, object?>> values, out string template, out int index)
    {
        for (int i = values.Count - 1; i >= 0; i--)
        {
            if (values[i].Key == OriginalFormatKey && values[i].Value is string text)
            {
                template = text;
                index = i;
                return true;
            }
        }

        template = string.Empty;
        index = -1;
        return false;
    }

    /// <summary>The value for the <paramref name="hole"/>-th placeholder, or <c>null</c> when the call supplied too few.</summary>
    private static KeyValuePair<string, object?>? ValueFor(IReadOnlyList<KeyValuePair<string, object?>> values, int hole, int templateIndex)
    {
        int position = hole < templateIndex ? hole : hole + 1;
        if (position >= values.Count)
        {
            return null;
        }

        try
        {
            return values[position];
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // The framework's value list counts the template's holes, not the arguments actually passed.
            return null;
        }
    }

    private string Render(string template, IReadOnlyList<KeyValuePair<string, object?>> values, int templateIndex)
    {
        var text = new StringBuilder(template.Length + 32);
        int hole = 0;
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                text.Append('{');
                i += 2;
            }
            else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                text.Append('}');
                i += 2;
            }
            else if (c == '{')
            {
                int close = template.IndexOf('}', i + 1);
                if (close < 0)
                {
                    text.Append(template, i, template.Length - i);
                    break;
                }

                text.Append(RenderHole(template.AsSpan(i + 1, close - i - 1), ValueFor(values, hole, templateIndex)));
                hole++;
                i = close + 1;
            }
            else
            {
                text.Append(c);
                i++;
            }
        }

        return text.ToString();
    }

    private string RenderHole(ReadOnlySpan<char> hole, KeyValuePair<string, object?>? entry)
    {
        int colon = hole.IndexOf(':');
        ReadOnlySpan<char> head = colon < 0 ? hole : hole[..colon];
        string? format = colon < 0 ? null : hole[(colon + 1)..].ToString();
        int comma = head.IndexOf(',');
        string name = (comma < 0 ? head : head[..comma]).Trim().ToString();
        int alignment = 0;
        if (comma >= 0)
        {
            _ = int.TryParse(head[(comma + 1)..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out alignment);
        }

        string rendered;
        if (entry is null)
        {
            rendered = "(?)";
        }
        else if (LogRedactor.IsSecretFieldName(name))
        {
            rendered = LogRedactor.Mask;
        }
        else
        {
            rendered = RenderValue(name, entry.Value.Value, format);
        }

        rendered = ExceptionText.OneLine(rendered);
        return alignment switch
        {
            > 0 => rendered.PadLeft(alignment),
            < 0 => rendered.PadRight(-alignment),
            _ => rendered,
        };
    }

    private string RenderValue(string name, object? value, string? format)
    {
        bool include = _privacy.IncludeTranscripts;
        if (value is TranscriptText transcript)
        {
            return include ? transcript.Value : LogPrivacy.TranscriptOmitted;
        }

        if (!include && LogPrivacy.IsTranscriptFieldName(name))
        {
            return LogPrivacy.TranscriptOmitted;
        }

        return Format(value, format, include, depth: 0);
    }

    private static string Format(object? value, string? format, bool includeTranscripts, int depth)
    {
        switch (value)
        {
            case null:
                return "(null)";
            case string s:
                return s;
            case TranscriptText t:
                return includeTranscripts ? t.Value : LogPrivacy.TranscriptOmitted;
            case Secret:
                return LogRedactor.Mask;
            case IFormattable formattable:
                return formattable.ToString(format, CultureInfo.InvariantCulture);
            case IEnumerable items when depth == 0:
                var parts = new List<string>();
                foreach (object? item in items)
                {
                    if (parts.Count == MaxCollectionItems)
                    {
                        parts.Add("...");
                        break;
                    }

                    parts.Add(Format(item, format, includeTranscripts, depth + 1));
                }

                return string.Join(", ", parts);
            default:
                return value.ToString() ?? string.Empty;
        }
    }

    private static string LevelCode(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???",
    };

    private sealed class RedactingLogger(RedactingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (provider.IsEnabled(logLevel))
            {
                provider.Write(category, logLevel, state, exception, formatter);
            }
        }
    }
}
