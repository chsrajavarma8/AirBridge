using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace AirBridge.Server.Security;

/// <summary>Formats log events as plain text, then removes paths, the account name and links (<see cref="LogScrubber"/>).</summary>
public sealed class ScrubbingFormatter : ITextFormatter
{
    readonly MessageTemplateTextFormatter _inner =
        new("{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}");

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var sw = new StringWriter();
        _inner.Format(logEvent, sw);
        output.Write(LogScrubber.Scrub(sw.ToString()));
    }
}
