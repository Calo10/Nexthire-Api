using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Account;
using nexthire_api.Security;

namespace nexthire_api.Controllers;

public sealed record PlanSelectionRequest(string? PlanKey, string? Interval);
public sealed record AddonCheckoutBody(string? AddonCode, int Quantity);
public sealed record AddonQuantityBody(int Quantity);

/// <summary>
/// Customer subscription and billing management for the caller's organization (Settings → Subscription &amp; Billing).
/// The organization always comes from the validated token. Every commercial value (plans, prices, previews, proration, invoices, credits)
/// comes from Nexa Billing: NextHire stores and computes no money. Financial operations require an organization billing
/// administrator (Nexa owner/admin) — recruiters and hiring managers are members and are refused. Checkout and the payment portal
/// are hosted by the payment provider; return URLs are fixed server-side, never taken from the browser.
/// </summary>
[ApiController]
[Authorize]
[Route("api/billing")]
[BillingAccountErrorFilter]
public partial class BillingAccountController : ControllerBase
{
    private const string ReturnPath = "/app/settings/billing/return";
    private readonly INexaCustomerBilling _nexa;
    private readonly IAiUsageBreakdown _aiBreakdown;
    private readonly IBillingContext _context;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _options;
    private readonly IConfiguration _configuration;

    public BillingAccountController(INexaCustomerBilling nexa, IAiUsageBreakdown aiBreakdown, IBillingContext context,
        IOptionsMonitor<BillingEnforcementOptions> options, IConfiguration configuration)
    {
        _nexa = nexa;
        _aiBreakdown = aiBreakdown;
        _context = context;
        _options = options;
        _configuration = configuration;
    }

    private string Product => _context.Product;
    private (Guid Org, Guid User) Caller => (ClaimUtils.RequireOrgId(User), ClaimUtils.RequireNexaUserId(User));

    private Task<NexaCallResult> Call(HttpMethod method, string path, object? body = null, string? key = null, CancellationToken ct = default)
    {
        var (org, user) = Caller;
        return _nexa.SendAsync(org, user, method, path, body, key, ct);
    }

    /// <summary>Refuses (403 BILLING_ADMIN_REQUIRED) unless the caller is a billing administrator right now (live Nexa membership).</summary>
    private async Task RequireBillingAdminAsync(CancellationToken ct)
    {
        var (org, user) = Caller;
        var permission = await _nexa.GetPermissionAsync(org, user, ct);
        switch (permission.State)
        {
            case "granted": return;
            case "unavailable": throw NexaCustomerBilling.Unavailable();
            case "reauth_required":
                throw new BillingAccountException(403, BillingAccountErrors.ReauthRequired, "nexa_session_missing",
                    "Your billing session expired. Sign in again to manage billing.");
            default:
                throw new BillingAccountException(403, BillingAccountErrors.AdminRequired, "billing_role_required",
                    "Only organization billing administrators can manage billing.");
        }
    }

    private async Task<JsonElement?> TryGetAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await Call(HttpMethod.Get, path, ct: ct)).Body;
        }
        catch (BillingAccountException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private string ReturnUrl(string flow, string? result)
    {
        var baseUrl = (_configuration["Frontend:BaseUrl"] ?? "").TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new BillingAccountException(503, BillingErrorCodes.ServiceUnavailable, "return_url_not_configured",
                "Billing is temporarily unavailable. Try again in a few minutes.");
        return $"{baseUrl}{ReturnPath}?flow={flow}" + (result is null ? "" : $"&result={result}");
    }

    private static string RequireIdempotencyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !IdempotencyKeyPattern().IsMatch(key))
            throw new BillingAccountException(400, BillingAccountErrors.InvalidRequest, "idempotency_key_required",
                "An Idempotency-Key header (8-100 letters, digits, '-', '_' or ':') is required.");
        return key;
    }

    private static (string PlanKey, string Interval) RequirePlan(PlanSelectionRequest? body)
    {
        var plan = body?.PlanKey?.Trim();
        var interval = body?.Interval?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(plan) || plan.Length > 100 || interval is not ("month" or "year"))
            throw new BillingAccountException(400, BillingAccountErrors.InvalidRequest, "invalid_plan", "Choose a plan and a monthly or annual interval.");
        return (plan, interval);
    }

    private static object CheckoutResponse(NexaCallResult r)
    {
        var url = r.Body?.TryGetProperty("url", out var u) == true ? u.GetString() : null;
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            throw NexaCustomerBilling.Unavailable();
        return new { checkoutId = r.Body!.Value.TryGetProperty("checkoutId", out var id) ? id.GetString() : null, url };
    }

    /// <summary>
    /// Account summary: the caller's billing permission, the enforcement mode actually in effect, and the Nexa subscription
    /// (plan, price, status, period, cancellation, pending scheduled change, contract dates). <c>subscription</c> is null when none exists.
    /// </summary>
    [HttpGet("account")]
    public async Task<IActionResult> Account(CancellationToken ct)
    {
        var (org, user) = Caller;
        var permission = await _nexa.GetPermissionAsync(org, user, ct);
        JsonElement? subscription = null;
        string subscriptionState = "ok";
        try
        {
            subscription = await TryGetAsync($"products/{Product}/subscription", ct);
        }
        catch (BillingAccountException ex) when (ex.Code is BillingErrorCodes.ServiceUnavailable or BillingAccountErrors.ReauthRequired)
        {
            subscriptionState = ex.Code == BillingErrorCodes.ServiceUnavailable ? "unavailable" : "reauth_required";
        }
        return Ok(new
        {
            product = Product,
            permission = permission.State,
            canManageBilling = permission.Granted,
            enforcement = _options.CurrentValue.Mode.ToString(),
            subscriptionState,
            subscription,
        });
    }

    /// <summary>AI credits: the shared token pool of the period, purchased credit balance and grants (with expirations), usage by agent and operation.</summary>
    [HttpGet("ai-credits")]
    public async Task<IActionResult> AiCredits(CancellationToken ct)
    {
        var (org, _) = Caller;
        var usage = (await Call(HttpMethod.Get, $"products/{Product}/ai/usage", ct: ct)).Body;
        var balance = (await Call(HttpMethod.Get, $"products/{Product}/usage", ct: ct)).Body;
        var grants = (await Call(HttpMethod.Get, $"products/{Product}/credits", ct: ct)).Body;

        var from = usage?.TryGetProperty("period", out var p) == true && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("start", out var s)
                   && s.TryGetDateTimeOffset(out var start)
            ? start
            : new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
        IReadOnlyList<AiUsageByOperation>? byOperation;
        try
        {
            byOperation = await _aiBreakdown.ByAgentAndOperationAsync(org, from, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            byOperation = null; // breakdown unavailable: reported as such, never as zero
        }

        JsonElement? credits = balance?.TryGetProperty("credits", out var c) == true && c.TryGetProperty("aiTokens", out var ai) ? ai : null;
        var aiGrants = grants?.ValueKind == JsonValueKind.Array
            ? grants.Value.EnumerateArray().Where(g => g.TryGetProperty("creditType", out var t) && t.GetString() == "ai_tokens").ToList()
            : new List<JsonElement>();
        return Ok(new
        {
            period = usage?.TryGetProperty("period", out var per) == true ? per : (JsonElement?)null,
            included = usage?.TryGetProperty("tokens", out var tk) == true ? tk : (JsonElement?)null,
            purchased = credits,
            budgetBlocked = usage?.TryGetProperty("budgetBlocked", out var bb) == true && bb.ValueKind == JsonValueKind.True,
            grants = aiGrants,
            byAgentAndOperation = byOperation,
            breakdownSince = from,
        });
    }

    /// <summary>Invoices of this product (billing administrators). Filters: status; page/pageSize over the 100 most recent invoices.</summary>
    [HttpGet("invoices")]
    public async Task<IActionResult> Invoices([FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 10, CancellationToken ct = default)
    {
        await RequireBillingAdminAsync(ct);
        var body = (await Call(HttpMethod.Get, "invoices?take=100", ct: ct)).Body;
        var all = body?.ValueKind == JsonValueKind.Array ? body.Value.EnumerateArray().ToList() : new List<JsonElement>();
        static string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static long Num(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
        var filtered = all
            .Where(i => Str(i, "product") is null || string.Equals(Str(i, "product"), Product, StringComparison.OrdinalIgnoreCase))
            .Where(i => string.IsNullOrWhiteSpace(status) || string.Equals(Str(i, "status"), status, StringComparison.OrdinalIgnoreCase))
            .ToList();
        pageSize = Math.Clamp(pageSize, 1, 50);
        page = Math.Max(1, page);
        var items = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(i =>
        {
            var st = Str(i, "status");
            var due = Num(i, "amountDueMinor");
            var paid = Num(i, "amountPaidMinor");
            return new
            {
                id = Str(i, "id"), number = Str(i, "number"), status = st, currency = Str(i, "currency"),
                amountDueMinor = due, amountPaidMinor = paid,
                // Only open invoices carry a collectible balance; paid/void/draft never count as outstanding or collected beyond what was paid.
                outstandingMinor = st is "open" or "uncollectible" ? Math.Max(0, due - paid) : 0,
                periodStart = i.TryGetProperty("periodStart", out var ps) ? ps : (JsonElement?)null,
                periodEnd = i.TryGetProperty("periodEnd", out var pe) ? pe : (JsonElement?)null,
                createdAt = i.TryGetProperty("createdAt", out var ca) ? ca : (JsonElement?)null,
                hostedInvoiceUrl = Str(i, "hostedInvoiceUrl"),
                invoicePdfUrl = Str(i, "invoicePdfUrl"),
            };
        }).ToList();
        return Ok(new { items, page, pageSize, total = filtered.Count, truncated = all.Count >= 100 });
    }

    /// <summary>Customer view of a negotiated (Enterprise) agreement, or <c>{agreement: null}</c> when the subscription has none.</summary>
    [HttpGet("agreement")]
    public async Task<IActionResult> Agreement(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        return Ok(new { agreement = await TryGetAsync($"products/{Product}/agreement", ct) });
    }

    /// <summary>Server-generated preview of a plan change (amounts, proration, effective date). Nothing is changed.</summary>
    [HttpPost("subscription/change/preview")]
    public async Task<IActionResult> PreviewChange([FromBody] PlanSelectionRequest body, CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var (plan, interval) = RequirePlan(body);
        return Ok((await Call(HttpMethod.Post, $"products/{Product}/subscription/change/preview", new { planKey = plan, interval }, ct: ct)).Body);
    }

    /// <summary>Applies a plan change (upgrade now after payment, downgrade at period end). Requires an Idempotency-Key.</summary>
    [HttpPost("subscription/change")]
    public async Task<IActionResult> Change([FromBody] PlanSelectionRequest body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var (plan, interval) = RequirePlan(body);
        var key = RequireIdempotencyKey(idempotencyKey);
        return Ok((await Call(HttpMethod.Post, $"products/{Product}/subscription/change", new { planKey = plan, interval }, key, ct)).Body);
    }

    /// <summary>Cancels a scheduled (pending) plan change. No data is deleted.</summary>
    [HttpDelete("subscription/pending-change")]
    public async Task<IActionResult> CancelPendingChange(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        return Ok((await Call(HttpMethod.Delete, $"products/{Product}/subscription/pending-change", ct: ct)).Body);
    }

    /// <summary>Cancels at the end of the current period (access continues until then). No data is deleted.</summary>
    [HttpPost("subscription/cancel")]
    public async Task<IActionResult> Cancel(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        return Ok((await Call(HttpMethod.Post, $"products/{Product}/subscription/cancel", ct: ct)).Body);
    }

    [HttpPost("subscription/reactivate")]
    public async Task<IActionResult> Reactivate(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        return Ok((await Call(HttpMethod.Post, $"products/{Product}/subscription/reactivate", ct: ct)).Body);
    }

    /// <summary>Sets the quantity of a published recurring add-on (0 removes it). Requires an Idempotency-Key.</summary>
    [HttpPut("subscription/addons/{addonCode}")]
    public async Task<IActionResult> SetAddon(string addonCode, [FromBody] AddonQuantityBody body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        if (!CodePattern().IsMatch(addonCode) || body.Quantity is < 0 or > 100)
            throw new BillingAccountException(400, BillingAccountErrors.InvalidRequest, "invalid_addon", "Invalid add-on or quantity.");
        var key = RequireIdempotencyKey(idempotencyKey);
        return Ok((await Call(HttpMethod.Put, $"products/{Product}/subscription/addons/{addonCode}", new { quantity = body.Quantity }, key, ct)).Body);
    }

    /// <summary>Active recurring add-ons of the subscription (code, name, quantity).</summary>
    [HttpGet("addons")]
    public async Task<IActionResult> Addons(CancellationToken ct) =>
        Ok((await Call(HttpMethod.Get, $"products/{Product}/addons", ct: ct)).Body);

    /// <summary>Server-generated preview of a recurring add-on quantity change (price, frequency, proration due now, effective). Changes nothing.</summary>
    [HttpPost("subscription/addons/{addonCode}/preview")]
    public async Task<IActionResult> PreviewAddon(string addonCode, [FromBody] AddonQuantityBody body, CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        if (!CodePattern().IsMatch(addonCode) || body.Quantity is < 0 or > 100)
            throw new BillingAccountException(400, BillingAccountErrors.InvalidRequest, "invalid_addon", "Invalid add-on or quantity.");
        return Ok((await Call(HttpMethod.Post, $"products/{Product}/subscription/addons/{addonCode}/preview", new { quantity = body.Quantity }, ct: ct)).Body);
    }

    /// <summary>Hosted checkout for an organization without a live subscription. Activation happens only when Nexa confirms payment.</summary>
    [HttpPost("checkout/subscription")]
    public async Task<IActionResult> SubscriptionCheckout([FromBody] PlanSelectionRequest body, CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var (plan, interval) = RequirePlan(body);
        var r = await Call(HttpMethod.Post, $"products/{Product}/checkout/subscription", new
        {
            planKey = plan, interval,
            successUrl = ReturnUrl("subscription", "success"),
            cancelUrl = ReturnUrl("subscription", "canceled"),
        }, ct: ct);
        return Ok(CheckoutResponse(r));
    }

    /// <summary>
    /// Starts the private Checkout of the organization's pending Enterprise agreement, directly from the customer's account. The session is created
    /// on demand by Nexa for the caller's own organization; nothing about the negotiated terms is taken from the browser.
    /// </summary>
    [HttpPost("agreement/checkout")]
    public async Task<IActionResult> AgreementCheckout(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var r = await Call(HttpMethod.Post, $"products/{Product}/agreement/checkout", new
        {
            successUrl = ReturnUrl("subscription", "success"),
            cancelUrl = ReturnUrl("subscription", "canceled"),
        }, ct: ct);
        return Ok(CheckoutResponse(r));
    }

    /// <summary>Hosted checkout for a one-time add-on (AI Boost). Credits are granted only when Nexa confirms payment, never on the redirect.</summary>
    [HttpPost("checkout/addon")]
    public async Task<IActionResult> AddonCheckout([FromBody] AddonCheckoutBody body, CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var code = body?.AddonCode?.Trim();
        if (string.IsNullOrEmpty(code) || !CodePattern().IsMatch(code) || body!.Quantity is < 1 or > 100)
            throw new BillingAccountException(400, BillingAccountErrors.InvalidRequest, "invalid_addon", "Invalid add-on or quantity.");
        var r = await Call(HttpMethod.Post, $"products/{Product}/checkout/addon", new
        {
            addonCode = code, quantity = body.Quantity,
            successUrl = ReturnUrl("addon", "success"),
            cancelUrl = ReturnUrl("addon", "canceled"),
        }, ct: ct);
        return Ok(CheckoutResponse(r));
    }

    /// <summary>Payment-provider portal for payment methods and billing details (plan changes stay in NextHire, governed by Nexa).</summary>
    [HttpPost("portal")]
    public async Task<IActionResult> Portal(CancellationToken ct)
    {
        await RequireBillingAdminAsync(ct);
        var r = await Call(HttpMethod.Post, "portal-session", new { returnUrl = ReturnUrl("portal", null), product = Product }, ct: ct);
        return Ok(CheckoutResponse(r));
    }

    [GeneratedRegex("^[A-Za-z0-9_:-]{8,100}$")]
    private static partial Regex IdempotencyKeyPattern();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex CodePattern();
}
