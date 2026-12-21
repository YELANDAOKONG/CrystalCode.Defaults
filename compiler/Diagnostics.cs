using System.Text.Json;

using Spectre.Console;

namespace CrystalCode.Defaults.Compiler;

internal sealed class Diagnostics(bool rich, bool warnings, bool hints)
{
    private readonly IAnsiConsole? _console = rich ? AnsiConsole.Create(new AnsiConsoleSettings
    {
        Out = new AnsiConsoleOutput(Console.Error)
    }) : null;

    public bool HasErrors { get; private set; }

    public void Report(Severity severity, string location, string message)
    {
        HasErrors |= severity is Severity.Fatal or Severity.Error;
        if ((severity == Severity.Warning && !warnings) || (severity == Severity.Hint && !hints))
        {
            return;
        }

        var text = $"{severity}: {location}: {message}";
        if (_console is null)
        {
            Console.Error.WriteLine(text);
            return;
        }

        var color = severity switch
        {
            Severity.Fatal => Color.Magenta1,
            Severity.Error => Color.Red,
            Severity.Warning => Color.Yellow,
            _ => Color.Cyan
        };
        _console.Write(new Text(text + Environment.NewLine, new Style(color)));
    }

    public void Error(string location, string message) => Report(Severity.Error, location, message);

    public static string Member(string location, string key) => $"{location}[{JsonSerializer.Serialize(key)}]";
}
