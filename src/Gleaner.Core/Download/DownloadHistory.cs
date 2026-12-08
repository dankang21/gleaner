using System.Globalization;
using System.Text;
using Gleaner.Core.Model;

namespace Gleaner.Core.Download;

/// <summary>
/// Persistent record of downloaded files, keyed by the message-id of the file's first segment, so the article list
/// can show "already downloaded" across sessions (duplicate warning). Append-only text file, one line per entry:
/// "utcTicks\tstatus\tmessageId\tfileName" (tabs/newlines in names replaced). Loaded once at construction; corrupt
/// lines are skipped; the file is compacted to the newest 200,000 entries when it grows past 300,000 lines (an
/// in-memory history is capped the same way). Thread-safe.
/// </summary>
public sealed class DownloadHistory
{
    internal const int DefaultCompactThreshold = 300_000;
    internal const int DefaultCompactKeep = 200_000;

    /// <summary>Longer lines cannot have been written by this class (message-ids are short, names sanitized).</summary>
    private const int MaxLineLength = 8 * 1024;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _lock = new();
    private readonly string? _filePath;
    private readonly int _compactThreshold;
    private readonly int _compactKeep;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _sequence;
    private int _lineCount;
    private int _nextCompactAttempt;

    /// <summary>The backing file is known to end with a line break (this instance wrote its end).</summary>
    private bool _tailVerified;

    /// <param name="filePath">Backing file; null keeps the history in memory only.</param>
    public DownloadHistory(string? filePath)
        : this(filePath, DefaultCompactThreshold, DefaultCompactKeep)
    {
    }

    /// <summary>Test hook: custom compaction limits.</summary>
    internal DownloadHistory(string? filePath, int compactThreshold, int compactKeep)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(compactKeep, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(compactThreshold, compactKeep);
        _compactThreshold = compactThreshold;
        _compactKeep = compactKeep;
        _nextCompactAttempt = compactThreshold;
        if (string.IsNullOrWhiteSpace(filePath)) return;

        _filePath = Path.GetFullPath(filePath);
        Load();
        if (_lineCount > _compactThreshold) Compact();
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary>Lines currently in the backing file (or that would be, for an in-memory history).</summary>
    internal int LineCount
    {
        get { lock (_lock) return _lineCount; }
    }

    public bool Contains(string firstMessageId)
    {
        if (string.IsNullOrEmpty(firstMessageId)) return false;
        lock (_lock) return _entries.ContainsKey(firstMessageId);
    }

    /// <summary>Status recorded for the file, or null when unknown.</summary>
    public FileStatus? GetStatus(string firstMessageId)
    {
        if (string.IsNullOrEmpty(firstMessageId)) return null;
        lock (_lock) return _entries.TryGetValue(firstMessageId, out var entry) ? entry.Status : null;
    }

    public void Add(string firstMessageId, string fileName, FileStatus status)
    {
        ArgumentNullException.ThrowIfNull(firstMessageId);
        string id = Clean(firstMessageId.Trim());
        if (id.Length == 0) return;
        if (!Enum.IsDefined(status)) throw new ArgumentOutOfRangeException(nameof(status));
        string name = Clean(fileName ?? "");
        long ticks = DateTime.UtcNow.Ticks;

        lock (_lock)
        {
            _entries[id] = new Entry(ticks, ++_sequence, status, name);
            _lineCount++;
            if (_filePath is not null) Append(FormatLine(ticks, status, id, name));
            // An in-memory history is capped the same way, so a long session cannot grow it without bound.
            if (_lineCount > _compactThreshold && _lineCount >= _nextCompactAttempt) Compact();
        }
    }

    // ---- internals ------------------------------------------------------------------------------------------

    private readonly record struct Entry(long Ticks, long Sequence, FileStatus Status, string FileName);

    private void Load()
    {
        try
        {
            using var stream = new FileStream(_filePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
            foreach (string line in ReadBoundedLines(reader))
            {
                _lineCount++;
                if (TryParse(line, out string? id, out var entry)) _entries[id] = entry with { Sequence = ++_sequence };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable: start empty (the file is kept; new entries are appended).
        }
    }

    /// <summary>Lines of the reader; over-long lines are returned as "" (and so skipped as corrupt) without being buffered.</summary>
    private static IEnumerable<string> ReadBoundedLines(TextReader reader)
    {
        var buffer = new char[16 * 1024];
        var line = new StringBuilder();
        bool tooLong = false;
        bool pendingCr = false;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            int start = 0;
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c != '\n' && c != '\r')
                {
                    pendingCr = false;
                    continue;
                }
                if (c == '\n' && pendingCr)
                {
                    // second half of CRLF
                    pendingCr = false;
                    start = i + 1;
                    continue;
                }
                AppendBounded(line, buffer, start, i - start, ref tooLong);
                yield return tooLong ? "" : line.ToString();
                line.Clear();
                tooLong = false;
                pendingCr = c == '\r';
                start = i + 1;
            }
            AppendBounded(line, buffer, start, read - start, ref tooLong);
        }
        if (line.Length > 0 || tooLong) yield return tooLong ? "" : line.ToString();
    }

    private static void AppendBounded(StringBuilder line, char[] buffer, int start, int count, ref bool tooLong)
    {
        if (count <= 0 || tooLong) return;
        if (line.Length + count > MaxLineLength)
        {
            tooLong = true;
            line.Clear();
            return;
        }
        line.Append(buffer, start, count);
    }

    private static bool TryParse(string line, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? id, out Entry entry)
    {
        id = null;
        entry = default;
        if (line.Length == 0) return false;
        string[] parts = line.Split('\t', 4);
        if (parts.Length != 4) return false;
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }
        string statusText = parts[1];
        if (statusText.Length == 0 || !char.IsAsciiLetter(statusText[0])
            || !Enum.TryParse(statusText, ignoreCase: true, out FileStatus status) || !Enum.IsDefined(status))
        {
            return false;
        }
        string messageId = parts[2].Trim();
        if (messageId.Length == 0 || messageId.AsSpan().IndexOfAny('\r', '\n') >= 0) return false;
        id = messageId;
        entry = new Entry(ticks, 0, status, parts[3]);
        return true;
    }

    private static string FormatLine(long ticks, FileStatus status, string id, string name) =>
        string.Create(CultureInfo.InvariantCulture, $"{ticks}\t{status}\t{id}\t{name}\n");

    /// <summary>Replaces tabs and line breaks (and other C0 controls) so an entry always stays one well-formed line.</summary>
    private static string Clean(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\0', '\u001F') < 0) return text;
        return string.Create(text.Length, text, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++) dst[i] = src[i] < ' ' ? ' ' : src[i];
        });
    }

    /// <summary>
    /// Appends one line. The first append of this instance (and any after a failed write) makes sure the file ends
    /// with a line break, so a last line without one (truncated write, edited file) cannot swallow the entry; that
    /// check needs read access, which is much slower on Windows, so the lines after it are simply appended.
    /// Persistence is best effort: the in-memory history knows the entry either way.
    /// </summary>
    private void Append(string line)
    {
        byte[] bytes = Utf8.GetBytes(line);
        if (_tailVerified && TryWrite(bytes, checkTail: false)) return;
        // Not checked yet, or the plain append failed (folder gone, partial write, disk full): check and retry once.
        _tailVerified = TryWrite(bytes, checkTail: true);
    }

    private bool TryWrite(byte[] bytes, bool checkTail)
    {
        try
        {
            if (!checkTail)
            {
                using var appender = new FileStream(_filePath!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096);
                appender.Write(bytes);
                return true;
            }

            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var stream = new FileStream(_filePath!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                int last = stream.ReadByte();
                if (last is not ('\n' or '\r')) stream.WriteByte((byte)'\n');
            }
            stream.Write(bytes);
            stream.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Keeps the newest entries (by time, then insertion order) in memory and rewrites the file atomically.</summary>
    private void Compact()
    {
        var newest = _entries
            .OrderByDescending(e => e.Value.Ticks)
            .ThenByDescending(e => e.Value.Sequence)
            .Take(_compactKeep)
            .ToList();
        if (newest.Count < _entries.Count)
        {
            _entries.Clear();
            foreach (var (id, entry) in newest) _entries[id] = entry;
        }
        if (_filePath is null)
        {
            _lineCount = _entries.Count;
            return;
        }

        string temp = _filePath + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            using (var writer = new StreamWriter(stream, Utf8))
            {
                // Oldest first, as an append-only log would have them.
                for (int i = newest.Count - 1; i >= 0; i--)
                {
                    var (id, entry) = newest[i];
                    writer.Write(FormatLine(entry.Ticks, entry.Status, id, entry.FileName));
                }
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _filePath, overwrite: true);
            _lineCount = newest.Count;
            _nextCompactAttempt = _compactThreshold;
            _tailVerified = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Leave the temp file; the next compaction overwrites it.
            }
            // Do not retry on every Add while the file stays locked.
            _nextCompactAttempt = _lineCount + Math.Max(1000, _compactKeep / 10);
        }
    }
}
