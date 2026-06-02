using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;

namespace SapCameraApp.Services;

/// <summary>
/// File-backed daily-rolling logger with a UI-bindable observable tail.
/// Writes happen on a dedicated background reader of a bounded Channel so the
/// caller (acquisition callback, UI thread, etc.) never blocks on disk I/O.
/// </summary>
public sealed class LoggingService : ILoggingService
{
    private const int UiBufferCapacity = 500;
    private const int ChannelCapacity = 4096;

    private readonly string _logDirectory;
    private readonly Channel<LogEntry> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerTask;
    private readonly ObservableCollection<LogEntry> _recent = new();
    private readonly object _fileLock = new();

    private DateOnly _currentDate;
    private string _currentPath;
    private bool _disposed;

    public ReadOnlyObservableCollection<LogEntry> RecentEntries { get; }
    public string CurrentLogPath => _currentPath;

    public LoggingService(string logDirectory)
    {
        _logDirectory = Path.GetFullPath(logDirectory ?? throw new ArgumentNullException(nameof(logDirectory)));
        Directory.CreateDirectory(_logDirectory);

        _currentDate = DateOnly.FromDateTime(DateTime.Now);
        _currentPath = ComputePathFor(_currentDate);

        RecentEntries = new ReadOnlyObservableCollection<LogEntry>(_recent);

        _channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _writerTask = Task.Run(() => RunWriterLoopAsync(_cts.Token));
    }

    private string ComputePathFor(DateOnly date) =>
        Path.Combine(_logDirectory, $"Application_{date:yyyyMMdd}.log");

    public void Debug(string category, string message) => Enqueue(LogLevel.Debug, category, message, null);
    public void Info(string category, string message) => Enqueue(LogLevel.Info, category, message, null);
    public void Warn(string category, string message) => Enqueue(LogLevel.Warn, category, message, null);
    public void Error(string category, string message, Exception? ex = null) => Enqueue(LogLevel.Error, category, message, ex);
    public void Fatal(string category, string message, Exception? ex = null) => Enqueue(LogLevel.Fatal, category, message, ex);

    private void Enqueue(LogLevel level, string category, string message, Exception? ex)
    {
        if (_disposed) return;
        var full = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        var entry = new LogEntry(DateTime.Now, level, category ?? string.Empty, full);
        // Non-blocking write — drops oldest if backpressured.
        _channel.Writer.TryWrite(entry);

        // Marshal to UI thread for the observable tail.
        var app = Application.Current;
        if (app != null)
        {
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_recent.Count >= UiBufferCapacity)
                    _recent.RemoveAt(0);
                _recent.Add(entry);
            }));
        }
        else
        {
            // No WPF app (e.g., unit test) — keep buffer in raw form.
            lock (_recent)
            {
                if (_recent.Count >= UiBufferCapacity) _recent.RemoveAt(0);
                _recent.Add(entry);
            }
        }
    }

    private async Task RunWriterLoopAsync(CancellationToken ct)
    {
        var reader = _channel.Reader;
        var sb = new StringBuilder();
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                sb.Clear();
                while (reader.TryRead(out var entry))
                {
                    sb.AppendLine(entry.ToString());
                }
                if (sb.Length > 0)
                {
                    WriteToFile(sb.ToString());
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            // Last-resort logging — we can't use ourselves here.
            try { File.AppendAllText(Path.Combine(_logDirectory, "logger_failure.log"),
                $"{DateTime.Now:O} {ex}\n"); } catch { }
        }
    }

    private void WriteToFile(string block)
    {
        lock (_fileLock)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (today != _currentDate)
            {
                _currentDate = today;
                _currentPath = ComputePathFor(_currentDate);
            }
            try
            {
                File.AppendAllText(_currentPath, block, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(_logDirectory, "logger_failure.log"),
                    $"{DateTime.Now:O} write fail: {ex.Message}\n"); } catch { }
            }
        }
    }

    public void Flush()
    {
        // Drain pending entries synchronously.
        var reader = _channel.Reader;
        var sb = new StringBuilder();
        while (reader.TryRead(out var entry))
            sb.AppendLine(entry.ToString());
        if (sb.Length > 0) WriteToFile(sb.ToString());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _channel.Writer.TryComplete();
            _cts.Cancel();
            try { _writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            Flush();
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
