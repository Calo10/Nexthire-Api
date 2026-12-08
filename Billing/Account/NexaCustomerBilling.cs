using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nexa.Billing.Client;
using nexthire_api.Services;

namespace nexthire_api.Billing.Account;

/// <summary>Error codes of the customer billing account endpoints (in addition to the shared BILLING_* enforcement codes).</summary>
public static class BillingAccountErrors
{
    /// <summary>The caller is not an organization billing administrator (Nexa owner/admin).</summary>
    public const string AdminRequired = "BILLING_ADMIN_REQUIRED";
    /// <summary>The Nexa session is missing, expired or belongs to another organization: sign in again.</summary>
    public const string ReauthRequired = "BILLING_REAUTH_REQUIRED";
    public const string NotFound = "BILLING_NOT_FOUND";
    /// <summary>Nexa refused the operation for a business reason (see <c>reason</c>: same_plan, subscription_exists, managed_subscription…).</summary>
    public const string Conflict = "BILLING_CONFLICT";
    public const string InvalidRequest = "BILLING_INVALID_REQUEST";
}

public sealed class BillingAccountException : Exception
{
    public BillingAccountException(int status, string code, string? reason, string message) : base(message)
    {
        Status = status;
        Code = code;
        Reason = reason;
    }

    public int Status { get; }
    public string Code { get; }
    /// <summary>Nexa's own error code (snake_case), for contextual messages. Never contains internal data.</summary>
    public string? Reason { get; }
}

/// <summary>Maps <see cref="BillingAccountException"/> to the standard billing error contract.</summary>
public sealed class BillingAccountErrorFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingAccountException ex) return;
        context.Result = new ObjectResult(new
        {
            message = ex.Message,
            error = new { code = ex.Code, reason = ex.Reason, message = ex.Message },
            correlationId = context.HttpContext.TraceIdentifier,
        })
        { StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}

public sealed record NexaCallResult(int Status, JsonElement? Body);

/// <summary>Result of the billing-administrator check: granted, denied, unavailable (Nexa unreachable) or reauth_required.</summary>
public sealed record BillingPermission(string State)
{
    public bool Granted => State == "granted";
}

/// <summary>
/// Calls Nexa's customer billing API (<c>v1/billing/org/*</c>) on behalf of the signed-in user, with the user's own Nexa session
/// (resolved/refreshed server-side). Nexa authorizes billing operations by the user's organization role (owner/admin) and scopes
/// everything to the token's organization; NextHire additionally checks that this organization is the caller's NextHire organization.
/// No Stripe or service credential is ever involved or exposed.
/// </summary>
public interface INexaCustomerBilling
{
    Task<NexaCallResult> SendAsync(Guid orgId, Guid nexaUserId, HttpMethod method, string path, object? body = null, string? idempotencyKey = null,
        CancellationToken ct = default);

    Task<BillingPermission> GetPermissionAsync(Guid orgId, Guid nexaUserId, CancellationToken ct = default);
}

public sealed class NexaCustomerBilling : INexaCustomerBilling
{
    private static readonly string[] AdminRoles = { "owner", "admin" };
    private readonly IHttpClientFactory _http;
    private readonly INexaAccessTokenResolver _tokens;
    private readonly INexaClient _nexa;
    private readonly ILogger<NexaCustomerBilling> _logger;

    public NexaCustomerBilling(IHttpClientFactory http, INexaAccessTokenResolver tokens, INexaClient nexa, ILogger<NexaCustomerBilling> logger)
    {
        _http = http;
        _tokens = tokens;
        _nexa = nexa;
        _logger = logger;
    }

    public async Task<BillingPermission> GetPermissionAsync(Guid orgId, Guid nexaUserId, CancellationToken ct = default)
    {
        string token;
        try
        {
            token = await RequireTokenAsync(orgId, nexaUserId, ct);
        }
        catch (BillingAccountException)
        {
            return new BillingPermission("reauth_required");
        }
        try
        {
            // Live membership (not the role baked into the token): a demoted admin loses billing access immediately.
            var members = await _nexa.ListOrgMembersAsync(orgId, token, ct);
            var role = members.FirstOrDefault(m => m.UserId == nexaUserId)?.Role?.Trim().ToLowerInvariant();
            return new BillingPermission(role is not null && AdminRoles.Contains(role) ? "granted" : "denied");
        }
        catch (HttpRequestException ex) when (ex.Data["StatusCode"] is System.Net.HttpStatusCode.Unauthorized)
        {
            return new BillingPermission("reauth_required");
        }
        catch (HttpRequestException ex) when (ex.Data["StatusCode"] is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
        {
            return new BillingPermission("denied");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Billing permission check unavailable for org {OrgId}", orgId);
            return new BillingPermission("unavailable");
        }
    }

    public async Task<NexaCallResult> SendAsync(Guid orgId, Guid nexaUserId, HttpMethod method, string path, object? body = null,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        var token = await RequireTokenAsync(orgId, nexaUserId, ct);
        var client = _http.CreateClient("Nexa");
        using var request = new HttpRequestMessage(method, "v1/billing/org/" + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrEmpty(idempotencyKey)) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null) request.Content = JsonContent.Create(body);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Nexa billing call {Method} {Path} failed for org {OrgId}", method, path, orgId);
            throw Unavailable();
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonElement? json = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { json = JsonDocument.Parse(text).RootElement.Clone(); }
                catch (JsonException) { /* non-JSON body (proxy/gateway error) */ }
            }
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300) return new NexaCallResult(status, json);
            _logger.LogInformation("Nexa billing call {Method} {Path} returned {Status} for org {OrgId}", method, path, status, orgId);
            throw Map(status, json);
        }
    }

    private async Task<string> RequireTokenAsync(Guid orgId, Guid nexaUserId, CancellationToken ct)
    {
        var token = await _tokens.GetValidAccessTokenAsync(nexaUserId.ToString(), cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(token))
            throw new BillingAccountException(403, BillingAccountErrors.ReauthRequired, "nexa_session_missing",
                "Your billing session expired. Sign in again to manage billing.");
        // Tenant isolation: the Nexa session must belong to the caller's NextHire organization.
        if (TokenOrgId(token) != orgId)
            throw new BillingAccountException(403, BillingAccountErrors.ReauthRequired, "organization_mismatch",
                "Your session belongs to another organization. Sign in again to manage billing.");
        return token;
    }

    /// <summary>Reads (does not validate: Nexa does) the org_id claim of a Nexa JWT.</summary>
    public static Guid? TokenOrgId(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("org_id", out var o) && Guid.TryParse(o.GetString(), out var g) ? g : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static BillingAccountException Unavailable() =>
        new(503, BillingErrorCodes.ServiceUnavailable, null, "Billing is temporarily unavailable. Try again in a few minutes.");

    public static BillingAccountException Map(int status, JsonElement? body)
    {
        string? reason = null, message = null;
        if (body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            reason = e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            message = e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        }
        return status switch
        {
            401 => new(403, BillingAccountErrors.ReauthRequired, "nexa_session_expired", "Your billing session expired. Sign in again to manage billing."),
            403 when reason == "billing_role_required" => new(403, BillingAccountErrors.AdminRequired, reason,
                "Only organization billing administrators can manage billing."),
            403 when reason == "feature_not_included" => new(403, BillingErrorCodes.FeatureNotIncluded, reason, message ?? "Not included in the current plan."),
            403 => new(403, BillingAccountErrors.AdminRequired, reason, message ?? "You are not allowed to manage billing for this organization."),
            402 => new(402, BillingErrorCodes.SubscriptionRequired, reason, message ?? "An active subscription is required."),
            404 => new(404, BillingAccountErrors.NotFound, reason, message ?? "Not found."),
            409 => new(409, BillingAccountErrors.Conflict, reason, message ?? "The operation cannot be completed in the current state."),
            400 or 422 => new(400, BillingAccountErrors.InvalidRequest, reason, message ?? "Invalid request."),
            _ => Unavailable(),
        };
    }
}
