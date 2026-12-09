using Dapper;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using nexthire_api.Data;

namespace nexthire_api.Billing;

public sealed record CapacityDiff(
    string FeatureKey,
    long LocalCount,
    decimal? NexaReported,
    decimal? Limit,
    bool Unlimited,
    bool Differs,
    bool OverCapacity);

public sealed record ReconciliationReport(
    Guid OrganizationId,
    string Product,
    bool DryRun,
    string AccessLevel,
    string? PlanKey,
    IReadOnlyList<CapacityDiff> Capacities,
    int SnapshotsReported,
    string? Error,
    DateTimeOffset RanAt);

/// <summary>
/// Compares NextHire's live counts with the capacity snapshots Nexa Billing holds and, when not a dry run, reports the live
/// counts (absolute, idempotent snapshots). It never changes NextHire data, never deletes or resets anything, never assigns a
/// subscription. Over-capacity is reported, not corrected: downgrades never delete customer data.
/// </summary>
public sealed class BillingReconciliationService
{
    private readonly ICapacityCounter _counter;
    private readonly IEntitlementService _entitlements;
    private readonly ICapacityService _capacity;
    private readonly IBillingContext _context;
    private readonly IDbConnectionFactory _db;
    private readonly ILogger<BillingReconciliationService> _logger;

    public BillingReconciliationService(ICapacityCounter counter, IEntitlementService entitlements, ICapacityService capacity,
        IBillingContext context, IDbConnectionFactory db, ILogger<BillingReconciliationService> logger)
    {
        _counter = counter;
        _entitlements = entitlements;
        _capacity = capacity;
        _context = context;
        _db = db;
        _logger = logger;
    }

    public async Task<ReconciliationReport> ReconcileOrganizationAsync(Guid orgId, bool dryRun, string actor, CancellationToken ct = default)
    {
        var product = _context.Product;
        EntitlementsSnapshot snapshot;
        try
        {
            snapshot = await _entitlements.GetAsync(orgId, fresh: true, ct);
        }
        catch (BillingServiceException ex)
        {
            Audit(orgId, dryRun, actor, 0, 0, ex.ErrorCode ?? "unavailable");
            return new ReconciliationReport(orgId, product, dryRun, "unknown", null, [], 0, BillingErrorCodes.ServiceUnavailable, DateTimeOffset.UtcNow);
        }

        var diffs = new List<CapacityDiff>();
        var reported = 0;
        foreach (var key in NextHireBillingFeatures.CountedCapacities)
        {
            var feature = snapshot.Get(key);
            if (feature is null || feature.Type != FeatureTypes.Capacity) continue;
            var local = await _counter.CountAsync(orgId, key, ct);
            var differs = feature.Used is not { } used || used != local;
            var over = !feature.Unlimited && feature.Limit is { } limit && local > limit;
            diffs.Add(new CapacityDiff(key, local, feature.Used, feature.Unlimited ? null : feature.Limit, feature.Unlimited, differs, over));
            if (differs) BillingTelemetry.ReconciliationDiff(product, key);
            if (!dryRun && differs && await _capacity.TryReportAsync(orgId, key, local, "nexthire.reconciliation", ct)) reported++;
        }

        Audit(orgId, dryRun, actor, diffs.Count(d => d.Differs), reported, null);
        return new ReconciliationReport(orgId, product, dryRun, snapshot.Access.Level, snapshot.Plan?.Key, diffs, reported, null, DateTimeOffset.UtcNow);
    }

    /// <summary>Organizations that own NextHire resources (product-level run). Read-only.</summary>
    public async Task<IReadOnlyList<Guid>> ListOrganizationsAsync(CancellationToken ct = default)
    {
        using var connection = _db.CreateConnection();
        var ids = await connection.QueryAsync<Guid>(new CommandDefinition(
            @"SELECT org_id FROM nh_users UNION SELECT org_id FROM jobs UNION SELECT org_id FROM candidates", cancellationToken: ct));
        return ids.Where(id => id != Guid.Empty).Distinct().ToList();
    }

    private void Audit(Guid orgId, bool dryRun, string actor, int differences, int reported, string? error) =>
        // Structured audit event (no customer data): who, which org, dry run or apply, how many differences / snapshots.
        _logger.LogInformation(
            "AUDIT billing.reconciliation org={OrgId} product={Product} dryRun={DryRun} actor={Actor} differences={Differences} reported={Reported} error={Error}",
            orgId, _context.Product, dryRun, actor, differences, reported, error);
}
