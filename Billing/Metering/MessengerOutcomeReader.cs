using System.Net;
using System.Text.Json;

namespace nexthire_api.Billing.Metering;

/// <summary>Reads message status from the Messenger Function (GET messages/email/{id} and messages/whatsapp/status/{id}).</summary>
public sealed class MessengerOutcomeReader : IMessageOutcomeReader
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _configuration;

    public MessengerOutcomeReader(IHttpClientFactory http, IConfiguration configuration)
    {
        _http = http;
        _configuration = configuration;
    }

    public async Task<(string Outcome, string? ProviderMessageId)> ReadAsync(string kind, string tenantId, string messageId, CancellationToken ct)
    {
        var code = _configuration["MessengerFunction:Code"];
        var baseUrl = kind == MeterKinds.Email
            ? _configuration["MessengerFunction:Url"]?.TrimEnd('/') + "/" + Uri.EscapeDataString(messageId)
            : (_configuration["MessengerFunction:WhatsAppUrl"] ?? _configuration["MessengerFunction:Url"])?.TrimEnd('/') + "/status/" + Uri.EscapeDataString(messageId);
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(baseUrl) || baseUrl.StartsWith('/')) return ("unknown", null);

        var url = $"{baseUrl}?tenantId={Uri.EscapeDataString(tenantId)}&code={Uri.EscapeDataString(code)}";
        using var client = _http.CreateClient(nameof(MessengerOutcomeReader));
        client.Timeout = TimeSpan.FromSeconds(15);
        using var response = await client.GetAsync(url, ct);
        // The Messenger writes the status record before acknowledging a send; a missing record means it was never accepted for sending.
        if (response.StatusCode == HttpStatusCode.NotFound) return ("not_found", null);
        if (!response.IsSuccessStatusCode) return ("unknown", null);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var status = doc.RootElement.TryGetProperty("status", out var st) ? st.GetString()?.ToLowerInvariant() : null;
        var providerId = doc.RootElement.TryGetProperty("providerMessageId", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
        return (Map(status), providerId);
    }

    /// <summary>sent = accepted by the provider (SendGrid / Twilio); failed / deadlettered = definitely not sent; uncertain = never guessed.</summary>
    public static string Map(string? status) => status switch
    {
        "sent" or "delivered" or "read" => "accepted",
        "failed" or "deadlettered" => "failed",
        "queued" or "sending" => "pending",
        "uncertain" => "uncertain",
        _ => "unknown",
    };
}
