using System.Diagnostics;
using System.Globalization;

namespace ConcurrencyLimits;

/// <summary>
/// A machine-readable CSV of what happened during a run, for plotting. One row per event:
/// <c>t_ms,event,endpoint,request,element,value,detail</c>, where <c>t_ms</c> is milliseconds since the file was
/// opened. Rows are written as events are recorded, so they are not strictly in time order (a recovery is dated
/// when it happened, which can be before it was noticed); sort by <c>t_ms</c> when reading.
/// <para>Writing does nothing until <see cref="Open"/> is called, so components can be used without a file.</para>
/// </summary>
public static class EventLog
{
    public const string Header = "t_ms,event,endpoint,request,element,value,detail";

    private static readonly object FileLock = new();
    private static StreamWriter? _writer;
    private static long _start;

    public static string? FilePath { get; private set; }

    public static void Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        lock (FileLock)
        {
            _writer?.Dispose();
            // Buffered rather than AutoFlush: there are several rows per call, and Close flushes.
            _writer = new StreamWriter(fullPath, append: false);
            _writer.WriteLine(Header);
            _start = Stopwatch.GetTimestamp();
            FilePath = fullPath;
        }
    }

    public static void Close()
    {
        lock (FileLock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    /// <param name="timestamp">A <see cref="Stopwatch.GetTimestamp"/> value to date the event with; now if omitted.</param>
    public static void Write(
        string eventName,
        string? endpoint = null,
        Guid? request = null,
        int? element = null,
        double? value = null,
        string? detail = null,
        long? timestamp = null)
    {
        lock (FileLock)
        {
            if (_writer is null)
            {
                return;
            }

            var tMs = Stopwatch.GetElapsedTime(_start, timestamp ?? Stopwatch.GetTimestamp()).TotalMilliseconds;
            _writer.WriteLine(string.Join(',',
                tMs.ToString("F1", CultureInfo.InvariantCulture),
                eventName,
                Escape(endpoint),
                request?.ToString("N"),
                element?.ToString(CultureInfo.InvariantCulture),
                value?.ToString(CultureInfo.InvariantCulture),
                Escape(detail)));
        }
    }

    private static string? Escape(string? field) =>
        field is not null && (field.Contains(',') || field.Contains('"') || field.Contains('\n'))
            ? $"\"{field.Replace("\"", "\"\"")}\""
            : field;
}
