using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CrystalCode.Defaults.Compiler;

internal static class YamlSource
{
    private const int MaxDepth = 64;
    private const int MaxExpandedNodes = 250_000;
    private const string TagPrefix = "tag:yaml.org,2002:";
    // Match the existing Psych builder's implicit scalar types, not .NET's number syntax.
    private static readonly Regex Integer = new(@"\A[+-]?(?:0|[1-9][0-9_,]*|0[0-7_]+|0b[01_]+|0x[0-9a-fA-F_]+)\z");
    private static readonly Regex Float = new(@"\A[+-]?(?:[0-9][0-9_,]*\.[0-9_]*|\.[0-9][0-9_]*)(?:[eE][+-][0-9]+)?\z");
    private static readonly Regex Date = new(@"\A[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:\z|[Tt \t])");

    public static JsonElement Read(TextReader reader)
    {
        var stream = new YamlStream();
        stream.Load(reader);
        if (stream.Documents.Count != 1)
        {
            throw new SourceException(Mark.Empty, Mark.Empty, "Expected exactly one YAML document.");
        }

        return JsonSerializer.SerializeToElement(new Expansion().Convert(stream.Documents[0].RootNode));
    }

    private static object? Scalar(YamlScalarNode scalar)
    {
        var text = scalar.Value ?? "";
        var tag = scalar.Tag.IsEmpty ? "" : scalar.Tag.Value;
        if (tag == TagPrefix + "str" || (tag.Length == 0 && scalar.Style != ScalarStyle.Plain))
        {
            return text;
        }

        var lower = text.ToLowerInvariant();
        var number = text.Replace("_", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal);
        if ((tag is "" or TagPrefix + "null") && lower is "" or "null" or "~")
        {
            return null;
        }
        if (tag is "" or TagPrefix + "bool")
        {
            if (lower is "true" or "yes" or "on")
            {
                return true;
            }
            if (lower is "false" or "no" or "off")
            {
                return false;
            }
        }
        if ((tag is "" or TagPrefix + "int") && Integer.IsMatch(text))
        {
            return JsonSerializer.Deserialize<JsonElement>(ParseInteger(number).ToString(CultureInfo.InvariantCulture));
        }
        if (tag == TagPrefix + "float" || (tag.Length == 0 && Float.IsMatch(text)))
        {
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real))
            {
                throw Invalid(scalar, "Expected a finite number.");
            }
            // Keep a floating-point scalar distinct from an integer even if its value is whole.
            var json = real.ToString("R", CultureInfo.InvariantCulture);
            return JsonSerializer.Deserialize<JsonElement>(json.Contains('.') || json.Contains('E') ? json : json + ".0");
        }
        if (tag.Length > 0 || lower is ".nan" or ".inf" or "+.inf" or "-.inf" || Date.IsMatch(text))
        {
            throw Invalid(scalar, "Use a JSON-compatible scalar or quote it as a string.");
        }
        return text;
    }

    private static BigInteger ParseInteger(string number)
    {
        var digits = number.AsSpan().TrimStart('+').TrimStart('-');
        var (radix, offset) = digits switch
        {
            ['0', 'b', ..] => (2, 2),
            ['0', 'x', ..] => (16, 2),
            ['0', _, ..] => (8, 1),
            _ => (10, 0)
        };
        var value = BigInteger.Zero;
        foreach (var digit in digits[offset..])
        {
            value = value * radix + (char.IsAsciiDigit(digit) ? digit - '0' : char.ToLowerInvariant(digit) - 'a' + 10);
        }
        return number[0] == '-' ? -value : value;
    }

    private static SourceException Invalid(YamlNode node, string message) => new(node.Start, node.End, message);

    internal sealed class SourceException(Mark start, Mark end, string message) : YamlException(start, end, message);

    private sealed class Expansion
    {
        private readonly HashSet<YamlNode> _parents = new(ReferenceEqualityComparer.Instance);
        private int _nodes;

        public object? Convert(YamlNode node)
        {
            if (++_nodes > MaxExpandedNodes || _parents.Count >= MaxDepth || !_parents.Add(node))
            {
                throw Invalid(node, "YAML contains recursive aliases or exceeds expansion limits.");
            }
            try
            {
                return node switch
                {
                    YamlScalarNode scalar => Scalar(scalar),
                    YamlMappingNode map when map.Tag.IsEmpty || map.Tag.Value == TagPrefix + "map" => Mapping(map),
                    YamlSequenceNode sequence when sequence.Tag.IsEmpty || sequence.Tag.Value == TagPrefix + "seq" => sequence.Children.Select(Convert).ToArray(),
                    _ => throw Invalid(node, "Unsupported YAML node or tag.")
                };
            }
            finally
            {
                _parents.Remove(node);
            }
        }

        private Dictionary<string, object?> Mapping(YamlMappingNode map)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            var explicitKeys = new HashSet<string>(StringComparer.Ordinal);
            var merged = false;
            foreach (var (key, value) in map.Children)
            {
                if (key is YamlScalarNode { Value: "<<" } merge &&
                    (merge.Tag.IsEmpty ? merge.Style == ScalarStyle.Plain : merge.Tag.Value == TagPrefix + "merge"))
                {
                    if (merged || explicitKeys.Count > 0)
                    {
                        throw Invalid(key, "Put a single << first so explicit fields override inherited values.");
                    }
                    merged = true;
                    Merge(result, Convert(value), value);
                }
                else
                {
                    if (key is not YamlScalarNode scalar || Scalar(scalar) is not string name)
                    {
                        throw Invalid(key, "Mapping keys must be strings; quote ambiguous keys.");
                    }
                    if (!explicitKeys.Add(name))
                    {
                        throw Invalid(key, "Duplicate YAML mapping key.");
                    }
                    result[name] = Convert(value);
                }
            }
            return result;
        }

        private static void Merge(Dictionary<string, object?> result, object? value, YamlNode node)
        {
            var maps = value is object?[] items ? items : [value];
            foreach (var item in maps)
            {
                if (item is not Dictionary<string, object?> map)
                {
                    throw Invalid(node, "<< requires a mapping or a sequence of mappings.");
                }
                foreach (var (key, child) in map)
                {
                    result.TryAdd(key, child);
                }
            }
        }
    }
}
