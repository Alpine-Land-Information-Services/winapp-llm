namespace WinApp.Llm.Core;

internal sealed class WinAppLlmException : Exception
{
    public WinAppLlmException(
        string code,
        string message,
        string? recoveryHint = null,
        int exitCode = 1,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        RecoveryHint = recoveryHint;
        ExitCode = exitCode;
    }

    public string Code { get; }

    public string? RecoveryHint { get; }

    public int ExitCode { get; }
}
