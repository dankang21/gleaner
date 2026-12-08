using System.Globalization;
using System.Text;

namespace Gleaner.Core.Decoding;

/// <summary>
/// A structured MIME header value such as Content-Type or Content-Disposition: the main value (lowercased) and its
/// parameters. Handles quoted strings, unquoted values with spaces (common breakage) and RFC 2231 extended values
/// and continuations (name*=charset'lang'%XX, name*0=..., name*1*=...). Parameter values are NOT RFC 2047-decoded.
/// </summary>
internal sealed class MimeHeaderValue
{
    private const int MaxParameters = 256;
    private const int MaxSection = 999;

    private static readonly MimeHeaderValue Empty = new("", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private readonly Dictionary<string, string> _parameters;

    private MimeHeaderValue(string value, Dictionary<string, string> parameters)
    {
        Value = value;
        _parameters = parameters;
    }

    /// <summary>Main value, trimmed and lowercased ("text/plain", "attachment"); "" when absent.</summary>
    public string Value { get; }

    public IReadOnlyDictionary<string, string> Parameters => _parameters;

    public string? Get(string name) => _parameters.TryGetValue(name, out var v) ? v : null;

    public static MimeHeaderValue Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return Empty;

        int semi = header.IndexOf(';');
        string value = CleanMainValue(semi < 0 ? header : header.Substring(0, semi));
        var raw = new List<(string Name, string Value)>();
        int i = semi < 0 ? header.Length : semi + 1;
        int n = header.Length;
        while (i < n && raw.Count < MaxParameters)
        {
            while (i < n && (header[i] == ';' || char.IsWhiteSpace(header[i]))) i++;
            if (i >= n) break;
            int nameStart = i;
            while (i < n && header[i] != '=' && header[i] != ';') i++;
            string name = header.AsSpan(nameStart, i - nameStart).Trim().ToString().ToLowerInvariant();
            if (i >= n || header[i] == ';') continue; // parameter without a value
            i++;
            while (i < n && (header[i] == ' ' || header[i] == '\t')) i++;

            string paramValue;
            if (i < n && header[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < n && header[i] != '"')
                {
                    if (header[i] == '\\' && i + 1 < n) i++;
                    sb.Append(header[i]);
                    i++;
                }
                i++;
                while (i < n && header[i] != ';') i++; // ignore anything between the closing quote and ';'
                paramValue = sb.ToString();
            }
            else
            {
                int valueStart = i;
                while (i < n && header[i] != ';') i++;
                paramValue = header.AsSpan(valueStart, i - valueStart).Trim().ToString();
            }
            if (name.Length > 0) raw.Add((name, paramValue));
        }

        return new MimeHeaderValue(value, Combine(raw));
    }

    private static string CleanMainValue(string s)
    {
        var sb = new StringBuilder(s.Length);
        int comment = 0;
        foreach (char c in s)
        {
            if (c == '(') comment++;
            else if (c == ')' && comment > 0) comment--;
            else if (comment == 0 && !char.IsWhiteSpace(c) && c != '"') sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>Applies RFC 2231: "name*" and "name*0*", "name*1", ... sections override a plain "name".</summary>
    private static Dictionary<string, string> Combine(List<(string Name, string Value)> raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, SortedDictionary<int, (string Value, bool Extended)>>? sections = null;
        Dictionary<string, string>? extended = null;

        foreach (var (name, value) in raw)
        {
            int star = name.IndexOf('*');
            if (star < 0)
            {
                result.TryAdd(name, value);
                continue;
            }
            string baseName = name.Substring(0, star);
            if (baseName.Length == 0) continue;
            var rest = name.AsSpan(star + 1);
            if (rest.IsEmpty)
            {
                extended ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                extended.TryAdd(baseName, value);
                continue;
            }
            bool isExtended = rest[^1] == '*';
            if (isExtended) rest = rest.Slice(0, rest.Length - 1);
            if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > MaxSection) continue;
            sections ??= new Dictionary<string, SortedDictionary<int, (string, bool)>>(StringComparer.OrdinalIgnoreCase);
            if (!sections.TryGetValue(baseName, out var list)) sections[baseName] = list = new SortedDictionary<int, (string, bool)>();
            list.TryAdd(index, (value, isExtended));
        }

        if (sections is not null)
        {
            foreach (var (baseName, list) in sections)
            {
                using var bytes = new PooledBufferWriter(256);
                string? charset = null;
                int expected = 0;
                foreach (var (index, (value, isExtended)) in list)
                {
                    if (index != expected) break; // sections must be consecutive from 0
                    expected++;
                    if (isExtended)
                    {
                        string payload = value;
                        if (index == 0) payload = SplitCharset(value, out charset);
                        TransferDecoding.DecodePercent(payload, bytes);
                    }
                    else
                    {
                        bytes.Write(Encoding.UTF8.GetBytes(value));
                    }
                }
                if (expected > 0) result[baseName] = HeaderDecoder.DecodeText(bytes.WrittenSpan, charset);
            }
        }

        if (extended is not null)
        {
            foreach (var (baseName, value) in extended)
            {
                string payload = SplitCharset(value, out string? charset);
                using var bytes = new PooledBufferWriter(Math.Max(16, payload.Length));
                TransferDecoding.DecodePercent(payload, bytes);
                result[baseName] = HeaderDecoder.DecodeText(bytes.WrittenSpan, charset);
            }
        }
        return result;
    }

    /// <summary>"charset'language'value" → value (charset out); values without two quotes have no charset.</summary>
    private static string SplitCharset(string value, out string? charset)
    {
        charset = null;
        int q1 = value.IndexOf('\'');
        if (q1 < 0) return value;
        int q2 = value.IndexOf('\'', q1 + 1);
        if (q2 < 0) return value;
        charset = q1 > 0 ? value.Substring(0, q1) : null;
        return value.Substring(q2 + 1);
    }
}
