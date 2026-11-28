using System.Text;
using Microsoft.Extensions.Logging;

namespace PitWall.Server;

/// <summary>
/// Writes log lines to <c>logs\pitwall.log</c> in the data folder. The desktop build has no
/// console, so without this a failure in the background (a track map, the archive, the feed)
/// leaves nothing to look at. One previous run is kept as <c>pitwall.old.log</c>.
/// </summary>
/// <remarks>Nothing logged anywhere in PitWall contains the F1 TV token.</remarks>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 4 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly StreamWriter? _writer;
    private long _written;

    public FileLoggerProvider(string dataDirectory)
    {
        try
        {
            var folder = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "pitwall.log");
            if (File.Exists(path))
            {
                File.Move(path, Path.Combine(folder, "pitwall.old.log"), overwrite: true);
            }
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (IOException)
        {
            // A second process holding the file, or a read-only folder: run without a log file.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Write(string line)
    {
        if (_writer is null)
        {
            return;
        }
        lock (_gate)
        {
            if (_written > MaxBytes)
            {
                return; // Plenty to diagnose with; never fill the disk.
            }
            _writer.WriteLine(line);
            _written += line.Length + 2;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var level = logLevel switch
            {
                LogLevel.Information => "info",
                LogLevel.Warning => "warn",
                LogLevel.Error => "fail",
                LogLevel.Critical => "crit",
                _ => "dbug",
            };
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {category}: {formatter(state, exception)}";
            if (exception is not null)
            {
                line += Environment.NewLine + "    " + exception.ToString().Replace(Environment.NewLine, Environment.NewLine + "    ");
            }
            owner.Write(line);
        }
    }
}
