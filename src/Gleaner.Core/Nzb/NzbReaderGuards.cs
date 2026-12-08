using System.Xml;

namespace Gleaner.Core.Nzb;

/// <summary>
/// Limits that keep the NZB reader's memory and time bounded on hostile input (watch folder, drag and drop, command
/// line). Every default is far above what real NZB files need.
/// </summary>
internal sealed record NzbReaderLimits
{
    public static NzbReaderLimits Default { get; } = new();

    /// <summary>Document size in bytes, after decompression.</summary>
    public long MaxDocumentBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Longest piece XmlReader holds in memory at once, in characters (code units): a start tag with its attributes plus
    /// the text after it, or a CDATA section. Real subjects and message-ids are a few hundred characters.
    /// </summary>
    public int MaxTokenChars { get; init; } = 1 << 20;

    /// <summary>Longest element text (meta value, group, message-id) after joining its text and CDATA nodes.</summary>
    public int MaxValueChars { get; init; } = 1 << 20;

    /// <summary>Element nesting; XmlReader keeps state per level. NZB uses four levels (nzb, file, segments, segment).</summary>
    public int MaxDepth { get; init; } = 32;

    /// <summary>Distinct XML names (elements, attributes, prefixes, namespace URIs); NZB uses about twenty.</summary>
    public int MaxNames { get; init; } = 4096;

    /// <summary>Total length of the distinct XML names.</summary>
    public int MaxNameChars { get; init; } = 256 * 1024;

    /// <summary>Segment elements per document, duplicates and unusable ones included (5 million ≈ 3.5 TB of posts).</summary>
    public long MaxSegments { get; init; } = 5_000_000;

    /// <summary>Groups kept per file; further groups are ignored (servers limit cross-posts far below this).</summary>
    public int MaxGroupsPerFile { get; init; } = 100;

    /// <summary>Meta entries kept; further ones are ignored.</summary>
    public int MaxMetaEntries { get; init; } = 256;

    /// <summary>Gzip input: decompressed size from which the expansion ratio is checked.</summary>
    public long CompressionCheckBytes { get; init; } = 16L << 20;

    /// <summary>Gzip input: highest expansion ratio (real NZB files compress about 5-20:1, gzip bombs about 1000:1).</summary>
    public int MaxCompressionRatio { get; init; } = 100;
}

/// <summary>
/// Bounds the pieces XmlReader keeps in memory at once. XmlReader buffers a whole start tag (all attribute values), a
/// whole CDATA section and a text value when it is read; comments, processing instructions and an ignored DTD are
/// skipped without buffering. This state machine follows the markup code unit by code unit and throws
/// <see cref="InvalidDataException"/> when the run since the last '&lt;' (a tag plus the text after it) or a CDATA section
/// gets longer than the limit. Attribute values cannot contain '&lt;', so that run always covers a whole start tag.
/// Comments and processing instructions are only followed so that markup-like text inside them is not misread.
/// </summary>
/// <remarks>
/// Works on ASCII-compatible byte encodings and on UTF-16/UTF-32 code units. Multi-byte characters of UTF-8, Shift_JIS,
/// Big5, GBK and EUC-KR never contain the bytes '&lt;', '!', '-', '?' or '&gt;'; a ']' trail byte (Shift_JIS, Big5, GBK)
/// right before "]&gt;" can at worst end a CDATA section early for the guard, which weakens the limit for that section
/// but never rejects valid input. Text inside an internal DTD subset is counted like element text (harmless: real DTD
/// declarations are short).
/// </remarks>
internal sealed class XmlTokenGuard
{
    private enum State : byte
    {
        Text,
        AfterLt,
        AfterBang,
        AfterBangDash,
        CdataPrefix,
        Cdata,
        Comment,
        Pi,
    }

    private const string CdataOpen = "[CDATA[";

    private readonly long _max;
    private State _state;
    private int _match;
    private long _run;

    public XmlTokenGuard(long maxUnits) => _max = Math.Max(16, maxUnits);

    /// <summary>Feeds single-byte code units, skipping runs that cannot change the state with a vectorized search.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_match == 0)
            {
                int stop = _state switch
                {
                    State.Text => data.IndexOf((byte)'<'),
                    State.Cdata => data.IndexOf((byte)']'),
                    State.Comment => data.IndexOf((byte)'-'),
                    State.Pi => data.IndexOf((byte)'?'),
                    _ => 0,
                };
                int skipped = stop < 0 ? data.Length : stop;
                if (skipped > 0)
                {
                    if (_state is State.Text or State.Cdata) Count(skipped);
                    data = data[skipped..];
                    if (data.IsEmpty) return;
                }
            }
            Step(data[0]);
            data = data[1..];
        }
    }

    /// <summary>Feeds one code unit.</summary>
    public void Step(uint c)
    {
        switch (_state)
        {
            case State.Comment:
                if (c == '-')
                {
                    if (_match < 2) _match++;
                }
                else if (c == '>' && _match == 2)
                {
                    EndConstruct();
                }
                else
                {
                    _match = 0;
                }
                return;
            case State.Pi:
                if (c == '?') _match = 1;
                else if (c == '>' && _match == 1) EndConstruct();
                else _match = 0;
                return;
            case State.Cdata:
                Count(1);
                if (c == ']')
                {
                    if (_match < 2) _match++;
                }
                else if (c == '>' && _match == 2)
                {
                    EndConstruct();
                }
                else
                {
                    _match = 0;
                }
                return;
        }

        if (c == '<')
        {
            _state = State.AfterLt;
            _match = 0;
            _run = 1;
            return;
        }
        Count(1);
        switch (_state)
        {
            case State.AfterLt:
                _state = c == '!' ? State.AfterBang : c == '?' ? State.Pi : State.Text;
                break;
            case State.AfterBang:
                if (c == '-')
                {
                    _state = State.AfterBangDash;
                }
                else if (c == '[')
                {
                    _state = State.CdataPrefix;
                    _match = 1;
                }
                else
                {
                    _state = State.Text;
                }
                break;
            case State.AfterBangDash:
                _state = c == '-' ? State.Comment : State.Text;
                break;
            case State.CdataPrefix:
                if (c == CdataOpen[_match])
                {
                    if (++_match == CdataOpen.Length)
                    {
                        _state = State.Cdata;
                        _match = 0;
                        _run = 0;
                    }
                }
                else
                {
                    _state = State.Text;
                    _match = 0;
                }
                break;
        }
    }

    private void EndConstruct()
    {
        _state = State.Text;
        _match = 0;
        _run = 0;
    }

    private void Count(long units)
    {
        _run += units;
        if (_run > _max)
        {
            throw new InvalidDataException(
                $"Not a valid NZB file: an XML tag, text or CDATA section is longer than {_max / 1024} K characters.");
        }
    }
}

/// <summary>
/// Name table with a budget. XmlReader atomizes every element and attribute name, prefix and namespace URI in its name
/// table and keeps them for the reader's lifetime, so a document with millions of distinct names would grow it without
/// bound. New names beyond the budget raise <see cref="InvalidDataException"/>; known names are always found.
/// </summary>
internal sealed class BoundedNameTable : XmlNameTable
{
    private readonly NameTable _inner = new();
    private readonly int _maxNames;
    private readonly long _maxChars;
    private int _names;
    private long _chars;

    public BoundedNameTable(int maxNames, long maxChars)
    {
        _maxNames = maxNames;
        _maxChars = maxChars;
    }

    public override string Add(char[] key, int start, int len)
    {
        var existing = _inner.Get(key, start, len);
        if (existing is not null) return existing;
        Reserve(len);
        return _inner.Add(key, start, len);
    }

    public override string Add(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var existing = _inner.Get(key);
        if (existing is not null) return existing;
        Reserve(key.Length);
        return _inner.Add(key);
    }

    public override string? Get(char[] key, int start, int len) => _inner.Get(key, start, len);

    public override string? Get(string value) => _inner.Get(value);

    private void Reserve(int length)
    {
        _names++;
        _chars += length;
        if (_names > _maxNames || _chars > _maxChars)
            throw new InvalidDataException("Not a valid NZB file: it uses too many different XML element or attribute names.");
    }
}
