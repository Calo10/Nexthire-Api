using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace nexthire_api.Billing.Metering;

/// <summary>A unit reservation handed to the caller (one logical message or execution).</summary>
public sealed record MeterTicket(Guid? RecordId, BillingEnforcementMode Mode, bool AlreadyProcessed, string? ExistingStatus = null)
{
    public static readonly MeterTicket Disabled = new(null, BillingEnforcementMode.Disabled, false);
    public bool IsMetered => RecordId is not null;
}

/// <summary>
/// Metering of unit consumption features (emails per recipient, WhatsApp messages, workflow executions) against Nexa's monthly allowance.
/// Reserve before the paid step, confirm at the documented boundary (provider acceptance / execution start), release on a definite failure.
/// The operation key identifies the logical unit: reusing it (retries, duplicate deliveries) never consumes again.
/// </summary>
public interface IConsumptionMeter
{
    Task<MeterTicket> ReserveAsync(Guid orgId, string kind, string featureKey, string operation, long quantity, string operationKey,
        string? tenantId = null, CancellationToken ct = default);

    /// <summary>True when the feature is metered (ObserveOnly or Enforced): callers must then supply a trusted organization.</summary>
    bool RequiresTrustedOrg(string featureKey);

    /// <summary>The unit was handed to an asynchronous provider pipeline (Messenger); acceptance is confirmed later by the reconciler.</summary>
    Task MarkSubmittedAsync(MeterTicket ticket, string? externalId, CancellationToken ct = default);

    /// <summary>Confirms consumption now (synchronous boundary reached).</summary>
    Task ConfirmAsync(MeterTicket ticket, long? actualQuantity = null, CancellationToken ct = default);

    /// <summary>Definite failure before the paid boundary: returns the reserved allowance.</summary>
    Task ReleaseAsync(MeterTicket ticket, string reason, CancellationToken ct = default);

    /// <summary>The outcome cannot be known (e.g. a timeout after the request was sent). Kept for operators; never resent blindly.</summary>
    Task MarkUncertainAsync(MeterTicket ticket, string reason, CancellationToken ct = default);
}

public sealed class ConsumptionMeter : IConsumptionMeter
{
    private readonly IMeteringStore _store;
    private readonly IBillingClient _client;
    private readonly IBillingContext _context;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _enforcement;
    private readonly IOptionsMonitor<MeteringOptions> _options;
    private readonly ILogger<ConsumptionMeter> _logger;

    public ConsumptionMeter(IMeteringStore store, IBillingClient client, IBillingContext context,
        IOptionsMonitor<BillingEnforcementOptions> enforcement, IOptionsMonitor<MeteringOptions> options, ILogger<ConsumptionMeter> logger)
    {
        _store = store;
        _client = client;
        _context = context;
        _enforcement = enforcement;
        _options = options;
        _logger = logger;
    }

    public async Task<MeterTicket> ReserveAsync(Guid orgId, string kind, string featureKey, string operation, long quantity, string operationKey,
        string? tenantId = null, CancellationToken ct = default)
    {
        if (orgId == Guid.Empty) throw new ArgumentException("A trusted organization id is required for metering.", nameof(orgId));
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
        var mode = _enforcement.CurrentValue.ModeFor(featureKey);
        if (mode == BillingEnforcementMode.Disabled) return MeterTicket.Disabled;

        var call = _context.For(orgId);
        var (record, created) = await _store.CreateAsync(new MeterRecord
        {
            OrgId = orgId, Product = call.Product, Kind = kind, FeatureKey = featureKey, OperationKey = $"{kind}:{operationKey}", Operation = operation,
            Mode = mode.ToString(), Status = mode == BillingEnforcementMode.Enforced ? MeterStatuses.Reserving : MeterStatuses.Observed,
            Quantity = quantity, TenantId = tenantId, CorrelationId = call.CorrelationId,
        }, ct);

        if (!created)
        {
            // Same logical unit seen again (retry, duplicate delivery, restart): never consume twice.
            if (record.OrgId != orgId) throw new InvalidOperationException("Metering key collision across organizations.");
            var processed = record.Status is not (MeterStatuses.Reserving or MeterStatuses.Blocked);
            if (record.Status == MeterStatuses.Blocked)
                return await ReserveAgainAfterBlockAsync(record, mode, call, ct);
            return new MeterTicket(record.Id, mode, processed, record.Status);
        }

        if (mode == BillingEnforcementMode.ObserveOnly)
        {
            BillingTelemetry.Decision(call.Product, featureKey, "observed");
            return new MeterTicket(record.Id, mode, false);
        }
        return await ReserveInNexaAsync(record, mode, call, ct);
    }

    private async Task<MeterTicket> ReserveAgainAfterBlockAsync(MeterRecord record, BillingEnforcementMode mode, BillingCallContext call, CancellationToken ct)
    {
        // A unit refused earlier (allowance exhausted) may be attempted again after renewal or a credit purchase.
        if (mode != BillingEnforcementMode.Enforced)
        {
            record.Status = MeterStatuses.Observed;
            await _store.UpdateAsync(record, ct);
            return new MeterTicket(record.Id, mode, false);
        }
        record.Status = MeterStatuses.Reserving;
        await _store.UpdateAsync(record, ct);
        return await ReserveInNexaAsync(record, mode, call, ct);
    }

    private async Task<MeterTicket> ReserveInNexaAsync(MeterRecord record, BillingEnforcementMode mode, BillingCallContext call, CancellationToken ct)
    {
        var ttl = record.Kind == MeterKinds.WorkflowExecution ? _options.CurrentValue.ExecutionReservationTtlSeconds : _options.CurrentValue.MessageReservationTtlSeconds;
        ReservationResult result;
        try
        {
            result = await _client.ReserveAsync(call, record.FeatureKey, record.Quantity, ttl, $"nh:{record.Id:N}:reserve", ct);
        }
        catch (BillingServiceException ex) when (ex.StatusCode is 402 or 403 && ex.ErrorCode is not null)
        {
            // A decision, not an outage: e.g. 403 feature_not_included (allowance 0 in the plan), 402 no_access.
            record.Status = MeterStatuses.Blocked;
            record.LastError = ex.ErrorCode;
            await _store.UpdateAsync(record, ct);
            var code = ex.ErrorCode == "feature_not_included" && record.Kind != MeterKinds.Ai
                ? BillingErrorCodes.UsageLimitExceeded // an included allowance of 0 behaves like an exhausted one (upgrade-eligible)
                : BillingErrorCodes.FromDecision(ex.ErrorCode, FeatureTypes.Consumption, record.FeatureKey);
            throw new BillingDeniedException(Denial(call, record, code, ex.ErrorCode));
        }
        catch (BillingServiceException ex)
        {
            record.Status = MeterStatuses.Blocked;
            record.LastError = $"billing_unavailable:{ex.ErrorCode ?? ex.StatusCode?.ToString()}";
            await _store.UpdateAsync(record, ct);
            throw new BillingDeniedException(Denial(call, record, BillingErrorCodes.ServiceUnavailable, ex.ErrorCode ?? "unavailable"));
        }

        if (!result.Success)
        {
            record.Status = MeterStatuses.Blocked;
            record.LastError = result.Reason;
            await _store.UpdateAsync(record, ct);
            var code = BillingErrorCodes.FromDecision(result.Reason ?? "limit_exceeded", FeatureTypes.Consumption, record.FeatureKey);
            BillingTelemetry.Decision(call.Product, record.FeatureKey, "denied", code);
            throw new BillingDeniedException(Denial(call, record, code, result.Reason));
        }

        record.Status = MeterStatuses.Reserved;
        record.ReservationId = result.Reservation!.Id;
        await _store.UpdateAsync(record, ct);
        BillingTelemetry.Decision(call.Product, record.FeatureKey, "allowed");
        return new MeterTicket(record.Id, mode, false);
    }

    public bool RequiresTrustedOrg(string featureKey) => _enforcement.CurrentValue.ModeFor(featureKey) == BillingEnforcementMode.Enforced;

    public async Task MarkSubmittedAsync(MeterTicket ticket, string? externalId, CancellationToken ct = default)
    {
        var r = await LoadAsync(ticket, ct);
        if (r is null) return;
        r.ExternalId = externalId ?? r.ExternalId;
        if (r.Status == MeterStatuses.Reserved)
        {
            r.Status = MeterStatuses.Submitted;
            r.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(20);
        }
        await _store.UpdateAsync(r, ct);
    }

    public async Task ConfirmAsync(MeterTicket ticket, long? actualQuantity = null, CancellationToken ct = default)
    {
        var r = await LoadAsync(ticket, ct);
        if (r is null || r.Status is MeterStatuses.Observed or MeterStatuses.Confirmed) return;
        if (actualQuantity is { } q) r.Quantity = q;
        await MeterSettlement.ConfirmUnitAsync(_store, _client, _context, r, _logger, ct);
    }

    public async Task ReleaseAsync(MeterTicket ticket, string reason, CancellationToken ct = default)
    {
        var r = await LoadAsync(ticket, ct);
        if (r is null || MeterStatuses.IsFinal(r.Status) && r.Status != MeterStatuses.Observed) return;
        r.LastError = reason;
        if (r.Status == MeterStatuses.Observed)
        {
            r.Status = MeterStatuses.Released;
            await _store.UpdateAsync(r, ct);
            return;
        }
        await MeterSettlement.ReleaseAsync(_store, _client, _context, r, _logger, ct);
    }

    public async Task MarkUncertainAsync(MeterTicket ticket, string reason, CancellationToken ct = default)
    {
        var r = await LoadAsync(ticket, ct);
        if (r is null || MeterStatuses.IsFinal(r.Status)) return;
        // The message may have been accepted: keep the reservation and let the reconciler read the Messenger status.
        r.LastError = $"uncertain:{reason}";
        if (r.Status == MeterStatuses.Reserved) r.Status = MeterStatuses.Submitted;
        r.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(30);
        await _store.UpdateAsync(r, ct);
    }

    private async Task<MeterRecord?> LoadAsync(MeterTicket ticket, CancellationToken ct) =>
        ticket.RecordId is { } id ? await _store.GetAsync(id, ct) : null;

    private BillingDenial Denial(BillingCallContext call, MeterRecord r, string code, string? reason) =>
        new(code, BillingGuard.MessageFor(code), call.Product, r.FeatureKey, null, null, r.Quantity, null,
            BillingErrorCodes.IsUpgradeEligible(code), call.CorrelationId, reason);
}

/// <summary>Shared confirm / release steps (used inline and by the reconciler). Durable state is written before and after each Nexa call.</summary>
internal static class MeterSettlement
{
    public static async Task ConfirmUnitAsync(IMeteringStore store, IBillingClient client, IBillingContext context, MeterRecord r, ILogger logger, CancellationToken ct)
    {
        var call = context.For(r.OrgId) with { CorrelationId = r.CorrelationId ?? context.For(r.OrgId).CorrelationId };
        try
        {
            if (r.ReservationId is { } reservationId)
            {
                try
                {
                    await client.CommitAsync(call, reservationId, r.Quantity, ct);
                }
                catch (BillingServiceException ex) when (ex.StatusCode == 409)
                {
                    // Reservation released meanwhile (e.g. by the expiry sweeper before a late acceptance): the unit was still consumed.
                    await client.RecordUsageAsync(call, r.FeatureKey, r.Quantity, $"nexthire.{r.Kind}", r.CreatedAt, $"nh:{r.Id:N}:usage", ct);
                }
            }
            else
            {
                await client.RecordUsageAsync(call, r.FeatureKey, r.Quantity, $"nexthire.{r.Kind}", r.CreatedAt, $"nh:{r.Id:N}:usage", ct);
            }
            r.Status = MeterStatuses.Confirmed;
            r.LastError = null;
            r.NextAttemptAt = null;
        }
        catch (BillingServiceException ex)
        {
            r.Status = MeterStatuses.PendingConfirmation;
            r.Attempts++;
            r.LastError = $"confirm_failed:{ex.StatusCode}:{ex.ErrorCode}";
            r.NextAttemptAt = DateTimeOffset.UtcNow + Backoff(r.Attempts);
            logger.LogWarning("Billing confirmation of {Kind} {RecordId} failed ({Status} {Code}); queued for reconciliation.", r.Kind, r.Id, ex.StatusCode, ex.ErrorCode);
        }
        await store.UpdateAsync(r, CancellationToken.None);
    }

    public static async Task ReleaseAsync(IMeteringStore store, IBillingClient client, IBillingContext context, MeterRecord r, ILogger logger, CancellationToken ct)
    {
        if (r.ReservationId is not { } reservationId)
        {
            r.Status = MeterStatuses.Released;
            await store.UpdateAsync(r, CancellationToken.None);
            return;
        }
        try
        {
            await client.ReleaseAsync(context.For(r.OrgId), reservationId, ct);
            r.Status = MeterStatuses.Released;
            r.NextAttemptAt = null;
        }
        catch (BillingServiceException ex) when (ex.StatusCode is 404 or 409)
        {
            r.Status = MeterStatuses.Released; // already released / expired on the Nexa side
            r.NextAttemptAt = null;
        }
        catch (BillingServiceException ex)
        {
            r.Status = MeterStatuses.PendingRelease;
            r.Attempts++;
            r.NextAttemptAt = DateTimeOffset.UtcNow + Backoff(r.Attempts);
            logger.LogWarning("Billing release of {Kind} {RecordId} failed ({Status} {Code}); queued (Nexa also expires it by TTL).", r.Kind, r.Id, ex.StatusCode, ex.ErrorCode);
        }
        await store.UpdateAsync(r, CancellationToken.None);
    }

    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 15 * Math.Pow(2, Math.Min(attempts, 8))));
}
