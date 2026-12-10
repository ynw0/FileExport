using Microsoft.Extensions.Logging;
using System.Text;
using System.Diagnostics;

namespace FileExport.Diagnostics;

// Preserve diagnostic events independently of the application directory.
// Never write request bodies, credentials, headers, connection strings or exception messages.
internal sealed class DiagnosticLogProvider(string directory) : ILoggerProvider
{
    private readonly object gate = new();
    private bool failed;
    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
    public void Dispose() { }

    private void Write(string category, LogLevel level, EventId id, string message, Exception? error)
    {
        lock (gate)
        {
            try
            {
                var file = Path.Combine(directory, $"{DateTime.UtcNow:yyyy-MM-dd}-{Environment.ProcessId}.log");
                for (int n = 1; File.Exists(file) && new FileInfo(file).Length >= 10 * 1024 * 1024; n++)
                    file = Path.Combine(directory, $"{DateTime.UtcNow:yyyy-MM-dd}-{Environment.ProcessId}-{n}.log");
                var entry = $"{DateTimeOffset.Now:O} [{level}] {category} ({id.Id}) {message} {DescribeException(error)}";
                File.AppendAllText(file, entry.Replace('\r',' ').Replace('\n',' ') + Environment.NewLine, Encoding.UTF8);
                failed = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!failed) Console.Error.WriteLine("FileExport diagnostic log could not be written: " + e.GetType().Name);
                failed = true;
            }
        }
    }

    // Record exception codes and method names, not exception messages, source paths,
    // connection strings, request payloads or other data that may contain secrets.
    internal static string DescribeException(Exception? error)
    {
        var parts = new List<string>();
        for (int depth = 0; error is not null && depth < 6; depth++, error = error.InnerException)
        {
            var frames = new StackTrace(error, false).GetFrames()
                .Take(12).Select(frame =>
                {
                    var method = frame.GetMethod();
                    return $"{method?.DeclaringType?.FullName}.{method?.Name}";
                });
            string code = error is System.Net.Http.HttpRequestException { StatusCode: { } status } ? $" HTTP={(int)status}" :
                error is System.ComponentModel.Win32Exception native ? $" Win32={native.NativeErrorCode}" :
                error is System.Net.Http.HttpRequestException request ? $" HttpRequestError={request.HttpRequestError}" : "";
            parts.Add($"{error.GetType().FullName} HResult=0x{error.HResult:X8}{code} [{string.Join(" <- ", frames)}]");
        }
        return string.Join(" | ", parts);
    }

    private sealed class Sink(DiagnosticLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information && level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState,Exception?,string> formatter)
        {
            if (!IsEnabled(level)) return;
            // Own code logs only operational summaries; framework events retain identifiers, not raw payloads.
            string message = category.StartsWith("FileExport.",StringComparison.Ordinal) ? formatter(state,null) : id.Name ?? "";
            owner.Write(category,level,id,message,exception);
        }
    }

    internal static void Add(ILoggingBuilder logging, string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) && Directory.Exists(directory))
            logging.AddProvider(new DiagnosticLogProvider(directory));
    }
}
