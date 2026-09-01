using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class SessionIdSafetyTests
{
    [Theory]
    [InlineData("../escape")]
    [InlineData("s-123")]
    [InlineData("s-1234567z")]
    [InlineData("S-12345678")]
    public async Task LoadAsync_RejectsIdsOutsideTheSessionDirectory(string id)
    {
        var store = new SessionStore(Path.Combine(Path.GetTempPath(), $"winapp-llm-tests-{Guid.NewGuid():N}"));

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            store.LoadAsync(id, CancellationToken.None));

        Assert.Equal("invalid_session", exception.Code);
        Assert.Equal(2, exception.ExitCode);
    }
}
