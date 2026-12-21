using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrystalCode.Defaults.Compiler;

internal static class EndpointRules
{
    private static readonly Regex HeaderName = new(@"\A[A-Za-z0-9!#$%&'*+.^_`|~-]+\z");
    private static readonly Regex HeaderControls = new(@"[\x00-\x08\x0a-\x1f\x7f]");
    private static readonly HashSet<string> ReservedHeaders = new(["proxy-authorization", "transfer-encoding", "connection"], StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> OfficialHosts = new()
    {
        ["anthropic"] = "api.anthropic.com",
        ["gemini"] = "generativelanguage.googleapis.com",
        ["responses"] = "api.openai.com"
    };
    private const int AnthropicExpiryHours = 2160;
    private const int ResponsesExpiryHours = 720;

    public static void Validate(Dictionary<string, JsonElement> fields, string protocol, Uri? uri,
        string kind, string path, Diagnostics diagnostics)
    {
        var options = ReadOptions(fields.GetValueOrDefault("options"), protocol, $"{path}.options", diagnostics);
        var filesApi = CatalogValidator.IsTrue(options.GetValueOrDefault("filesApi"));
        if (filesApi && (kind == "authentication" || fields.GetValueOrDefault("requiresApiKey").ValueKind == JsonValueKind.False
            || !IsOfficialFilesUri(uri, protocol)))
        {
            diagnostics.Error($"{path}.options.filesApi", "Files API requires an official endpoint and API key authentication.");
        }
        var expiry = CatalogValidator.Number(options.GetValueOrDefault("fileExpiryHours"));
        if (expiry is not null && (!filesApi || options.GetValueOrDefault("fileReuse").ValueKind == JsonValueKind.False
            || expiry < 1 || expiry > (protocol == "anthropic" ? AnthropicExpiryHours : ResponsesExpiryHours)))
        {
            diagnostics.Error($"{path}.options.fileExpiryHours", "Expected reusable Files API uploads and an expiry within the protocol limit.");
        }
        CheckHeaders(fields.GetValueOrDefault("httpHeaders"), $"{path}.httpHeaders", diagnostics);
    }

    private static Dictionary<string, JsonElement> ReadOptions(JsonElement options, string protocol, string path, Diagnostics diagnostics)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in CatalogValidator.Properties(options))
        {
            var location = Diagnostics.Member(path, option.Name);
            if (!seen.Add(option.Name))
            {
                diagnostics.Error(location, "Duplicate endpoint option (option names are case-insensitive).");
                continue;
            }
            var value = option.Value;
            var (valid, expected) = option.Name.ToLowerInvariant() switch
            {
                "thinkingdisplay" when protocol == "anthropic" =>
                    (CatalogValidator.Normalized(CatalogValidator.String(value)) is "summarized" or "omitted", "summarized or omitted"),
                "fileexpiryhours" when protocol is "anthropic" or "responses" =>
                    (CatalogValidator.Number(value) is >= int.MinValue and <= int.MaxValue, "a 32-bit integer"),
                "fileuploadstrategy" => (CatalogValidator.String(value) is "auto" or "always" or "largeOnly", "auto, always, or largeOnly"),
                "fileuploadthreshold" => (CatalogValidator.Number(value) is >= 1 and <= int.MaxValue, "a positive 32-bit byte count"),
                "filesapi" or "tokencounting" or "filereuse" when OfficialHosts.ContainsKey(protocol) =>
                    (value.ValueKind is JsonValueKind.True or JsonValueKind.False, "a boolean"),
                _ => (false, null)
            };
            if (valid)
            {
                values.Add(option.Name, value);
            }
            else
            {
                diagnostics.Error(location, expected is null ? "Unknown endpoint option or option not supported by this protocol." : $"Expected {expected}.");
            }
        }
        return values;
    }

    private static bool IsOfficialFilesUri(Uri? uri, string protocol) =>
        uri is { Scheme: "https", IsDefaultPort: true, Query.Length: 0, Fragment.Length: 0 }
        && OfficialHosts.GetValueOrDefault(protocol) == uri.Host
        && (uri.AbsolutePath is "/v1" or "/v1/" || (protocol == "gemini" && uri.AbsolutePath is "/v1beta" or "/v1beta/"));

    private static void CheckHeaders(JsonElement headers, string path, Diagnostics diagnostics)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in CatalogValidator.Properties(headers))
        {
            var location = Diagnostics.Member(path, header.Name);
            if (!seen.Add(header.Name))
            {
                diagnostics.Error(location, "Duplicate header name (header names are case-insensitive).");
            }
            if (!HeaderName.IsMatch(header.Name))
            {
                diagnostics.Error(location, "Invalid header name.");
            }
            else if (ReservedHeaders.Contains(header.Name))
            {
                diagnostics.Error(location, "Reserved header name.");
            }
            if (header.Value.ValueKind != JsonValueKind.Null &&
                (CatalogValidator.String(header.Value) is not { } text || HeaderControls.IsMatch(text)))
            {
                diagnostics.Error(location, "Expected a string without invalid control characters, or null.");
            }
        }
    }
}
