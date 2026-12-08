using nexthire_api.Billing.Metering;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Repositories;
using nexthire_api.Security;

namespace nexthire_api.Controllers;

/// <summary>
/// Customer-facing billing information for the caller's organization (from the validated token; no organization id is accepted
/// from the request). Everything comes from Nexa Billing: NextHire keeps no catalog, prices or limits of its own.
/// Internal fields (provider costs, AI budgets, override sources, internal-only features) are never returned.
/// </summary>
[ApiController]
[Authorize]
[Route("api/billing")]
public class BillingController : ControllerBase
{
    private readonly IEntitlementService _entitlements;
    private readonly ICapacityCounter _counter;
    private readonly IBillingClient _client;
    private readonly IBillingContext _context;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _options;
    private readonly BillingReconciliationService _reconciliation;
    private readonly IRoleRepository _roles;
    private readonly ILogger<BillingController> _logger;

    public BillingController(IEntitlementService entitlements, ICapacityCounter counter, IBillingClient client, IBillingContext context,
        IOptionsMonitor<BillingEnforcementOptions> options, BillingReconciliationService reconciliation, IRoleRepository roles,
        ILogger<BillingController> logger)
    {
        _entitlements = entitlements;
        _counter = counter;
        _client = client;
        _context = context;
        _options = options;
        _reconciliation = reconciliation;
        _roles = roles;
        _logger = logger;
    }

    private async Task<(EntitlementsSnapshot? Snapshot, IActionResult? Error)> LoadAsync(Guid orgId, CancellationToken ct)
    {
        try
        {
            return (await _entitlements.GetAsync(orgId, fresh: false, ct), null);
        }
        catch (BillingServiceException)
        {
            return (null, Unavailable(orgId));
        }
    }

    private IActionResult Unavailable(Guid orgId) => BillingDeniedExceptionFilter.ToResult(new BillingDenial(
        BillingErrorCodes.ServiceUnavailable, BillingGuard.MessageFor(BillingErrorCodes.ServiceUnavailable), _context.Product,
        null, null, null, null, null, false, _context.For(orgId).CorrelationId, null));

    /// <summary>Subscription summary: plan, status, access state (full / restricted / none) and the current period.</summary>
    [HttpGet("subscription")]
    public async Task<IActionResult> Subscription(CancellationToken ct)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var (s, error) = await LoadAsync(orgId, ct);
        if (error is not null) return error;
        return Ok(new
        {
            product = s!.Product,
            plan = s.Plan is null ? null : new { key = s.Plan.Key, name = s.Plan.Name, interval = s.Plan.Interval },
            status = s.SubscriptionStatus,
            access = AccessView(s.Access),
            currentPeriod = s.CurrentPeriod is null ? null : new { start = s.CurrentPeriod.Start, end = s.CurrentPeriod.End },
            enforcement = _options.CurrentValue.Mode.ToString(),
            manageSubscriptionUrl = _options.CurrentValue.ManageSubscriptionUrl,
        });
    }

    /// <summary>Access status: what the organization can do right now.</summary>
    [HttpGet("access")]
    public async Task<IActionResult> Access(CancellationToken ct)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var (s, error) = await LoadAsync(orgId, ct);
        if (error is not null) return error;
        return Ok(AccessView(s!.Access));
    }

    /// <summary>Customer-visible entitlements (booleans, limits, unlimited flags, rollout status).</summary>
    [HttpGet("entitlements")]
    public async Task<IActionResult> Entitlements(CancellationToken ct)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var (s, error) = await LoadAsync(orgId, ct);
        if (error is not null) return error;
        return Ok(new
        {
            product = s!.Product,
            features = Visible(s).ToDictionary(f => f.Key, f => (object)new
            {
                type = f.Type,
                enabled = f.Enabled,
                limit = f.Type == FeatureTypes.Boolean || f.Unlimited ? null : f.Limit,
                unlimited = f.Unlimited,
                unit = f.Unit,
                resetPeriod = f.ResetPeriod,
                rollout = f.Rollout,
            }),
            resolvedAt = s.ResolvedAt,
        });
    }

    /// <summary>Capacity usage (live NextHire counts where NextHire owns the count), monthly consumption and over-capacity flags.</summary>
    [HttpGet("usage")]
    public async Task<IActionResult> Usage(CancellationToken ct)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var (s, error) = await LoadAsync(orgId, ct);
        if (error is not null) return error;

        var capacity = new List<object>();
        var overCapacity = new List<string>();
        foreach (var f in Visible(s!).Where(f => f.Type == FeatureTypes.Capacity))
        {
            decimal? used = f.Used;
            if (_counter.CanCount(f.Key)) used = await _counter.CountAsync(orgId, f.Key, ct);
            var limit = f.Unlimited ? (decimal?)null : f.Limit;
            var over = limit is { } l && used is { } u && u > l;
            if (over) overCapacity.Add(f.Key);
            capacity.Add(new
            {
                featureKey = f.Key,
                used,
                limit,
                unlimited = f.Unlimited,
                remaining = limit is { } lim && used is { } us ? Math.Max(0, lim - us) : (decimal?)null,
                overCapacity = over,
                unit = f.Unit,
            });
        }
        // Consumption allowances (AI tokens, emails, WhatsApp, workflow executions): machine-readable status with 70/90/100% thresholds.
        // Only customer-visible allowance data is returned: never provider costs, prices or internal AI budgets.
        CreditBalance? credits = null;
        var hasAiAllowance = Visible(s!).Any(f => f.Type == FeatureTypes.Consumption && f.Key.StartsWith("ai.tokens", StringComparison.OrdinalIgnoreCase));
        try { if (hasAiAllowance) credits = await _client.GetCreditsAsync(_context.For(orgId), ct); }
        catch (BillingServiceException ex) { _logger.LogInformation("Credit balance unavailable ({Code}).", ex.ErrorCode ?? ex.StatusCode?.ToString()); }
        var consumption = Visible(s!).Where(f => f.Type == FeatureTypes.Consumption).Select(f =>
        {
            var aiCredits = f.Key.StartsWith("ai.tokens", StringComparison.OrdinalIgnoreCase) ? credits?.Available : null;
            var status = UsageStatus.Evaluate(f.Used, f.Reserved, f.Unlimited ? null : f.Limit, aiCredits);
            return new
            {
                featureKey = f.Key,
                used = f.Used,
                reserved = f.Reserved,
                limit = f.Unlimited ? null : f.Limit,
                unlimited = f.Unlimited,
                remaining = f.Unlimited ? null : f.Remaining,
                percentUsed = status.PercentUsed,
                threshold = status.Threshold,
                restricted = status.Restricted || !s.Access.IsFull,
                purchasedCreditsAvailable = aiCredits,
                unit = f.Unit,
                resetPeriod = f.ResetPeriod,
            };
        }).ToList();
        return Ok(new
        {
            product = s!.Product,
            currentPeriod = s.CurrentPeriod is null ? null : new { start = s.CurrentPeriod.Start, end = s.CurrentPeriod.End },
            // Monthly allowances renew at the end of the current usage period (also for annual subscriptions).
            allowancesRenewAt = s.CurrentPeriod?.End,
            access = new { level = s.Access.Level, restricted = !s.Access.IsFull, reason = s.Access.Reason },
            capacity,
            consumption,
            overCapacity,
            thresholds = UsageStatus.Thresholds,
        });
    }

    /// <summary>Public plans of NextHire from the Nexa catalog, with the organization's current plan marked. No second catalog.</summary>
    [HttpGet("upgrade-options")]
    public async Task<IActionResult> UpgradeOptions(CancellationToken ct)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var (s, error) = await LoadAsync(orgId, ct);
        if (error is not null) return error;
        try
        {
            var catalog = await _client.GetPublicCatalogAsync(_context.Product, ct);
            return Ok(new
            {
                currentPlanKey = s!.Plan?.Key,
                catalog,
                manageSubscriptionUrl = _options.CurrentValue.ManageSubscriptionUrl,
            });
        }
        catch (BillingServiceException)
        {
            return Unavailable(orgId);
        }
    }

    /// <summary>
    /// Reconciliation for the caller's organization (NextHire account_admin only). Dry run by default: returns the diff between
    /// live counts and Nexa snapshots; with dryRun=false it reports the live counts. Never changes NextHire data.
    /// </summary>
    [HttpPost("reconciliation")]
    public async Task<IActionResult> Reconcile([FromQuery] bool dryRun = true, CancellationToken ct = default)
    {
        var orgId = ClaimUtils.RequireOrgId(User);
        var nexaUserId = ClaimUtils.RequireNexaUserId(User);
        var roles = await _roles.ListRoleCodesByNexaUserAsync(orgId, nexaUserId);
        if (!roles.Contains("account_admin", StringComparer.OrdinalIgnoreCase)) return Forbid();
        return Ok(await _reconciliation.ReconcileOrganizationAsync(orgId, dryRun, $"user:{nexaUserId:D}", ct));
    }

    private IEnumerable<FeatureEntitlement> Visible(EntitlementsSnapshot s) =>
        s.Features.Values.Where(f => f.CustomerVisible).OrderBy(f => f.Key, StringComparer.Ordinal);

    private static object AccessView(AccessInfo a) => new
    {
        level = a.Level,
        reason = a.Reason,
        graceEndsAt = a.GraceEndsAt,
        // Restricted: data is kept, reads and exports work, new paid resources are blocked.
        readOnly = a.Level != AccessLevels.Full,
        canCreatePaidResources = a.Level == AccessLevels.Full,
    };
}

/// <summary>
/// Product-level reconciliation for operators (all organizations with NextHire data). Protected by an operator key whose
/// SHA-256 hash is configured in BillingEnforcement:OperatorKeySha256 (disabled when unset). Dry run by default.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/internal/billing")]
public class BillingOperationsController : ControllerBase
{
    public const string OperatorKeyHeader = "X-NextHire-Operator-Key";
    private readonly BillingReconciliationService _reconciliation;
    private readonly IConfiguration _configuration;

    public BillingOperationsController(BillingReconciliationService reconciliation, IConfiguration configuration)
    {
        _reconciliation = reconciliation;
        _configuration = configuration;
    }

    private IActionResult? Authorize()
    {
        var expected = _configuration["BillingEnforcement:OperatorKeySha256"];
        var presented = Request.Headers[OperatorKeyHeader].ToString();
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(presented)) return NotFound();
        var hash = Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(presented))).ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(hash, Encoding.UTF8.GetBytes(expected.Trim().ToLowerInvariant())) ? null : Unauthorized();
    }

    /// <summary>Operator inspection of metering records (pending confirmations/releases, unresolved, blocked). Filter by org and status.</summary>
    [HttpGet("metering/records")]
    public async Task<IActionResult> MeteringRecords([FromServices] IMeteringStore store, [FromQuery] Guid? orgId, [FromQuery] string? status,
        [FromQuery] int max = 100, CancellationToken ct = default)
    {
        if (Authorize() is { } denied) return denied;
        var rows = await store.ListAsync(orgId, status, max, ct);
        return Ok(new { count = rows.Count, records = rows });
    }

    /// <summary>Safe replay of one unresolved record (keyed confirmations: replay never double counts).</summary>
    [HttpPost("metering/records/{id:guid}/replay")]
    public async Task<IActionResult> Replay(Guid id, [FromServices] UsageReconciler reconciler, CancellationToken ct = default)
    {
        if (Authorize() is { } denied) return denied;
        var record = await reconciler.ReplayAsync(id, ct);
        return record is null ? NotFound() : Ok(record);
    }

    /// <summary>Runs one reconciliation pass now (same as the background service).</summary>
    [HttpPost("metering/reconcile")]
    public async Task<IActionResult> ReconcileMetering([FromServices] UsageReconciler reconciler, CancellationToken ct = default)
    {
        if (Authorize() is { } denied) return denied;
        return Ok(new { processed = await reconciler.RunOnceAsync(ct) });
    }

    [HttpPost("reconciliation")]
    public async Task<IActionResult> ReconcileAll([FromQuery] bool dryRun = true, CancellationToken ct = default)
    {
        if (Authorize() is { } denied) return denied;

        var reports = new List<ReconciliationReport>();
        foreach (var orgId in await _reconciliation.ListOrganizationsAsync(ct))
            reports.Add(await _reconciliation.ReconcileOrganizationAsync(orgId, dryRun, "operator", ct));
        return Ok(new
        {
            dryRun,
            organizations = reports.Count,
            withDifferences = reports.Count(r => r.Capacities.Any(c => c.Differs)),
            overCapacity = reports.Count(r => r.Capacities.Any(c => c.OverCapacity)),
            unavailable = reports.Count(r => r.Error is not null),
            reports,
        });
    }
}

/// <summary>Customer usage status of a consumption allowance: thresholds at 70, 90 and 100 percent.</summary>
public static class UsageStatus
{
    public static readonly int[] Thresholds = [70, 90, 100];

    public sealed record Result(decimal? PercentUsed, string Threshold, bool Restricted);

    /// <param name="used">Confirmed usage in the period.</param>
    /// <param name="reserved">Usage reserved by in-flight operations.</param>
    /// <param name="limit">Included allowance (null = unlimited).</param>
    /// <param name="purchasedCredits">Available purchased credits that extend the allowance (AI tokens); null when not applicable.</param>
    public static Result Evaluate(decimal? used, decimal? reserved, decimal? limit, decimal? purchasedCredits)
    {
        if (limit is null) return new(null, "unlimited", false);
        var consumed = (used ?? 0) + (reserved ?? 0);
        if (limit <= 0)
        {
            var hasCredits = purchasedCredits is > 0;
            return new(consumed > 0 ? 100m : 0m, hasCredits ? "included_exhausted_using_credits" : "not_included", !hasCredits);
        }
        var percent = decimal.Round(consumed * 100m / limit.Value, 1);
        var threshold = percent >= 100 ? (purchasedCredits is > 0 ? "included_exhausted_using_credits" : "exhausted")
            : percent >= 90 ? "critical_90"
            : percent >= 70 ? "warning_70"
            : "ok";
        return new(percent, threshold, threshold == "exhausted");
    }
}

