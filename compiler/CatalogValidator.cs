using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrystalCode.Defaults.Compiler;

internal sealed class CatalogValidator(Diagnostics diagnostics)
{
    private static readonly Regex ProviderId = new(@"\A[a-z0-9_-]+\z");
    private static readonly Regex Token = new(@"\A[a-z][a-z0-9_-]*\z");
    private static readonly Regex KeyReference = new(@"\A\{(?:env|file):[^{}]*[^{}\s][^{}]*\}\z");
    private static readonly HashSet<string> Protocols = ["deepseek", "openai", "responses", "anthropic", "gemini", "ollama"];
    private static readonly HashSet<string> RemovedSampling = new(["temperature", "topp", "top_p", "topk", "top_k"], StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, JsonValueKind> ProviderFields = Schema(
        strings: ["type", "integration", "protocol", "baseUri", "organization", "project", "tokenLimit", "apiKeyEnvironment", "apiKey"],
        booleans: ["replayReasoningContent", "requireAssistantContent", "requiresApiKey"],
        objects: ["models", "resourceTrim", "options", "body", "httpHeaders"], arrays: ["nativeTools"]);
    private static readonly Dictionary<string, JsonValueKind> ModelFields = Schema(
        integers: ["contextWindow", "maxTokens"], arrays: ["contextWindows", "thinkingEfforts", "serviceTiers", "speeds", "nativeTools"],
        booleans: ["thinking", "thinkingCanDisable", "imageInput", "audioInput", "videoInput", "fileInput", "textTools"],
        objects: ["options", "body", "responses"]);
    private static readonly Dictionary<string, JsonValueKind> ResponsesFields = Schema(booleans:
        ["systemAsInstructions", "includeEncryptedReasoning", "omitMaxOutputTokens", "systemAsDeveloper", "sessionAffinity",
         "promptCacheKey", "turnAffinity", "clientRequestId", "omitSampling"]);
    private static readonly Dictionary<string, JsonValueKind> TrimFields = Schema(
        integers: ["keepRecent", "slack", "maxBytes"], booleans: ["includeUserResources"]);
    private readonly HashSet<string> _providers = new(StringComparer.OrdinalIgnoreCase);

    public void Validate(JsonElement catalog, string path, string stem)
    {
        if (catalog.ValueKind != JsonValueKind.Object || catalog.GetPropertyCount() != 1 || !catalog.TryGetProperty(stem, out _))
        {
            diagnostics.Error(path, "Expected exactly one provider id matching the filename stem.");
        }
        foreach (var provider in Properties(catalog))
        {
            var location = Diagnostics.Member(path, provider.Name);
            if (!ProviderId.IsMatch(Normalized(provider.Name)))
            {
                diagnostics.Error(location, "Provider id must use letters, digits, hyphens, or underscores.");
            }
            if (!_providers.Add(provider.Name.Trim()))
            {
                diagnostics.Error(location, "Provider id is defined more than once.");
            }
            var protocols = new HashSet<string>(StringComparer.Ordinal);
            var models = new HashSet<string>(StringComparer.Ordinal);
            if (provider.Value.ValueKind == JsonValueKind.Array)
            {
                if (provider.Value.GetArrayLength() == 0)
                {
                    diagnostics.Error(location, "Expected at least one protocol variant.");
                }
                foreach (var (index, variant) in provider.Value.EnumerateArray().Index())
                {
                    Provider(variant, $"{location}[{index}]", protocols, models);
                }
            }
            else
            {
                Provider(provider.Value, location, protocols, models);
            }
        }
    }

    private void Provider(JsonElement document, string path, HashSet<string> protocols, HashSet<string> modelIds)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Error(path, "Expected a provider object.");
            return;
        }
        var fields = Fields(document, ProviderFields, path);
        var protocol = Normalized(String(fields.GetValueOrDefault("protocol")));
        const int maxProtocolLength = 64;
        if (protocol.Length > maxProtocolLength || !Token.IsMatch(protocol))
        {
            diagnostics.Error($"{path}.protocol", "Expected a built-in protocol or a valid plugin protocol token.");
        }
        else if (!protocols.Add(protocol))
        {
            diagnostics.Error($"{path}.protocol", "Protocol is configured more than once for this provider.");
        }
        else if (!Protocols.Contains(protocol))
        {
            diagnostics.Report(Severity.Warning, $"{path}.protocol", "Plugin protocol; runtime support depends on an installed plugin.");
        }

        var uri = BaseUri(String(fields.GetValueOrDefault("baseUri")), $"{path}.baseUri");
        var kind = Normalized(String(fields.GetValueOrDefault("type")));
        var integration = Normalized(String(fields.GetValueOrDefault("integration")));
        var models = fields.GetValueOrDefault("models");
        var hasModels = models.ValueKind == JsonValueKind.Object && models.GetPropertyCount() > 0;
        if (kind == "authentication")
        {
            if (integration.Length == 0)
            {
                diagnostics.Error($"{path}.integration", "Authentication providers require an integration.");
            }
            if (!hasModels)
            {
                diagnostics.Error($"{path}.models", "Authentication providers must list their own models.");
            }
        }
        else if (kind is not ("" or "default" or "key"))
        {
            diagnostics.Error($"{path}.type", "Expected default, key, or authentication.");
        }
        else if (integration.Length > 0)
        {
            diagnostics.Error($"{path}.integration", "Only authentication providers can name an integration.");
        }
        else if (!hasModels && !HasInvalidField(document, fields, "models"))
        {
            diagnostics.Report(Severity.Warning, $"{path}.models", "This endpoint lists no selectable models of its own.");
        }
        if (Normalized(String(fields.GetValueOrDefault("tokenLimit"))) is not ("" or "max_tokens" or "max_completion_tokens"))
        {
            diagnostics.Error($"{path}.tokenLimit", "Expected max_tokens or max_completion_tokens.");
        }
        var key = String(fields.GetValueOrDefault("apiKey"))?.Trim();
        if (!string.IsNullOrEmpty(key) && !KeyReference.IsMatch(key))
        {
            diagnostics.Error($"{path}.apiKey", "Do not store a literal API key; use apiKeyEnvironment.");
        }
        EndpointRules.Validate(fields, protocol, uri, kind, path, diagnostics);
        CheckTools(fields.GetValueOrDefault("nativeTools"), $"{path}.nativeTools");
        var trim = Fields(fields.GetValueOrDefault("resourceTrim"), TrimFields, $"{path}.resourceTrim");
        Range(trim, "keepRecent", 1, int.MaxValue, $"{path}.resourceTrim");
        Range(trim, "slack", 0, int.MaxValue, $"{path}.resourceTrim");
        Range(trim, "maxBytes", 0, long.MaxValue, $"{path}.resourceTrim");
        foreach (var model in Properties(models))
        {
            var location = Diagnostics.Member($"{path}.models", model.Name);
            if (string.IsNullOrWhiteSpace(model.Name))
            {
                diagnostics.Error(location, "Model id cannot be blank.");
            }
            if (!modelIds.Add(model.Name))
            {
                diagnostics.Error(location, "Model id is configured more than once for this provider.");
            }
            Model(model.Value, protocol, location);
        }
    }

    private void Model(JsonElement document, string protocol, string path)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Error(path, "Expected a model object.");
            return;
        }
        var fields = Fields(document, ModelFields, path);
        var context = Number(fields.GetValueOrDefault("contextWindow"));
        if (context is null or < 1 or > int.MaxValue)
        {
            if (!HasInvalidField(document, fields, "contextWindow"))
            {
                diagnostics.Error($"{path}.contextWindow", "Required; expected a positive 32-bit integer.");
            }
        }
        else if (Properties(document).All(field => field.Name.Equals("contextWindow", StringComparison.OrdinalIgnoreCase)
            || field.Name.Equals("contextWindows", StringComparison.OrdinalIgnoreCase)))
        {
            diagnostics.Report(Severity.Hint, path, "Only context window metadata is declared for this model.");
        }
        Range(fields, "maxTokens", 1, int.MaxValue, path);
        var seen = new HashSet<long>();
        foreach (var (index, value) in Items(fields.GetValueOrDefault("contextWindows")).Index())
        {
            var location = $"{path}.contextWindows[{index}]";
            var window = Number(value);
            if (window is not (>= 1 and <= int.MaxValue))
            {
                diagnostics.Error(location, "Expected a positive 32-bit integer.");
                continue;
            }
            if (context is >= 1 and <= int.MaxValue && window > context)
            {
                diagnostics.Error(location, "Cannot exceed contextWindow.");
            }
            if (!seen.Add(window.Value))
            {
                diagnostics.Error(location, "Duplicate context window.");
            }
        }

        if (Items(fields.GetValueOrDefault("thinkingEfforts")).Any() && !IsTrue(fields.GetValueOrDefault("thinking")))
        {
            diagnostics.Error($"{path}.thinkingEfforts", "Requires thinking to be enabled.");
        }
        foreach (var name in new[] { "thinkingEfforts", "serviceTiers", "speeds" })
        {
            CheckTokens(fields.GetValueOrDefault(name), name, $"{path}.{name}");
        }
        if (IsTrue(fields.GetValueOrDefault("textTools")) && protocol != "responses")
        {
            diagnostics.Error($"{path}.textTools", "Only the responses protocol supports text tools.");
        }
        var responses = fields.GetValueOrDefault("responses");
        if (responses.ValueKind == JsonValueKind.Object)
        {
            if (protocol != "responses")
            {
                diagnostics.Error($"{path}.responses", "Only the responses protocol supports request switches.");
            }
            var switches = Fields(responses, ResponsesFields, $"{path}.responses");
            if (HasValue(switches.GetValueOrDefault("omitSampling")))
            {
                diagnostics.Error($"{path}.responses.omitSampling", "Removed; use omitMaxOutputTokens to omit the output token cap.");
            }
        }
        foreach (var option in Properties(fields.GetValueOrDefault("options")).Where(option => RemovedSampling.Contains(option.Name)))
        {
            diagnostics.Error(Diagnostics.Member($"{path}.options", option.Name), "Removed option; use body for request parameters.");
        }
        CheckTools(fields.GetValueOrDefault("nativeTools"), $"{path}.nativeTools");
    }

    private void CheckTools(JsonElement value, string path)
    {
        foreach (var (index, tool) in Items(value).Index())
        {
            if (tool.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Error($"{path}[{index}]", "Expected a native tool object.");
            }
        }
    }

    private void CheckTokens(JsonElement values, string field, string path)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index, value) in Items(values).Index())
        {
            var token = Normalized(String(value));
            if (field == "thinkingEfforts" && token is "default" or "off" or "none")
            {
                continue; // The runtime ignores host sentinels in model effort lists.
            }
            if (!Token.IsMatch(token) || (field != "thinkingEfforts" && token == "unset"))
            {
                diagnostics.Error($"{path}[{index}]", "Expected a valid token for this field.");
            }
            else if (!seen.Add(token))
            {
                diagnostics.Error($"{path}[{index}]", "Duplicate token after normalization.");
            }
        }
    }

    private Uri? BaseUri(string? value, string path)
    {
        var text = value?.Trim();
        if (text is not null && Regex.IsMatch(text, @"\Ahttps?://[^/?#@]+(?:[/?#]|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            && !text.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == '\\')
            && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && uri.Host.Length > 0 && uri.Port != 0)
        {
            return uri;
        }
        diagnostics.Error(path, "Expected an absolute HTTP(S) URI without credentials.");
        return null;
    }

    private void Range(Dictionary<string, JsonElement> fields, string name, long min, long max, string path)
    {
        var value = fields.GetValueOrDefault(name);
        var number = Number(value);
        if (HasValue(value) && (number is null || number < min || number > max))
        {
            diagnostics.Error($"{path}.{name}", $"Expected an integer from {min} to {max}.");
        }
    }

    private Dictionary<string, JsonElement> Fields(JsonElement document, Dictionary<string, JsonValueKind> schema, string path)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in Properties(document))
        {
            var location = Diagnostics.Member(path, field.Name);
            if (!schema.TryGetValue(field.Name, out var kind))
            {
                diagnostics.Error(location, RemovedSampling.Contains(field.Name) ? "Unknown field. Use body for request parameters." : "Unknown field.");
            }
            else if (!seen.Add(field.Name))
            {
                diagnostics.Error(location, "Duplicate field (field names are case-insensitive).");
            }
            else if (HasValue(field.Value) && !Matches(field.Value, kind))
            {
                var expected = kind switch
                {
                    JsonValueKind.String => "a string",
                    JsonValueKind.True => "a boolean",
                    JsonValueKind.Number => "an integer",
                    JsonValueKind.Array => "an array",
                    _ => "an object"
                };
                diagnostics.Error(location, $"Expected {expected}.");
            }
            else
            {
                fields.Add(field.Name, field.Value);
            }
        }
        return fields;
    }

    private static bool Matches(JsonElement value, JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => value.ValueKind == kind && !value.GetRawText().Contains('.') && !value.GetRawText().Contains('e', StringComparison.OrdinalIgnoreCase),
        JsonValueKind.True => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == kind
    };

    private static bool HasInvalidField(JsonElement document, Dictionary<string, JsonElement> fields, string name) =>
        !fields.ContainsKey(name) && Properties(document).Any(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, JsonValueKind> Schema(string[]? strings = null, string[]? booleans = null,
        string[]? objects = null, string[]? arrays = null, string[]? integers = null)
    {
        var fields = new Dictionary<string, JsonValueKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var (names, kind) in new[] { (strings, JsonValueKind.String), (booleans, JsonValueKind.True),
                     (objects, JsonValueKind.Object), (arrays, JsonValueKind.Array), (integers, JsonValueKind.Number) })
        {
            foreach (var name in names ?? [])
            {
                fields.Add(name, kind);
            }
        }
        return fields;
    }

    internal static IEnumerable<JsonProperty> Properties(JsonElement value) => value.ValueKind == JsonValueKind.Object ? value.EnumerateObject() : [];
    private static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    internal static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static string Normalized(string? value) => value?.Trim().ToLowerInvariant() ?? "";
    internal static bool HasValue(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    internal static bool IsTrue(JsonElement value) => value.ValueKind == JsonValueKind.True;
    internal static long? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
