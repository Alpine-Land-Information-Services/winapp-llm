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

    [Fact]
    public async Task CheckAsync_AcceptsBuildMetadata()
    {
        var report = await new DoctorService(new FakeWinAppClient("1.0.0+abc123")).CheckAsync(CancellationToken.None);
        Assert.Equal("1.0.0", report.WinappVersion);
    }

    private sealed class FakeWinAppClient(string version = "0.6.1") : IWinAppClient
    {
        public Task<WinAppResult> RunAsync(
            IReadOnlyList<string> arguments,
            string? ownerId,
            CancellationToken cancellationToken) =>
            Task.FromResult(arguments.Count == 1
                ? new WinAppResult(0, version, "")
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
