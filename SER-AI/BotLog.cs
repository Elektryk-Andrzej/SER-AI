using System.Text;

namespace SER_AI;

/// <summary>Dependency-free console and rolling file logger for container hosts.</summary>
internal static class BotLog
{
    private const long MaxFileBytes = 25L * 1024 * 1024;
    private const int RetainedFiles = 5;
    private static readonly object SyncRoot = new();
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(false);
    private static string _filePath = Path.GetFullPath(Path.Combine("logs", "ser-ai.log"));
    private static bool _initialized;
    private static bool _fileWritingEnabled;
    private static string? _lastFileError;

    public static string FilePath
    {
        get
        {
            lock (SyncRoot)
                return _filePath;
        }
    }

    public static void Initialize(string? configuredPath = null)
    {
        lock (SyncRoot)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath))
                _filePath = Path.GetFullPath(configuredPath);

            _initialized = true;
            TryPrepareFile();
        }

        Info("Logging", $"LOG_FILE_READY path={FilePath}");
    }

    /// <summary>Retries file creation and returns a human-readable status for the owner command.</summary>
    public static string ProbeAndGetStatus()
    {
        Info("Logging.Probe", "Manual logging probe requested.");

        lock (SyncRoot)
        {
            TryPrepareFile();
            var exists = File.Exists(_filePath);
            var size = exists ? new FileInfo(_filePath).Length : 0;
            return $"File logging: {(_fileWritingEnabled ? "OK" : "FAILED")}\n" +
                   $"Path: {_filePath}\n" +
                   $"Exists: {exists}\n" +
                   $"Size: {size:N0} bytes" +
                   (string.IsNullOrWhiteSpace(_lastFileError) ? string.Empty : $"\nLast error: {_lastFileError}");
        }
    }

    public static void Info(string category, string message) => Write("INFO", category, message);

    public static void Warning(string category, string message) => Write("WARN", category, message);

    public static void Error(string category, Exception exception) => Write("ERROR", category, exception.ToString());

    public static void Error(string category, string message) => Write("ERROR", category, message);

    private static void Write(string level, string category, string message)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("O");
        var normalized = (message ?? string.Empty).Replace("\r\n", "\n");
        var line = $"[{timestamp}] [{level}] [{category}] {normalized}";

        Console.Error.WriteLine(line);

        lock (SyncRoot)
        {
            if (!_initialized)
                return;

            try
            {
                TryPrepareFile();
                RotateIfNeeded(line.Length + Environment.NewLine.Length);
                File.AppendAllText(_filePath, line + Environment.NewLine, Utf8WithoutBom);
                _fileWritingEnabled = true;
                _lastFileError = null;
            }
            catch (Exception exception)
            {
                _fileWritingEnabled = false;
                _lastFileError = $"{exception.GetType().Name}: {exception.Message}";
                Console.Error.WriteLine($"[{timestamp}] [ERROR] [Logging] Unable to write '{_filePath}': {_lastFileError}");
            }
        }
    }

    private static void TryPrepareFile()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            // Opening the file proves both directory and write permissions immediately.
            using var stream = new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _fileWritingEnabled = true;
            _lastFileError = null;
        }
        catch (Exception exception)
        {
            _fileWritingEnabled = false;
            _lastFileError = $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    private static void RotateIfNeeded(int incomingCharacters)
    {
        if (!File.Exists(_filePath) || new FileInfo(_filePath).Length + incomingCharacters < MaxFileBytes)
            return;

        for (var index = RetainedFiles - 1; index >= 1; index--)
        {
            var source = $"{_filePath}.{index}";
            var destination = $"{_filePath}.{index + 1}";
            if (File.Exists(source))
                File.Move(source, destination, true);
        }

        File.Move(_filePath, $"{_filePath}.1", true);
    }
}
