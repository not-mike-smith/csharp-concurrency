namespace ConcurrencyLimits;

public static class LogHelper
{
    private static readonly object FileLock = new();
    private static StreamWriter? _fileWriter;

    public static string? LogFilePath { get; private set; }

    public static void OpenLogFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        lock (FileLock)
        {
            _fileWriter?.Dispose();
            _fileWriter = new StreamWriter(fullPath, append: false) { AutoFlush = true };
            LogFilePath = fullPath;
        }
    }

    public static void CloseLogFile()
    {
        lock (FileLock)
        {
            _fileWriter?.Dispose();
            _fileWriter = null;
        }
    }

    public static void Log(string log)
    {
        Console.WriteLine(Format(log));
    }

    public static void LogToFile(string log)
    {
        // Timestamp inside the lock so lines in the file are always in time order.
        lock (FileLock)
        {
            if (_fileWriter is null)
            {
                throw new InvalidOperationException($"Call {nameof(OpenLogFile)} before {nameof(LogToFile)}.");
            }

            _fileWriter.WriteLine(Format(log));
        }
    }

    private static string Format(string log)
    {
        var time = DateTime.UtcNow.ToString("HH:mm:ss.fff");
        return $"[{time}] {log}";
    }
}
