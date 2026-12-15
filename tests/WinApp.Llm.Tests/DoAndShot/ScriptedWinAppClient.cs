using System.Globalization;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests.DoAndShot;

/// <summary>Fake upstream process boundary: rules are matched last-added-first so tests can override defaults.</summary>
internal sealed class ScriptedWinAppClient : IWinAppClient
{
    private readonly List<(Func<IReadOnlyList<string>, bool> Match, Func<IReadOnlyList<string>, WinAppResult> Respond)> _rules = [];

    public List<IReadOnlyList<string>> Calls { get; } = [];
    public List<(string Verb, CancellationToken Token)> Tokens { get; } = [];

    public IEnumerable<IReadOnlyList<string>> CallsTo(string verb) => Calls.Where(call => call.Count > 1 && call[1] == verb);

    public ScriptedWinAppClient On(string verb, Func<IReadOnlyList<string>, WinAppResult> respond) =>
        On(arguments => arguments.Count > 1 && arguments[1] == verb, respond);

    public ScriptedWinAppClient On(Func<IReadOnlyList<string>, bool> match, Func<IReadOnlyList<string>, WinAppResult> respond)
    {
        _rules.Insert(0, (match, respond));
        return this;
    }

    public Task<WinAppResult> RunAsync(IReadOnlyList<string> arguments, string? ownerId, CancellationToken cancellationToken)
    {
        Calls.Add(arguments);
        Tokens.Add((arguments.Count > 1 ? arguments[1] : "", cancellationToken));
        foreach (var (match, respond) in _rules)
        {
            if (match(arguments))
            {
                return Task.FromResult(respond(arguments));
            }
        }

        return Task.FromResult(Error("element_not_found", $"No rule for '{string.Join(' ', arguments)}'."));
    }

    public static WinAppResult Ok(string json) => new(0, json, "");

    public static WinAppResult Error(string code, string message) =>
        new(1, "", $$$"""{"error":{"code":"{{{code}}}","message":"{{{message}}}"}}""");

    public static string OptionValue(IReadOnlyList<string> arguments, string option)
    {
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (arguments[index] == option)
            {
                return arguments[index + 1];
            }
        }

        throw new InvalidOperationException($"Option {option} missing in '{string.Join(' ', arguments)}'.");
    }

    public static long HwndOf(IReadOnlyList<string> arguments) =>
        long.Parse(OptionValue(arguments, "-w"), CultureInfo.InvariantCulture);
}
