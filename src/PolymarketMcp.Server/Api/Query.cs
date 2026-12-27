using System.Collections;
using System.Globalization;
using System.Text;

namespace PolymarketMcp.Server.Api;

/// <summary>Query string builder. Skips nulls, repeats array values, and formats invariantly.</summary>
public sealed class Query : IEnumerable
{
    private readonly StringBuilder _text = new();

    public void Add(string name, object? value)
    {
        switch (value)
        {
            case null or "":
                return;
            case string s:
                Append(name, s);
                return;
            case bool b:
                Append(name, b ? "true" : "false");
                return;
            case DateTimeOffset d:
                Append(name, d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                return;
            case IEnumerable many:
                foreach (var item in many) Add(name, item);
                return;
            default:
                Append(name, Convert.ToString(value, CultureInfo.InvariantCulture)!);
                return;
        }
    }

    private void Append(string name, string value) =>
        _text.Append(_text.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));

    public override string ToString() => _text.ToString();
    public IEnumerator GetEnumerator() => _text.ToString().GetEnumerator();
}
