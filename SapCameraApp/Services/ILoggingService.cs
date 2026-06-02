using System;
using System.Collections.ObjectModel;

namespace SapCameraApp.Services;

public enum LogLevel { Debug, Info, Warn, Error, Fatal }

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message)
{
    public override string ToString() =>
        $"{Timestamp:HH:mm:ss.fff} [{Level,-5}] {Category,-14} {Message}";
}

public interface ILoggingService : IDisposable
{
    /// <summary>UI-bindable rolling buffer (capped, dispatched on UI thread).</summary>
    ReadOnlyObservableCollection<LogEntry> RecentEntries { get; }

    void Debug(string category, string message);
    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? ex = null);
    void Fatal(string category, string message, Exception? ex = null);

    /// <summary>Absolute path to the file currently being written.</summary>
    string CurrentLogPath { get; }

    /// <summary>Force-flush queued writes to disk. Use on shutdown.</summary>
    void Flush();
}
