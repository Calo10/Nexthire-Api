using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace nexthire_api.Billing;

/// <summary>
/// Server-side enforcement of Nexa Billing decisions for NextHire operations. Callers pass the organization id resolved
/// from the validated token (or from the owning record in background jobs), never from request input.
/// </summary>
public interface IBillingGuard
{
    /// <summary>Boolean gate. Throws <see cref="BillingDeniedException"/> when enforced and denied (or when billing is unreachable).</summary>
    Task RequireFeatureAsync(Guid orgId, string featureKey, CancellationToken ct = default);

    /// <summary>Non-throwing boolean gate for background work (true = proceed).</summary>
    Task<bool> IsFeatureAllowedAsync(Guid orgId, string featureKey, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="action"/> under the capacity lock of (org, feature) after an authoritative check of
    /// count + <paramref name="requested"/>. requested ≤ 0 (drafts, reductions, re-association of an existing record) runs without a check.
    /// After the action the new count is reported to Nexa (best effort).
    /// </summary>
    Task<T> WithCapacityAsync<T>(Guid orgId, string featureKey, long requested, Func<CancellationToken, Task<T>> action, CancellationToken ct = default);

    /// <summary>Reports the live count of a capacity feature after a release (close, archive, delete). Never throws.</summary>
    Task ReportCapacityAsync(Guid orgId, string featureKey, CancellationToken ct = default);
}

public sealed class BillingGuard : IBillingGuard
{
    private readonly IOptionsMonitor<BillingEnforcementOptions> _options;
    private readonly IEntitlementService _entitlements;
    private readonly ICapacityService _capacity;
    private readonly ICapacityCounter _counter;
    private readonly ICapacityLock _lock;
    private readonly IBillingContext _context;
    private readonly ILogger<BillingGuard> _logger;

    public BillingGuard(
        IOptionsMonitor<BillingEnforcementOptions> options,
        IEntitlementService entitlements,
        ICapacityService capacity,
        ICapacityCounter counter,
        ICapacityLock capacityLock,
        IBillingContext context,
        ILogger<BillingGuard> logger)
    {
        _options = options;
        _entitlements = entitlements;
        _capacity = capacity;
        _counter = counter;
        _lock = capacityLock;
        _context = context;
        _logger = logger;
    }

    private string Product => _context.Product;

    public async Task RequireFeatureAsync(Guid orgId, string featureKey, CancellationToken ct = default)
    {
        var denial = await EvaluateFeatureAsync(orgId, featureKey, ct);
        if (denial is not null) Apply(featureKey, denial);
    }

    public async Task<bool> IsFeatureAllowedAsync(Guid orgId, string featureKey, CancellationToken ct = default)
    {
        try
        {
            await RequireFeatureAsync(orgId, featureKey, ct);
            return true;
        }
        catch (BillingDeniedException)
        {
            return false;
        }
    }

    public async Task<T> WithCapacityAsync<T>(Guid orgId, string featureKey, long requested, Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        var mode = _options.CurrentValue.ModeFor(featureKey);
        if (mode == BillingEnforcementMode.Disabled || requested <= 0)
        {
            var result = await action(ct);
            if (mode != BillingEnforcementMode.Disabled) await ReportCapacityAsync(orgId, featureKey, ct);
            return result;
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(_options.CurrentValue.CapacityLockTimeoutSeconds, 1, 120));
        await using var held = await _lock.TryAcquireAsync(orgId, featureKey, timeout, ct);
        if (held is null)
        {
            // Could not serialize: never create blindly in Enforced mode.
            Apply(featureKey, Unavailable(orgId, featureKey, "capacity_lock_timeout"));
        }

        var denial = await EvaluateCapacityAsync(orgId, featureKey, requested, ct);
        if (denial is not null) Apply(featureKey, denial);
        else BillingTelemetry.Decision(Product, featureKey, "allowed");

        var value = await action(ct);
        await ReportCapacityAsync(orgId, featureKey, ct);
        return value;
    }

    public async Task ReportCapacityAsync(Guid orgId, string featureKey, CancellationToken ct = default)
    {
        if (_options.CurrentValue.ModeFor(featureKey) == BillingEnforcementMode.Disabled || !_counter.CanCount(featureKey)) return;
        try
        {
            var count = await _counter.CountAsync(orgId, featureKey, ct);
            await _capacity.TryReportAsync(orgId, featureKey, count, "nexthire.enforcement", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not count {Feature} for the capacity snapshot.", featureKey);
        }
    }

    private async Task<BillingDenial?> EvaluateFeatureAsync(Guid orgId, string featureKey, CancellationToken ct)
    {
        if (_options.CurrentValue.ModeFor(featureKey) == BillingEnforcementMode.Disabled) return null;
        EntitlementsSnapshot snapshot;
        try
        {
            snapshot = await _entitlements.GetAsync(orgId, fresh: false, ct);
        }
        catch (BillingServiceException ex)
        {
            return Unavailable(orgId, featureKey, ex.ErrorCode ?? ex.StatusCode?.ToString() ?? "error");
        }

        var feature = snapshot.Get(featureKey);
        string? reason = null;
        if (snapshot.Access.Level == AccessLevels.None)
            reason = snapshot.Access.Reason is "organization_suspended" or "subscription_suspended" ? "access_suspended" : "no_access";
        else if (feature is null) reason = "unknown_feature";
        else if (string.Equals(feature.Rollout, "disabled", StringComparison.OrdinalIgnoreCase)) reason = "feature_disabled";
        else if (!feature.Enabled) reason = "feature_not_included";
        else if (!snapshot.Access.IsFull && _options.CurrentValue.BlockPaidOperationsWhenRestricted) reason = "access_restricted";

        if (reason is null)
        {
            BillingTelemetry.Decision(Product, featureKey, "allowed");
            return null;
        }
        return Denial(orgId, featureKey, reason, feature?.Type ?? FeatureTypes.Boolean, snapshot.Access.Reason, null, null, null, null);
    }

    private async Task<BillingDenial?> EvaluateCapacityAsync(Guid orgId, string featureKey, long requested, CancellationToken ct)
    {
        try
        {
            if (_options.CurrentValue.BlockPaidOperationsWhenRestricted)
            {
                var access = (await _entitlements.GetAsync(orgId, fresh: false, ct)).Access;
                if (access.IsRestricted)
                    return Denial(orgId, featureKey, "access_restricted", FeatureTypes.Capacity, access.Reason, null, null, requested, 0);
            }

            var current = await _counter.CountAsync(orgId, featureKey, ct);
            // Always a fresh decision from Nexa: cached snapshots never authorize capacity.
            var decision = await _capacity.CheckAsync(orgId, featureKey, current, requested, ct);
            if (decision.Allowed) return null;

            string? accessReason = null;
            if (decision.Reason == "no_access")
            {
                try { accessReason = (await _entitlements.GetAsync(orgId, fresh: false, ct)).Access.Reason; }
                catch (BillingServiceException) { /* keep generic code */ }
            }
            return Denial(orgId, featureKey, decision.Reason, FeatureTypes.Capacity, accessReason, decision.Current, decision.Limit, decision.Requested, decision.Remaining);
        }
        catch (BillingServiceException ex)
        {
            return Unavailable(orgId, featureKey, ex.ErrorCode ?? ex.StatusCode?.ToString() ?? "error");
        }
    }

    private BillingDenial Denial(Guid orgId, string featureKey, string reason, string featureType, string? accessReason,
        long? usage, decimal? limit, long? requested, decimal? remaining)
    {
        var code = BillingErrorCodes.FromDecision(reason, featureType, featureKey, accessReason);
        return new BillingDenial(code, MessageFor(code), Product, featureKey, usage, limit, requested, remaining,
            BillingErrorCodes.IsUpgradeEligible(code), _context.For(orgId).CorrelationId, reason);
    }

    private BillingDenial Unavailable(Guid orgId, string featureKey, string cause) =>
        new(BillingErrorCodes.ServiceUnavailable, MessageFor(BillingErrorCodes.ServiceUnavailable), Product, featureKey,
            null, null, null, null, false, _context.For(orgId).CorrelationId, cause);

    /// <summary>Enforced: throw. ObserveOnly: log + metric, continue. Fail closed only applies to Enforced.</summary>
    private void Apply(string featureKey, BillingDenial denial)
    {
        var mode = _options.CurrentValue.ModeFor(featureKey);
        if (mode == BillingEnforcementMode.Enforced)
        {
            BillingTelemetry.Decision(Product, featureKey, denial.Code == BillingErrorCodes.ServiceUnavailable ? "unavailable" : "denied", denial.Code);
            _logger.LogInformation("Billing denied {Feature}: {Code} ({Reason}), correlation {CorrelationId}",
                featureKey, denial.Code, denial.NexaReason, denial.CorrelationId);
            throw new BillingDeniedException(denial);
        }
        BillingTelemetry.Decision(Product, featureKey, "observed", denial.Code);
        _logger.LogWarning("Billing would deny {Feature}: {Code} ({Reason}) [ObserveOnly], correlation {CorrelationId}",
            featureKey, denial.Code, denial.NexaReason, denial.CorrelationId);
    }

    internal static string MessageFor(string code) => code switch
    {
        BillingErrorCodes.SubscriptionRequired => "An active NextHire subscription is required for this action.",
        BillingErrorCodes.SubscriptionInactive => "Your subscription is not active. Existing data stays available, but new paid resources cannot be created.",
        BillingErrorCodes.SubscriptionSuspended => "This organization's subscription is suspended.",
        BillingErrorCodes.FeatureNotIncluded => "This feature is not included in your current plan.",
        BillingErrorCodes.FeatureUnavailable => "This feature is not available.",
        BillingErrorCodes.CapacityExceeded => "Your plan limit for this resource has been reached.",
        BillingErrorCodes.UsageLimitExceeded => "Your usage allowance for this period has been reached.",
        BillingErrorCodes.AiTokensExhausted => "Your AI allowance for this period has been used.",
        _ => "Billing is temporarily unavailable. Please try again shortly.",
    };
}
