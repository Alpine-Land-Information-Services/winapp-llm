namespace WinApp.Llm.Core;

internal interface IWinAppClient
{
    Task<WinAppResult> RunAsync(
        IReadOnlyList<string> arguments,
        string? ownerId,
        CancellationToken cancellationToken);
}

internal sealed record WinAppResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}
