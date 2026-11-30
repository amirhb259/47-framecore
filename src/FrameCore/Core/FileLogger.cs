using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FrameCore.Core;

/// <summary>
/// Daily rolling log file (<c>framecore-yyyyMMdd.log</c>). Thread-safe and safe for several processes (app + watchdog)
/// writing the same file: the file is opened with FILE_APPEND_DATA only, so every WriteFile call is appended
/// atomically at the current end of file by the OS. There is no user-mode buffering – each line reaches the OS
/// immediately and survives a crash of this process (one WriteFile per line, no flush-to-disk; the UTF-8 bytes come from a
/// pooled buffer). Retention: 14 daily files, each capped at <see cref="MaxFileBytes"/> (beyond it only warnings and
/// errors). Never throws from <see cref="Write"/>.
/// </summary>
public sealed class FileLogger : ILog, IDisposable
{
    private const int RetainedFiles = 14;
    /// <summary>
    /// Per-day size cap: beyond it only warnings and errors are written (plus one notice), so a runaway log can never fill
    /// the disk or cost I/O during a session. 14 days × 32 MB bounds the folder.
    /// </summary>
    internal const long MaxFileBytes = 32L * 1024 * 1024;
    private const string FilePrefix = "framecore-";
    private const string FileExtension = ".log";
    private static readonly TimeSpan ReopenBackoff = TimeSpan.FromSeconds(5);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly string ProcessIdText = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

    private readonly object _sync = new();
    private readonly string _logDir;
    private SafeFileHandle? _handle;
    private DateTime _currentDay = DateTime.MinValue;
    private DateTime _nextOpenAttemptUtc = DateTime.MinValue;
    private bool _disposed;
    /// <summary>Approximate size of the current file (size at open + bytes this process appended).</summary>
    private long _approxSize;
    private bool _capNoticeWritten;

    public event Action<LogLine>? LineWritten;

    /// <summary>Directory the log files are written to.</summary>
    public string LogDirectory => _logDir;

    /// <summary>Full path of the file currently written to (null until the first successful open).</summary>
    public string? CurrentFilePath { get; private set; }

    public FileLogger(string logDir)
    {
        // Fall back to the default location instead of throwing – logging must never prevent startup.
        _logDir = string.IsNullOrWhiteSpace(logDir) ? AppPaths.LogDir : logDir;
        // The folder is created on first open, below a pinned (junction-checked) parent – see EnsureOpen.
    }

    public void Write(LogLevel level, string source, string message, Exception? ex = null)
    {
        DateTime now;
        string text;
        LogLine line;
        try
        {
            now = DateTime.Now;
            source ??= "";
            message ??= "";
            text = Format(now, level, source, message, ex);
            string eventMessage = ex == null ? message : $"{message} ({ex.GetType().Name}: {ex.Message})";
            line = new LogLine(now, level, source, eventMessage);
        }
        catch
        {
            return; // formatting failed (e.g. ToString of a broken exception) – nothing sensible to log
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                try { WriteToFile(now, level, text); }
                catch (Exception writeEx) { System.Diagnostics.Debug.WriteLine($"FileLogger: write failed: {writeEx.Message}"); }
            }
        }

        try { System.Diagnostics.Debug.Write(text); } catch { /* debugger output is optional */ }
        RaiseLineWritten(line);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CloseHandle();
        }
    }

    // ------------------------------------------------------------------ internals

    private static string Format(DateTime now, LogLevel level, string source, string message, Exception? ex)
    {
        var sb = new StringBuilder(128 + message.Length);
        sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
          .Append(' ')
          .Append(level switch
          {
              LogLevel.Debug => "DEBUG",
              LogLevel.Info => "INFO ",
              LogLevel.Warn => "WARN ",
              LogLevel.Error => "ERROR",
              _ => "?????"
          })
          .Append(" [").Append(ProcessIdText).Append("] [")
          .Append(source).Append("] ")
          .Append(message)
          .Append("\r\n");

        if (ex != null)
        {
            foreach (var exLine in ex.ToString().Split('\n'))
                sb.Append("    ").Append(exLine.TrimEnd('\r')).Append("\r\n");
        }
        return sb.ToString();
    }

    private void WriteToFile(DateTime now, LogLevel level, string text)
    {
        if (!EnsureOpen(now)) return;

        if (_approxSize >= MaxFileBytes)
        {
            if (!_capNoticeWritten)
            {
                _capNoticeWritten = true;
                WriteEncoded(now, Format(now, LogLevel.Warn, "Log",
                    $"Protokolldatei hat {MaxFileBytes / (1024 * 1024)} MB erreicht – bis zum Tageswechsel werden nur noch Warnungen und Fehler geschrieben.",
                    null));
            }
            if (level < LogLevel.Warn) return;
        }
        WriteEncoded(now, text);
    }

    /// <summary>UTF-8 encodes into a pooled buffer (no per-line byte[] allocation) and appends it.</summary>
    private void WriteEncoded(DateTime now, string text)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Utf8NoBom.GetMaxByteCount(text.Length));
        try
        {
            int count = Utf8NoBom.GetBytes(text, 0, text.Length, buffer, 0);
            if (TryWriteAll(buffer, count))
            {
                _approxSize += count;
                return;
            }

            // The handle may have become invalid (file deleted / volume issue) – reopen once and retry.
            CloseHandle();
            _nextOpenAttemptUtc = DateTime.MinValue;
            if (EnsureOpen(now) && TryWriteAll(buffer, count)) _approxSize += count;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private unsafe bool TryWriteAll(byte[] bytes, int length)
    {
        if (_handle == null || _handle.IsInvalid || _handle.IsClosed) return false;
        fixed (byte* p = bytes)
        {
            int offset = 0;
            while (offset < length)
            {
                if (!FileLoggerNative.WriteFile(_handle, p + offset, (uint)(length - offset), out uint written, IntPtr.Zero)
                    || written == 0)
                {
                    System.Diagnostics.Debug.WriteLine($"FileLogger: WriteFile failed, error {Marshal.GetLastWin32Error()}");
                    return false;
                }
                offset += (int)written;
            }
        }
        return true;
    }

    private bool EnsureOpen(DateTime now)
    {
        DateTime day = now.Date;
        if (_handle != null && !_handle.IsInvalid && !_handle.IsClosed && day == _currentDay) return true;

        bool dayChanged = day != _currentDay;
        if (!dayChanged && DateTime.UtcNow < _nextOpenAttemptUtc) return false; // back off after a failed open

        CloseHandle();
        string path = Path.Combine(_logDir, FilePrefix + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + FileExtension);

        // Elevated: the log folder lives in the user-writable data dir – pin it (no junctions) and open without following
        // reparse points (DataDirGuard). Creates the folder if needed. Must not log from here (we are the logger).
        using var pin = DataDirGuard.Pin(_logDir, AppPaths.DataDir, log: false);
        if (pin == null)
        {
            _nextOpenAttemptUtc = DateTime.UtcNow + ReopenBackoff;
            _currentDay = day;
            System.Diagnostics.Debug.WriteLine($"FileLogger: log folder '{_logDir}' failed the junction check");
            return false;
        }

        var handle = DataDirGuard.OpenAppendHandle(pin, path, out int err);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            _nextOpenAttemptUtc = DateTime.UtcNow + ReopenBackoff;
            _currentDay = day;
            System.Diagnostics.Debug.WriteLine($"FileLogger: CreateFileW('{path}') failed, error {err}");
            return false;
        }

        _handle = handle;
        _currentDay = day;
        CurrentFilePath = path;
        try { _approxSize = RandomAccess.GetLength(handle); }
        catch { _approxSize = 0; }
        if (dayChanged)
        {
            _capNoticeWritten = false;
            DeleteOldFiles();
        }
        return true;
    }

    private void DeleteOldFiles()
    {
        try
        {
            var files = Directory.EnumerateFiles(_logDir, FilePrefix + "*" + FileExtension)
                .Where(IsDailyLogName)
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .Skip(RetainedFiles)
                .ToList();

            foreach (var file in files)
            {
                try { File.Delete(file); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"FileLogger: cannot delete '{file}': {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"FileLogger: retention cleanup failed: {ex.Message}");
        }
    }

    /// <summary>Only "framecore-" + 8 digits + ".log" – never deletes foreign files.</summary>
    private static bool IsDailyLogName(string path)
    {
        string name = Path.GetFileName(path);
        if (name.Length != FilePrefix.Length + 8 + FileExtension.Length) return false;
        if (!name.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = FilePrefix.Length; i < FilePrefix.Length + 8; i++)
            if (!char.IsAsciiDigit(name[i])) return false;
        return true;
    }

    private void CloseHandle()
    {
        try { _handle?.Dispose(); } catch { /* ignore */ }
        _handle = null;
    }

    private void RaiseLineWritten(LogLine line)
    {
        var handlers = LineWritten;
        if (handlers == null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<LogLine>)d)(line); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"FileLogger: LineWritten handler threw: {ex.Message}"); }
        }
    }

    private static class FileLoggerNative
    {
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool WriteFile(
            SafeFileHandle hFile,
            byte* lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);
    }
}
