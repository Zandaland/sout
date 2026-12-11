using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Sout.Core.Shared;

public sealed class AppLogger : IDisposable
{
    private readonly string _logPath;
    private readonly Channel<string> _channel;
    private readonly Task _drainTask;
    private volatile bool _disposed;
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int MaxBackups = 3;

    public AppLogger(AppPaths paths)
    {
        _logPath = paths.LogFilePath;
        Directory.CreateDirectory(paths.LogsDirectory);

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _drainTask = Task.Run(DrainAsync);
    }

    public void Info(string category, string message) => Enqueue("INFO", category, message);
    public void Warn(string category, string message) => Enqueue("WARN", category, message);
    public void Error(string category, string message, Exception? ex = null)
    {
        var detail = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Enqueue("ERROR", category, detail);
    }

    private void Enqueue(string level, string category, string message)
    {
        if (_disposed) return;
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{category}] {message}";
        _channel.Writer.TryWrite(line);
    }

    private async Task DrainAsync()
    {
        var reader = _channel.Reader;
        var batch = new StringBuilder(4096);
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Length < 65536 && reader.TryRead(out var line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length > 0)
                {
                    WriteBatch(batch.ToString());
                }
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }

    private void WriteBatch(string text)
    {
        try
        {
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxLogBytes)
            {
                RotateLogs();
            }
            File.AppendAllText(_logPath, text, Encoding.UTF8);
        }
        catch
        {
            // Logging must never crash the app.
        }
    }

    private void RotateLogs()
    {
        try
        {
            var oldest = $"{_logPath}.{MaxBackups}";
            if (File.Exists(oldest)) File.Delete(oldest);
            for (int i = MaxBackups - 1; i >= 1; i--)
            {
                var src = $"{_logPath}.{i}";
                var dst = $"{_logPath}.{i + 1}";
                if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            }
            if (File.Exists(_logPath)) File.Move(_logPath, $"{_logPath}.1", overwrite: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        try { _drainTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }
}
