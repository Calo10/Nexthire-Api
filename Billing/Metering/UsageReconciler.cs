using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace nexthire_api.Billing.Metering;

/// <summary>Reads the provider-side outcome of a message handed to the Messenger Function.</summary>
public interface IMessageOutcomeReader
{
    /// <returns>"accepted", "failed", "pending" or "unknown", plus the provider message id when known.</returns>
    Task<(string Outcome, string? ProviderMessageId)> ReadAsync(string kind, string tenantId, string messageId, CancellationToken ct);
}

/// <summary>
/// Durable reconciliation of metering records (one pass). Safe to run on several instances: records are claimed with a lease.
///  - pending_confirmation → confirm again (keyed, replay-safe);  pending_release → release again;
///  - submitted messages → read the Messenger status: accepted → confirm, failed → release, still queued → wait (bounded);
///  - records stuck in flight after a crash/restart → AI: unresolved (outcome unknown, reservation returned);
///    units never submitted → released;
///  - after MaxReconcileAttempts → unresolved (kept for operators, never discarded).
/// </summary>
public sealed class UsageReconciler
{
    private readonly IMeteringStore _store;
    private readonly IBillingClient _client;
    private readonly IBillingContext _context;
    private readonly IMessageOutcomeReader _messages;
    private readonly IOptionsMonitor<MeteringOptions> _options;
    private readonly ILogger<UsageReconciler> _logger;

    public UsageReconciler(IMeteringStore store, IBillingClient client, IBillingContext context, IMessageOutcomeReader messages,
        IOptionsMonitor<MeteringOptions> options, ILogger<UsageReconciler> logger)
    {
        _store = store;
        _client = client;
        _context = context;
        _messages = messages;
        _options = options;
        _logger = logger;
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var opts = _options.CurrentValue;
        var due = await _store.ClaimDueAsync(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(opts.StaleInFlightMinutes), 100, TimeSpan.FromMinutes(5), ct);
        foreach (var r in due)
        {
            try
            {
                await ReconcileAsync(r, opts, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Reconciliation of metering record {RecordId} failed; it will be retried.", r.Id);
            }
        }
        return due.Count;
    }

    internal async Task ReconcileAsync(MeterRecord r, MeteringOptions opts, CancellationToken ct)
    {
        if (r.Attempts >= opts.MaxReconcileAttempts && r.Status is MeterStatuses.PendingConfirmation or MeterStatuses.PendingRelease)
        {
            await UnresolvedAsync(r, $"max_attempts:{r.LastError}");
            return;
        }

        switch (r.Status)
        {
            case MeterStatuses.PendingConfirmation when r.Kind == MeterKinds.Ai:
                await AiSettlement.ConfirmAsync(_store, _client, _context, r, _logger, ct);
                break;
            case MeterStatuses.PendingConfirmation:
                await MeterSettlement.ConfirmUnitAsync(_store, _client, _context, r, _logger, ct);
                break;
            case MeterStatuses.PendingRelease:
                await MeterSettlement.ReleaseAsync(_store, _client, _context, r, _logger, ct);
                break;
            case MeterStatuses.Submitted:
                await ReconcileSubmittedAsync(r, opts, ct);
                break;
            case MeterStatuses.Invoking when r.Kind == MeterKinds.Ai:
                // Process stopped during the provider call: usage unknown. Return the reservation, keep the record for operators.
                await MeterSettlement.ReleaseAsync(_store, _client, _context, r, _logger, ct);
                await UnresolvedAsync(r, "interrupted_during_provider_call");
                break;
            case MeterStatuses.Reserving or MeterStatuses.Reserved or MeterStatuses.Invoking:
                // Never handed to the provider (or the hand-off cannot be proven): return the allowance.
                r.LastError = "interrupted_before_submission";
                await MeterSettlement.ReleaseAsync(_store, _client, _context, r, _logger, ct);
                break;
        }
    }

    private async Task ReconcileSubmittedAsync(MeterRecord r, MeteringOptions opts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.ExternalId) || string.IsNullOrWhiteSpace(r.TenantId))
        {
            await UnresolvedAsync(r, "missing_message_reference");
            return;
        }

        var (outcome, providerId) = await _messages.ReadAsync(r.Kind, r.TenantId!, r.ExternalId!, ct);
        r.ProviderMessageId = providerId ?? r.ProviderMessageId;
        switch (outcome)
        {
            case "accepted":
                await MeterSettlement.ConfirmUnitAsync(_store, _client, _context, r, _logger, ct);
                break;
            case "not_found" when DateTimeOffset.UtcNow - r.UpdatedAt > TimeSpan.FromMinutes(10):
            case "failed":
                r.LastError = outcome == "failed" ? "provider_rejected" : "not_accepted_by_messenger";
                await MeterSettlement.ReleaseAsync(_store, _client, _context, r, _logger, ct);
                break;
            case "uncertain":
                // The Messenger timed out talking to the provider and will not resend: an operator decides (replay confirms).
                await UnresolvedAsync(r, "provider_outcome_uncertain");
                return;
            default:
                if (DateTimeOffset.UtcNow - r.CreatedAt > TimeSpan.FromHours(opts.MessageAcceptanceTimeoutHours))
                {
                    // Outcome still unknown: never resend, never guess. Reservation stays until Nexa expires it; operators decide.
                    await UnresolvedAsync(r, $"acceptance_unknown:{outcome}");
                    return;
                }
                r.Attempts++;
                r.NextAttemptAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(900, 20 * Math.Pow(2, Math.Min(r.Attempts, 6))));
                await _store.UpdateAsync(r, ct);
                break;
        }
    }

    private async Task UnresolvedAsync(MeterRecord r, string reason)
    {
        r.Status = MeterStatuses.Unresolved;
        r.LastError = reason;
        r.NextAttemptAt = null;
        await _store.UpdateAsync(r, CancellationToken.None);
        BillingTelemetry.Failure(r.Product, $"metering_{r.Kind}", "unresolved");
        _logger.LogWarning("Metering record {RecordId} ({Kind}, org {OrgId}) is unresolved: {Reason}", r.Id, r.Kind, r.OrgId, reason);
    }

    /// <summary>Operator replay of an unresolved record: AI with provider usage → confirm again; messages → read the Messenger status again.</summary>
    public async Task<MeterRecord?> ReplayAsync(Guid id, CancellationToken ct)
    {
        var r = await _store.GetAsync(id, ct);
        if (r is null || r.Status != MeterStatuses.Unresolved) return r;
        r.Attempts = 0;
        if (r.Kind == MeterKinds.Ai && r.InputTokens is not null)
        {
            r.Status = MeterStatuses.PendingConfirmation;
            await AiSettlement.ConfirmAsync(_store, _client, _context, r, _logger, ct);
        }
        else if (r.Kind is MeterKinds.Email or MeterKinds.WhatsApp && r.ExternalId is not null)
        {
            r.Status = MeterStatuses.Submitted;
            r.CreatedAt = DateTimeOffset.UtcNow; // new acceptance window for the replay
            await ReconcileSubmittedAsync(r, _options.CurrentValue, ct);
        }
        return await _store.GetAsync(id, ct);
    }
}

public sealed class UsageReconcilerHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<MeteringOptions> _options;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _enforcement;
    private readonly ILogger<UsageReconcilerHostedService> _logger;

    public UsageReconcilerHostedService(IServiceScopeFactory scopes, IOptionsMonitor<MeteringOptions> options,
        IOptionsMonitor<BillingEnforcementOptions> enforcement, ILogger<UsageReconcilerHostedService> logger)
    {
        _scopes = scopes;
        _options = options;
        _enforcement = enforcement;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Runs whenever billing is not Disabled, and also right after switching back to Disabled so nothing stays pending.
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<UsageReconciler>().RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Usage reconciliation pass failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.CurrentValue.ReconcileIntervalSeconds, 5, 3600)), stoppingToken);
        }
    }
}
