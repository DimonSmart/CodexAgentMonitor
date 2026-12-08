using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAgentMonitor.Web;

internal static partial class EventRedaction
{
    private const string Mask = "[redacted]";

    public static string Text(string value)
    {
        try
        {
            value = PrivateKeys().Replace(value, Mask);
            value = CookieHeaders().Replace(value, "$1" + Mask);
            value = UrlCredentials().Replace(value, "$1" + Mask + "@");
            value = Authorization().Replace(value, "$1" + Mask);
            value = Assignments().Replace(value, "$1" + Mask);
            return KnownTokens().Replace(value, Mask);
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    public static string Json(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return Format(document.RootElement, indented: true, embeddedDepth: 0);
        }
        catch (JsonException)
        {
            return Mask;
        }
    }

    public static string TextOrJson(string value)
    {
        var first = value.AsSpan().TrimStart();
        if (!first.IsEmpty && first[0] is '{' or '[')
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                return Format(document.RootElement, indented: true, embeddedDepth: 0);
            }
            catch (JsonException)
            {
                return Text(value);
            }
        }
        return Text(value);
    }

    private static string Format(JsonElement element, bool indented, int embeddedDepth)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented });
        Write(writer, element, embeddedDepth);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element, int embeddedDepth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Text(property.Name));
                    if (SensitiveName(property.Name))
                        writer.WriteStringValue(Mask);
                    else
                        Write(writer, property.Value, embeddedDepth);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                var maskNext = false;
                foreach (var item in element.EnumerateArray())
                {
                    if (maskNext)
                        writer.WriteStringValue(Mask);
                    else
                        Write(writer, item, embeddedDepth);
                    maskNext = !maskNext && item.ValueKind == JsonValueKind.String &&
                        item.GetString() is { } flag && flag.StartsWith('-') &&
                        !flag.Contains('=') && SensitiveName(flag);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Embedded(element.GetString()!, embeddedDepth));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string Embedded(string value, int depth)
    {
        var first = value.AsSpan().TrimStart();
        if (first.IsEmpty || first[0] is not ('{' or '['))
            return Text(value);
        if (depth == 4)
            return Mask;

        try
        {
            using var document = JsonDocument.Parse(value);
            return Format(document.RootElement, indented: false, embeddedDepth: depth + 1);
        }
        catch (JsonException)
        {
            return Text(value);
        }
    }

    private static bool SensitiveName(string key)
    {
        var name = string.Concat(key.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        return name is "authorization" or "proxyauthorization" or "cookie" or "setcookie" or "credentials"
            or "apikey" or "privatekey" or "clientsecret" or "connectionstring" or "key" or "pwd" or "passwd"
            || name.EndsWith("password", StringComparison.Ordinal)
            || name.EndsWith("secret", StringComparison.Ordinal)
            || name.EndsWith("token", StringComparison.Ordinal)
            || name.EndsWith("apikey", StringComparison.Ordinal)
            || name.EndsWith("privatekey", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"-----BEGIN [^\r\n]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n]*PRIVATE KEY-----|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateKeys();

    [GeneratedRegex(@"(\b(?:Cookie|Set-Cookie)[ \t]*:[ \t]*)[^\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CookieHeaders();

    [GeneratedRegex(@"(\b[a-z][a-z0-9+.-]*://)[^\s/@:]+:[^\s/@]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(\b(?:Bearer|Basic)[ \t]+)[\w.+/=_-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Authorization();

    [GeneratedRegex(@"((?<![\w-])(?<flag>--?)?[\w-]*(?:password|passwd|secret|token|api[_-]?key|private[_-]?key|authorization|cookie|credentials?|connection[_-]?string|pwd)[""']?(?:\s*[:=]\s*|(?(flag)\s+|(?!))))(?:""(?:`.|\\.|[^""\\])*""|'(?:''|[^'])*'|[^\s,;}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Assignments();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|svcacct-)?[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|AKIA[A-Z0-9]{16}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)\b",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex KnownTokens();
}
