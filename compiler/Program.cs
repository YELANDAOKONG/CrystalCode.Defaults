using System.Text;
using System.Text.Json;

using YamlDotNet.Core;

namespace CrystalCode.Defaults.Compiler;

internal static class Program
{
    private const int ValidationFailed = 1;
    private const int FatalFailure = 2;

    public static int Main(string[] args)
    {
        var rich = true;
        var warnings = true;
        var hints = true;
        var help = false;
        string? source = null;
        string? argumentError = null;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--format" when index + 1 < args.Length && args[index + 1] is "rich" or "text":
                    rich = args[++index] == "rich";
                    break;
                case "--format":
                    argumentError = "--format requires rich or text.";
                    break;
                case "--source-dir" when index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal):
                    source = args[++index];
                    break;
                case "--source-dir":
                    argumentError = "--source-dir requires a directory.";
                    break;
                case "--no-warnings":
                    warnings = false;
                    break;
                case "--no-hints":
                    hints = false;
                    break;
                case "--help" or "-h":
                    help = true;
                    break;
                default:
                    argumentError ??= "Unknown argument. Use --help for usage.";
                    break;
            }
        }

        var diagnostics = new Diagnostics(rich, warnings, hints);
        if (argumentError is not null)
        {
            diagnostics.Report(Severity.Fatal, "arguments", argumentError);
            return FatalFailure;
        }
        if (help)
        {
            Console.WriteLine("Usage: dotnet run --project compiler -- [--source-dir PATH] [--format rich|text] [--no-warnings] [--no-hints]");
            Console.WriteLine("Validate provider YAML without writing JSON. The default format is rich.");
            Console.WriteLine("Exit codes: 0 valid, 1 validation errors, 2 fatal invocation or input failure.");
            return 0;
        }
        return Validate(source ?? FindSources(), diagnostics);
    }

    private static int Validate(string source, Diagnostics diagnostics)
    {
        var current = source;
        try
        {
            var files = Directory.EnumerateFiles(source)
                .Where(path => Path.GetExtension(path) is ".yml" or ".yaml")
                .Order(StringComparer.Ordinal).ToArray();
            if (files.Length == 0)
            {
                diagnostics.Report(Severity.Fatal, source, "No YAML provider sources found.");
                return FatalFailure;
            }

            var validator = new CatalogValidator(diagnostics);
            foreach (var path in files)
            {
                current = path;
                ValidateFile(path, validator, diagnostics);
            }
            if (diagnostics.HasErrors)
            {
                return ValidationFailed;
            }

            Console.WriteLine($"Validated {files.Length} YAML provider source file(s).");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            diagnostics.Report(Severity.Fatal, current, "Could not read the YAML sources.");
            return FatalFailure;
        }
    }

    private static void ValidateFile(string path, CatalogValidator validator, Diagnostics diagnostics)
    {
        try
        {
            using var reader = new StreamReader(path, new UTF8Encoding(false, true));
            validator.Validate(YamlSource.Read(reader), path, Path.GetFileNameWithoutExtension(path));
        }
        catch (YamlException error)
        {
            var location = error.Start.Line > 0 ? $"{path}:{error.Start.Line}:{error.Start.Column}" : path;
            var message = error is YamlSource.SourceException ? error.Message : "Invalid YAML (check syntax, duplicate keys, and aliases).";
            diagnostics.Error(location, message);
        }
        catch (JsonException)
        {
            diagnostics.Error(path, "YAML cannot be represented as JSON.");
        }
        catch (DecoderFallbackException)
        {
            diagnostics.Error(path, "Expected UTF-8 YAML.");
        }
    }

    private static string FindSources()
    {
        const string name = "provider_sources";
        if (Directory.Exists(name))
        {
            return name;
        }
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return name;
    }
}
