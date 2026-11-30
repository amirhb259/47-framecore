using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FrameCore.Core;

/// <summary>
/// Write-ahead journal of reversible system changes – the safety core of the booster.
/// <list type="bullet">
/// <item>Atomic, crash-consistent persistence: the new state is written to <c>&lt;file&gt;.tmp</c> with
///   <see cref="FileOptions.WriteThrough"/> + flush-to-disk and then swapped in via <see cref="File.Replace(string,string,string?,bool)"/>
///   (or <see cref="File.Move(string,string,bool)"/> when no journal exists yet). The journal file is therefore always either the
///   old or the new complete state.</item>
/// <item>Thread-safe (in-process lock) and multi-process safe (app + watchdog): every mutation is a read-modify-write of the
///   file under a named mutex, so concurrent writers never drop each other's entries.</item>
/// <item>Strict write-ahead for <see cref="Record"/>: if the new entry cannot be durably persisted, it is discarded and
///   <see cref="JournalWriteException"/> is thrown – the caller must then NOT apply the system change (a change that is
///   only known in memory could never be reverted by the watchdog or the startup crash recovery).</item>
/// <item>A <see cref="Remove"/> that cannot be persisted is kept in memory and flushed with the next successful write
///   (safe: a leftover entry is merely restored again, restore handlers are idempotent).</item>
/// </list>
/// Public members never throw, except <see cref="Record"/> which throws <see cref="JournalWriteException"/> as described.
/// </summary>
public sealed class ChangeJournal : IChangeJournal
{
    private const string Src = "Journal";
    private const int FormatVersion = 1;
    private const int IoAttempts = 8;
    private static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Reserved Data keys recording which process created an entry (used by the watchdog).</summary>
    internal const string OwnerPidKey = "journal.ownerPid";
    internal const string OwnerStartTimeKey = "journal.ownerStartTime";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // dictionary keys (Data) are kept verbatim
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Readable umlauts in the file; this JSON is never embedded in HTML/JS.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Lazy<long> OwnStartTime = new(() => ProcessIdentity.GetStartTime(Environment.ProcessId));

    private readonly object _sync = new();
    private readonly string _tmpPath;
    private readonly string _guardRoot;
    private readonly string _mutexName;
    private Mutex? _fileMutex;
    private bool _fileMutexUnavailable;

    private List<JournalEntry> _entries = new();
    // Changes that could not be persisted yet; merged into every subsequent write.
    private readonly Dictionary<string, JournalEntry> _unflushedAdds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unflushedRemoves = new(StringComparer.Ordinal);

    public string FilePath { get; }

    public IReadOnlyList<JournalEntry> Entries
    {
        get { lock (_sync) return _entries.ToArray(); }
    }

    public bool HasPendingEntries
    {
        get { lock (_sync) return _entries.Count > 0; }
    }

    /// <summary>
    /// Raised when a persisted mutation turns the journal file from empty to non-empty (true) or back (false). Called
    /// synchronously while the cross-process file lock is held – after the entry is durable and before
    /// <see cref="Record"/> returns (so before the caller applies the change). Used for the reboot recovery
    /// (<see cref="RebootRecovery"/>). Handler exceptions are logged and ignored.
    /// </summary>
    public Action<bool>? PendingStateChanged { get; set; }

    public ChangeJournal(string filePath) : this(filePath, null) { }

    /// <param name="guardRoot">Data folder the junction guard pins writes against (default <see cref="AppPaths.DataDir"/>).
    /// The journal of the product before the rebranding passes its own folder, so an elevated process writes it guarded too.</param>
    public ChangeJournal(string filePath, string? guardRoot)
    {
        string path = string.IsNullOrWhiteSpace(filePath) ? AppPaths.JournalPath : filePath;
        try { path = Path.GetFullPath(path); } catch { /* keep as given */ }
        FilePath = path;
        _tmpPath = path + ".tmp";
        _guardRoot = guardRoot ?? AppPaths.DataDir;

        // One mutex per journal file, shared by all processes of this user session.
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        // The journal of the product before the rebranding keeps its old mutex name – shared with an older process.
        bool legacy = path.StartsWith(Path.GetFullPath(LegacyIdentity.DataDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        _mutexName = (legacy ? @"Local\47ZenkaiBooster.Journal." : @"Local\47FrameCore.Journal.") + Convert.ToHexString(hash, 0, 8);

        lock (_sync)
        {
            try
            {
                using var fileLock = AcquireFileLock();
                var loaded = ReadAuthoritative(out bool recovered);
                _entries = loaded ?? new List<JournalEntry>();
                if (recovered && loaded != null) Persist(_entries);
            }
            catch (Exception ex)
            {
                Log.Error(Src, $"Journal konnte nicht geladen werden: {FilePath}", ex);
                _entries = new List<JournalEntry>();
            }
            Log.Info(Src, $"Journal geladen: {_entries.Count} offene Änderung(en) ({FilePath})");
        }
    }

    /// <summary>
    /// Records a change and persists it durably BEFORE the caller applies the change (write-ahead).
    /// </summary>
    /// <exception cref="JournalWriteException">
    /// The entry could not be written to disk. It is NOT kept (neither in memory nor for a later flush), so the caller
    /// must skip the system change – otherwise a crash/kill would leave a change that nothing can revert.
    /// </exception>
    public JournalEntry Record(string kind, string description, IDictionary<string, string> data)
    {
        var entry = new JournalEntry
        {
            Kind = kind ?? "",
            Description = description ?? "",
            Data = CopyData(data)
        };
        entry.Data[OwnerPidKey] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        entry.Data[OwnerStartTimeKey] = OwnStartTime.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        lock (_sync)
        {
            Exception? cause = null;
            bool persisted = false;
            try
            {
                // Strictly increasing creation time so that "reverse creation order" is unambiguous.
                DateTime now = DateTime.UtcNow;
                DateTime last = _entries.Count > 0 ? _entries.Max(e => e.CreatedUtc) : DateTime.MinValue;
                entry.CreatedUtc = now > last ? now : last.AddTicks(1);

                persisted = Mutate(list => list.Add(entry), added: entry, removedId: null);
            }
            catch (Exception ex)
            {
                cause = ex;
            }

            if (persisted)
            {
                Log.Info(Src, $"Aufgezeichnet [{entry.Kind}] {entry.Description}");
                return entry;
            }

            // Write-ahead violated → forget the entry completely (the change will not be applied, so a later flush
            // must not write a phantom entry that would "restore" a value that was never changed).
            _entries.RemoveAll(e => e.Id == entry.Id);
            _unflushedAdds.Remove(entry.Id);
            _unflushedRemoves.Remove(entry.Id);
            PurgeFromLeftoverTmp(entry.Id);

            string message = $"Änderung [{entry.Kind}] {entry.Description} konnte nicht im Journal gespeichert werden " +
                             $"({FilePath}) – sie wird NICHT angewendet";
            Log.Error(Src, message, cause);
            throw new JournalWriteException(message, cause);
        }
    }

    /// <summary>
    /// Rewrites the current journal state through the same guarded, atomic path as <see cref="Record"/>. A boost must not
    /// start when this fails: every change would be refused (fail closed) and the session would run without any record –
    /// e.g. when the data folder is redirected (app started inside another app's package virtualization) or not writable.
    /// </summary>
    public bool ProbeWritable(out string? error)
    {
        lock (_sync)
        {
            try
            {
                if (Persist(new List<JournalEntry>(_entries))) { error = null; return true; }
                error = "Änderungsjournal konnte nicht geschrieben werden";
            }
            catch (Exception ex) { error = ex.Message; }
            return false;
        }
    }

    public void Remove(string entryId)
    {
        if (string.IsNullOrEmpty(entryId)) return;
        lock (_sync)
        {
            try
            {
                string? description = _entries.FirstOrDefault(e => e.Id == entryId)?.Description;
                bool persisted = Mutate(list => list.RemoveAll(e => e.Id == entryId), added: null, removedId: entryId);
                if (persisted)
                    Log.Debug(Src, $"Eintrag entfernt: {description ?? entryId}");
                else
                    Log.Error(Src, $"Eintrag entfernt: {description ?? entryId} – NUR IM SPEICHER, Journal-Datei nicht schreibbar");
            }
            catch (Exception ex)
            {
                Log.Error(Src, $"Fehler beim Entfernen von Eintrag {entryId}", ex);
                _entries.RemoveAll(e => e.Id == entryId);
                _unflushedAdds.Remove(entryId);
                _unflushedRemoves.Add(entryId);
            }
        }
    }

    public void Reload()
    {
        lock (_sync)
        {
            try
            {
                using var fileLock = AcquireFileLock();
                var disk = ReadAuthoritative(out bool recovered, out bool fileLost);
                if (disk == null)
                {
                    Log.Warn(Src, "Journal-Datei momentan nicht lesbar – bisheriger Stand bleibt erhalten");
                    return;
                }

                bool hadUnflushed = _unflushedAdds.Count > 0 || _unflushedRemoves.Count > 0;
                bool keptKnown = fileLost && KeepKnownEntries(disk);
                ApplyUnflushed(disk);
                if ((hadUnflushed || recovered || keptKnown) && Persist(disk))
                {
                    _unflushedAdds.Clear();
                    _unflushedRemoves.Clear();
                }
                _entries = disk;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Journal konnte nicht neu geladen werden", ex);
            }
        }
    }

    /// <summary>Owner process (pid + creation FILETIME) recorded for an entry; false for entries without owner info.</summary>
    internal static bool TryGetOwner(JournalEntry entry, out int pid, out long startTime)
    {
        pid = 0;
        startTime = 0;
        return entry != null
               && int.TryParse(entry.Get(OwnerPidKey), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out pid)
               && long.TryParse(entry.Get(OwnerStartTimeKey), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out startTime)
               && pid > 0;
    }

    // ------------------------------------------------------------------ mutation core (caller holds _sync)

    /// <summary>Read-modify-write under the cross-process lock. Returns true if the result reached the disk.</summary>
    private bool Mutate(Action<List<JournalEntry>> op, JournalEntry? added, string? removedId)
    {
        using var fileLock = AcquireFileLock();

        // Disk is the source of truth (another process may have changed it); fall back to memory if unreadable.
        var working = ReadAuthoritative(out _, out bool fileLost) ?? new List<JournalEntry>(_entries);
        if (fileLost) KeepKnownEntries(working);
        ApplyUnflushed(working);
        bool wasPending = working.Count > 0;
        op(working);

        bool persisted = Persist(working);
        if (persisted)
        {
            _unflushedAdds.Clear();
            _unflushedRemoves.Clear();
            bool isPending = working.Count > 0;
            if (isPending != wasPending) NotifyPendingState(isPending);
        }
        else
        {
            if (added != null)
            {
                _unflushedAdds[added.Id] = added;
                _unflushedRemoves.Remove(added.Id);
            }
            if (removedId != null)
            {
                _unflushedAdds.Remove(removedId);
                _unflushedRemoves.Add(removedId);
            }
        }
        _entries = working;
        return persisted;
    }

    private void NotifyPendingState(bool hasPending)
    {
        var handler = PendingStateChanged;
        if (handler is null) return;
        try { handler(hasPending); }
        catch (Exception ex) { Log.Warn(Src, "Rückmeldung über offene Änderungen fehlgeschlagen", ex); }
    }

    /// <summary>
    /// A failed <see cref="Persist"/> may leave a complete <c>.tmp</c> that already contains a rejected entry. Because the
    /// <c>.tmp</c> is used as recovery source when the main file is missing/corrupt, the rejected entry is removed from it
    /// (or the file is deleted if it cannot be rewritten) so it can never resurface as a phantom change.
    /// </summary>
    private void PurgeFromLeftoverTmp(string entryId)
    {
        try
        {
            if (!File.Exists(_tmpPath)) return;
            using var fileLock = AcquireFileLock();
            if (TryReadFile(_tmpPath, out var tmpEntries, out _) != ReadOutcome.Ok) return;
            if (tmpEntries.RemoveAll(e => e.Id == entryId) == 0) return;

            try
            {
                var doc = new JournalDocument
                {
                    Version = FormatVersion,
                    WrittenUtc = DateTime.UtcNow,
                    WriterPid = Environment.ProcessId,
                    Entries = tmpEntries.Cast<JournalEntry?>().ToList()
                };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOpts);
                using var pin = PinDirectory();
                using var fs = DataDirGuard.OpenWrite(pin, _tmpPath, FileMode.Create, FileShare.None, writeThrough: true);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Temporäre Journal-Datei konnte nicht bereinigt werden – wird gelöscht", ex);
                using var pin = PinDirectory();
                File.Delete(_tmpPath);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Temporäre Journal-Datei {_tmpPath} konnte nicht bereinigt werden", ex);
        }
    }

    /// <summary>
    /// The journal file was corrupt (quarantined) or has vanished: the disk state is unknown, so every entry this process
    /// still knows is kept. Otherwise such a read by <see cref="Reload"/> (the restore coordinator reloads before restoring)
    /// or by the next <see cref="Mutate"/> would silently drop changes that are applied right now – they could never be
    /// reverted. Keeping an entry that another process had already restored is harmless (restore handlers are idempotent).
    /// Returns true when entries were added.
    /// </summary>
    private bool KeepKnownEntries(List<JournalEntry> list)
    {
        int kept = 0;
        foreach (var known in _entries)
        {
            if (list.Any(e => e.Id == known.Id)) continue;
            list.Add(known);
            kept++;
        }
        if (kept > 0)
        {
            var ordered = list.OrderBy(e => e.CreatedUtc).ToList(); // stable: keeps insertion order on ties
            list.Clear();
            list.AddRange(ordered);
            Log.Warn(Src, $"{kept} bekannte Änderung(en) aus dem Speicher übernommen, da die Journal-Datei beschädigt war oder fehlte");
        }
        return kept > 0;
    }

    private void ApplyUnflushed(List<JournalEntry> list)
    {
        if (_unflushedRemoves.Count > 0)
            list.RemoveAll(e => _unflushedRemoves.Contains(e.Id));
        foreach (var add in _unflushedAdds.Values.OrderBy(e => e.CreatedUtc))
            if (!list.Any(e => e.Id == add.Id)) list.Add(add);
    }

    // ------------------------------------------------------------------ file I/O

    private enum ReadOutcome { Ok, Missing, Corrupt, IoError }

    /// <summary>
    /// Reads the journal. Corrupt file → renamed to <c>.corrupt-&lt;ticks&gt;</c>. If the main file is missing/corrupt, a
    /// complete leftover <c>.tmp</c> (always at least as new as the main file) is used as recovery source.
    /// Returns null only on a transient I/O error (caller keeps its current state).
    /// </summary>
    private List<JournalEntry>? ReadAuthoritative(out bool recovered) => ReadAuthoritative(out recovered, out _);

    /// <param name="recovered">True when the result does not equal the file content (recovered from .tmp or reset).</param>
    /// <param name="fileLost">True when the main file was missing, or corrupt and has been quarantined.</param>
    private List<JournalEntry>? ReadAuthoritative(out bool recovered, out bool fileLost)
    {
        recovered = false;
        fileLost = false;
        var outcome = TryReadFile(FilePath, out var entries, out var error);
        switch (outcome)
        {
            case ReadOutcome.Ok:
                return entries;

            case ReadOutcome.IoError:
                Log.Warn(Src, $"Journal-Datei nicht lesbar: {FilePath}", error);
                return null;

            case ReadOutcome.Corrupt:
                QuarantineCorruptFile(error);
                fileLost = true;
                break;

            case ReadOutcome.Missing:
                fileLost = true;
                break;
        }

        // Missing or corrupt main file → try the temp file of an interrupted write.
        if (File.Exists(_tmpPath) && TryReadFile(_tmpPath, out var tmpEntries, out _) == ReadOutcome.Ok && tmpEntries.Count > 0)
        {
            Log.Warn(Src, $"Journal aus unvollständig abgeschlossenem Schreibvorgang wiederhergestellt ({tmpEntries.Count} Einträge)");
            recovered = true;
            return tmpEntries;
        }
        if (outcome == ReadOutcome.Corrupt) recovered = true; // write a fresh, valid (empty) journal
        return new List<JournalEntry>();
    }

    private static ReadOutcome TryReadFile(string path, out List<JournalEntry> entries, out Exception? error)
    {
        entries = new List<JournalEntry>();
        error = null;
        for (int attempt = 0; attempt < IoAttempts; attempt++)
        {
            try
            {
                byte[] bytes;
                // FileShare.Delete lets another process atomically replace the file while we read it.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
                {
                    bytes = new byte[fs.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = fs.Read(bytes, read, bytes.Length - read);
                        if (n == 0) break;
                        read += n;
                    }
                    if (read != bytes.Length) Array.Resize(ref bytes, read);
                }

                var doc = JsonSerializer.Deserialize<JournalDocument>(bytes, JsonOpts);
                if (doc == null) throw new JsonException("Journal-Dokument ist leer (null).");
                entries = Sanitize(doc.Entries);
                return ReadOutcome.Ok;
            }
            catch (FileNotFoundException) { return ReadOutcome.Missing; }
            catch (DirectoryNotFoundException) { return ReadOutcome.Missing; }
            catch (JsonException ex) { error = ex; return ReadOutcome.Corrupt; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                Thread.Sleep(25 * (attempt + 1)); // sharing violation (AV scanner, concurrent replace) – retry
            }
        }
        return ReadOutcome.IoError;
    }

    private static List<JournalEntry> Sanitize(List<JournalEntry?>? raw)
    {
        var result = new List<JournalEntry>();
        if (raw == null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in raw)
        {
            if (e == null) continue;
            if (string.IsNullOrWhiteSpace(e.Id)) e.Id = Guid.NewGuid().ToString("N");
            if (!seen.Add(e.Id)) continue;
            e.Kind ??= "";
            e.Description ??= "";
            if (e.CreatedUtc.Kind != DateTimeKind.Utc)
                e.CreatedUtc = DateTime.SpecifyKind(e.CreatedUtc.ToUniversalTime(), DateTimeKind.Utc);
            e.Data = CopyData(e.Data);
            result.Add(e);
        }
        return result;
    }

    private static Dictionary<string, string> CopyData(IDictionary<string, string>? data)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data == null) return copy;
        foreach (var kv in data)
            if (kv.Key != null) copy[kv.Key] = kv.Value ?? "";
        return copy;
    }

    private void QuarantineCorruptFile(Exception? cause)
    {
        string target = $"{FilePath}.corrupt-{DateTime.UtcNow.Ticks}";
        try
        {
            using (PinDirectory()) File.Move(FilePath, target);
            Log.Error(Src, $"Journal-Datei beschädigt – umbenannt nach {target}; es wird mit einem leeren Journal fortgefahren", cause);
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Journal-Datei beschädigt und konnte nicht umbenannt werden ({FilePath}); sie wird überschrieben", ex);
        }
    }

    private bool Persist(List<JournalEntry> entries)
    {
        byte[] bytes;
        try
        {
            var doc = new JournalDocument
            {
                Version = FormatVersion,
                WrittenUtc = DateTime.UtcNow,
                WriterPid = Environment.ProcessId,
                Entries = entries.Cast<JournalEntry?>().ToList()
            };
            bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOpts);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Journal konnte nicht serialisiert werden", ex);
            return false;
        }

        Exception? last = null;
        for (int attempt = 0; attempt < IoAttempts; attempt++)
        {
            try
            {
                // Pins the folder (creating it if needed) so an elevated writer cannot be redirected by a junction
                // planted in the user-writable data dir; the rename below happens inside the pinned folder.
                using var pin = PinDirectory();

                using (var fs = DataDirGuard.OpenWrite(pin, _tmpPath, FileMode.Create, FileShare.None, writeThrough: true))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(FilePath))
                {
                    try
                    {
                        File.Replace(_tmpPath, FilePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    catch (FileNotFoundException) when (!File.Exists(FilePath) && File.Exists(_tmpPath))
                    {
                        File.Move(_tmpPath, FilePath, overwrite: true); // target vanished in between
                    }
                }
                else
                {
                    File.Move(_tmpPath, FilePath, overwrite: true);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(30 * (attempt + 1));
            }
            catch (Exception ex)
            {
                last = ex;
                break;
            }
        }
        Log.Error(Src, $"Journal konnte nicht gespeichert werden: {FilePath}", last);
        return false;
    }

    /// <summary>
    /// Pins the journal folder (<see cref="DataDirGuard"/>) for a write, rename or delete. Throws
    /// <see cref="IOException"/> when the folder chain is not plain (junction/symlink) – the operation is then refused.
    /// </summary>
    private DirectoryPin PinDirectory()
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(FilePath)) ?? throw new IOException("Journal-Pfad ohne Ordner.");
        return DataDirGuard.Pin(dir, _guardRoot, log: true)
               ?? throw new IOException($"Journal-Ordner '{dir}' ist kein gewöhnlicher Ordner – Schreibzugriff verweigert.");
    }

    // ------------------------------------------------------------------ cross-process lock

    private FileLockScope AcquireFileLock()
    {
        if (_fileMutex == null && !_fileMutexUnavailable)
        {
            try
            {
                _fileMutex = new Mutex(false, _mutexName);
            }
            catch (Exception ex)
            {
                // e.g. created by an elevated process and not accessible from a non-elevated one.
                // Reads stay safe thanks to atomic replace; this process does not write in that situation.
                _fileMutexUnavailable = true;
                Log.Debug(Src, $"Prozessübergreifende Journal-Sperre nicht verfügbar ({ex.GetType().Name}) – fahre ohne fort");
            }
        }
        if (_fileMutex == null) return default;

        try
        {
            if (_fileMutex.WaitOne(CrossProcessLockTimeout)) return new FileLockScope(_fileMutex);
            Log.Warn(Src, "Zeitüberschreitung beim Warten auf die Journal-Sperre – fahre ohne fort");
            return default;
        }
        catch (AbandonedMutexException)
        {
            // Previous owner died while holding it; the file itself is still consistent (atomic replace).
            return new FileLockScope(_fileMutex);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Journal-Sperre konnte nicht belegt werden – fahre ohne fort", ex);
            return default;
        }
    }

    private readonly struct FileLockScope : IDisposable
    {
        private readonly Mutex? _owned;
        public FileLockScope(Mutex owned) => _owned = owned;

        public void Dispose()
        {
            if (_owned == null) return;
            try { _owned.ReleaseMutex(); } catch { /* not owned by this thread anymore – nothing to do */ }
        }
    }

    // ------------------------------------------------------------------ file format

    internal sealed class JournalDocument
    {
        public int Version { get; set; }
        public DateTime WrittenUtc { get; set; }
        public int WriterPid { get; set; }
        public List<JournalEntry?>? Entries { get; set; }
    }
}

/// <summary>
/// Thrown by <see cref="ChangeJournal.Record"/> when an entry could not be durably persisted (write-ahead violated).
/// The entry is not kept; the caller must not apply the corresponding system change (log and skip it).
/// </summary>
public sealed class JournalWriteException : IOException
{
    public JournalWriteException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
