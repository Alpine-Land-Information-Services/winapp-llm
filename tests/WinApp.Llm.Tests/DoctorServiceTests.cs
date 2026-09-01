using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class DoctorServiceTests
{
    [Fact]
    public async Task CheckAsync_ReportsBothWrapperAndUpstreamVersions()
    {
        var client = new FakeWinAppClient();

        var report = await new DoctorService(client).CheckAsync(CancellationToken.None);

        Assert.NotEqual("unknown", report.WinappLlmVersion);
        Assert.Equal("0.6.1", report.WinappVersion);
        Assert.Equal("1.0", report.CliSchemaVersion);
    }

    private sealed class FakeWinAppClient : IWinAppClient
    {
        public Task<WinAppResult> RunAsync(
            IReadOnlyList<string> arguments,
            string? ownerId,
            CancellationToken cancellationToken) =>
            Task.FromResult(arguments.Count == 1
                ? new WinAppResult(0, "0.6.1", "")
                : new WinAppResult(0, Schema, ""));

        private const string Schema = """
            {
              "schemaVersion":"1.0",
              "subcommands":{
                "get-focused":{},"get-property":{},"get-value":{},"inspect":{},
                "invoke":{},"list-windows":{},"screenshot":{},"search":{},
                "send-keys":{},"set-value":{},"status":{},"wait-for":{}
              }
            }
            """;
    }
}
