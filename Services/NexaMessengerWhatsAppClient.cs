using System.Net.Http.Json;
using System.Text.Json;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using nexthire_api.Helpers;
using nexthire_api.Options;

namespace nexthire_api.Services;

public class NexaMessengerWhatsAppClient : INexaMessengerWhatsAppClient
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NexaMessengerWhatsAppClient> _logger;
    private readonly IConsumptionMeter _meter;

    public NexaMessengerWhatsAppClient(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<NexaMessengerWhatsAppClient> logger,
        IConsumptionMeter meter)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
        _meter = meter;
    }

    public Task<string?> SendMessageAsync(
        string tenantId,
        string toPhone,
        string body,
        TwilioOrgCredentials twilio,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException("tenantId is required.", nameof(tenantId));

        var from = WhatsAppPhoneNormalizer.ToWhatsappPrefixed(twilio.DefaultFromWhatsAppNumber);
        if (string.IsNullOrWhiteSpace(from))
            throw new InvalidOperationException("Twilio DefaultFromWhatsAppNumber is not configured for this organization.");

        var payload = new
        {
            tenantId = tenantId.Trim(),
            channel = "whatsapp",
            to = toPhone,
            body,
            from,
            twilio = new
            {
                accountSid = twilio.AccountSid,
                authToken = twilio.AuthToken,
                from = from
            }
        };

        return PostAsync(tenantId, toPhone, payload, null, cancellationToken);
    }

    public Task<string?> SendTemplateMessageAsync(
        string tenantId,
        string toPhone,
        string contentSid,
        IReadOnlyDictionary<string, string> contentVariables,
        TwilioOrgCredentials twilio,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException("tenantId is required.", nameof(tenantId));

        var from = WhatsAppPhoneNormalizer.ToWhatsappPrefixed(twilio.DefaultFromWhatsAppNumber);
        if (string.IsNullOrWhiteSpace(from))
            throw new InvalidOperationException("Twilio DefaultFromWhatsAppNumber is not configured for this organization.");

        var payload = new
        {
            tenantId = tenantId.Trim(),
            channel = "whatsapp",
            to = toPhone,
            from,
            contentSid,
            contentVariables,
            twilio = new
            {
                accountSid = twilio.AccountSid,
                authToken = twilio.AuthToken,
                from
            }
        };

        return PostAsync(tenantId, toPhone, payload, contentSid, cancellationToken);
    }

    private async Task<string?> PostAsync(
        string tenantId,
        string toPhone,
        object payload,
        string? contentSid,
        CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["MessengerFunction:WhatsAppUrl"]
            ?? _configuration["MessengerFunction:Url"];
        var functionCode = _configuration["MessengerFunction:Code"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(functionCode))
            throw new InvalidOperationException("MessengerFunction WhatsApp configuration is missing.");

        // Billing: one outbound WhatsApp message = 1 unit, reserved before submission and confirmed when the Messenger reports provider
        // acceptance. NextHire's WhatsApp tenant id is the organization id it resolved itself (never a webhook value).
        Guid.TryParse(tenantId.Trim(), out var orgId);
        var messageId = Guid.NewGuid();
        var ticket = orgId == Guid.Empty
            ? MeterTicket.Disabled
            : await _meter.ReserveAsync(orgId, MeterKinds.WhatsApp, NextHireBillingFeatures.WhatsAppMonthly,
                contentSid is null ? "whatsapp.outbound" : "whatsapp.outbound_template", 1, messageId.ToString("N"), tenantId.Trim(), cancellationToken);
        if (orgId == Guid.Empty && _meter.RequiresTrustedOrg(NextHireBillingFeatures.WhatsAppMonthly))
            throw new InvalidOperationException("WhatsApp send without a resolvable organization cannot be metered.");

        var requestUrl = $"{baseUrl}?code={Uri.EscapeDataString(functionCode)}";
        _logger.LogInformation(
            "Sending WhatsApp via Messenger Function. Url: {Url}, TenantId: {TenantId}, To: {To}, ContentSid: {ContentSid}, MessageId: {MessageId}",
            baseUrl,
            tenantId,
            toPhone,
            contentSid,
            messageId);

        HttpResponseMessage response;
        string responseBody;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl) { Content = JsonContent.Create(payload) };
            // Stable message id: the Messenger never enqueues the same id twice, so a retried request cannot send twice.
            request.Headers.TryAddWithoutValidation("X-Message-Id", messageId.ToString("D"));
            response = await _httpClient.SendAsync(request, cancellationToken);
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The request may have reached the Messenger: keep the reservation and let the reconciler read the message status.
            await _meter.MarkSubmittedAsync(ticket, messageId.ToString("D"), CancellationToken.None);
            await _meter.MarkUncertainAsync(ticket, ex.GetType().Name, CancellationToken.None);
            throw;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "Messenger WhatsApp send failed. Url: {Url}, TenantId: {TenantId}, To: {To}, ContentSid: {ContentSid}, Status: {Status}, Response: {Response}",
                baseUrl, tenantId, toPhone, contentSid, (int)response.StatusCode, Truncate(responseBody, 500));
            if ((int)response.StatusCode >= 500)
            {
                await _meter.MarkSubmittedAsync(ticket, messageId.ToString("D"), CancellationToken.None);
                await _meter.MarkUncertainAsync(ticket, $"http_{(int)response.StatusCode}", CancellationToken.None);
            }
            else
            {
                await _meter.ReleaseAsync(ticket, $"messenger_rejected_{(int)response.StatusCode}", CancellationToken.None);
            }
            throw new InvalidOperationException($"WhatsApp send failed with status {(int)response.StatusCode}");
        }

        await _meter.MarkSubmittedAsync(ticket, messageId.ToString("D"), CancellationToken.None);
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("providerMessageId", out var idElement) &&
                idElement.ValueKind == JsonValueKind.String)
            {
                return idElement.GetString();
            }
        }
        catch
        {
            // Ignore parse issues and return null provider ID.
        }

        return null;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;
        return value[..maxLength];
    }
}
