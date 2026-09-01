using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class ReadService
{
    private readonly IWinAppClient _client;
    private readonly TargetValidator _targetValidator;

    public ReadService(IWinAppClient client, TargetValidator targetValidator)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _targetValidator = targetValidator ?? throw new ArgumentNullException(nameof(targetValidator));
    }

    public async Task<ReadResult> ReadAsync(
        SessionDocument session,
        string elementRef,
        IReadOnlyCollection<string> properties,
        bool text,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementRef);
        ArgumentNullException.ThrowIfNull(properties);
        await _targetValidator.ValidateAsync(session, cancellationToken).ConfigureAwait(false);

        if (text)
        {
            var textResult = await _client.RunAsync(
                ["ui", "get-value", elementRef, "-a", session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
                session.OwnerId,
                cancellationToken).ConfigureAwait(false);
            using var textDocument = WinAppJson.ParseSuccess(textResult, "read text");
            return new ReadResult(elementRef, textDocument.RootElement.Clone());
        }

        var result = await _client.RunAsync(
            ["ui", "get-property", elementRef, "-a", session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "read properties");
        var root = document.RootElement;
        if (properties.Count == 0 || !root.TryGetProperty("properties", out var propertyObject))
        {
            return new ReadResult(elementRef, root.Clone());
        }

        var selected = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
        {
            var match = propertyObject.EnumerateObject().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase));
            if (match.Name is not null)
            {
                selected[match.Name] = match.Value.Clone();
            }
        }

        return new ReadResult(elementRef, JsonSerializer.SerializeToElement(selected, JsonDefaults.Compact));
    }
}

internal sealed record ReadResult(string Ref, JsonElement Data);
