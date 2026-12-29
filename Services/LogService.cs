using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;

namespace WallArt.Services;

public interface ILogService
{
    /// <summary>In-memory log lines shown in the Debug &amp; Logs tab.</summary>
    ObservableCollection<string> Logs { get; }

    /// <summary>Full log file on disk, including timestamps, levels and exception details.</summary>
    string LogFilePath { get; }

    void Log(string message);
    void LogInfo(string message);
    void LogWarning(string message, Exception? exception = null);
    void LogError(string message, Exception? exception = null);
}

public class LogService : ILogService
{
    private const int MaxUiEntries = 200;
    private const long MaxFileBytes = 2L * 1024 * 1024;

    private readonly object _fileLock = new();
    private readonly string _logDirectory;

    public ObservableCollection<string> Logs { get; } = new();
    public string LogFilePath { get; }

    public LogService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _logDirectory = Path.Combine(appData, "WallArt", "logs");
        LogFilePath = Path.Combine(_logDirectory, "wallart.log");

        try
        {
            Directory.CreateDirectory(_logDirectory);
        }
        catch
        {
            // If the logs folder cannot be created we still keep the in-memory log working.
        }
    }

    public void Log(string message) => LogInfo(message);

    public void LogInfo(string message) => Write("INFO", message);

    public void LogWarning(string message, Exception? exception = null) => Write("WARN", message, exception);

    public void LogError(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception = null)
    {
        var now = DateTime.Now;

        // The UI gets a compact single line; the log file keeps the full exception and stack trace.
        var uiMessage = exception == null
            ? message
            : $"{message}: {exception.GetType().Name}: {exception.Message}";
        AddUiLine($"[{now:HH:mm:ss}] [{level}] {uiMessage}");

        var sb = new StringBuilder();
        sb.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] [")
          .Append(level).Append("] ").Append(message);
        if (exception != null)
        {
            sb.AppendLine();
            sb.Append(exception);
        }

        AppendToFile(sb.ToString());
    }

    private void AppendToFile(string line)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(_logDirectory);

                var fileInfo = new FileInfo(LogFilePath);
                if (fileInfo.Exists && fileInfo.Length > MaxFileBytes)
                {
                    // Keep one previous log file; enough to look back after a problem without eating disk.
                    File.Copy(LogFilePath, LogFilePath + ".old", overwrite: true);
                    File.WriteAllText(LogFilePath, string.Empty);
                }

                File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never be the reason the app crashes.
        }
    }

    private void AddUiLine(string line)
    {
        void Append()
        {
            Logs.Add(line);
            while (Logs.Count > MaxUiEntries)
            {
                Logs.RemoveAt(0);
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Append();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

        try
        {
            if (dispatcher.CheckAccess())
            {
                Append();
            }
            else
            {
                dispatcher.BeginInvoke(Append);
            }
        }
        catch
        {
            // Window is already closing; the file log above is still written.
        }
    }
}
