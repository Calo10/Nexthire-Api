using System.Text.Json;

namespace Nexa.Billing.Client;

/// <summary>
/// Thin typed client of the Nexa Billing internal API (v1/internal/billing/orgs/{org}/products/{product}).
/// Every call carries the organization, product, service key and correlation id; mutations also carry an idempotency key.
/// Throws <see cref="BillingServiceException"/> on transport failures; a 402 on reservations is returned as a failed result, not thrown.
/// </summary>
public interface IBillingClient
{
    Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default);

    /// <summary>Authoritative check. For capacity features pass the product's own live count in <paramref name="current"/>.</summary>
    Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default);

    /// <summary>Reports the current quantity of a capacity feature (idempotent snapshot).</summary>
    Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default);

    /// <summary>Reserves consumption (consumption features only). <paramref name="idempotencyKey"/> must be stable across retries.</summary>
    Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default);

    Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default);

    Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default);

    /// <summary>Records consumption that happened without a reservation. <paramref name="idempotencyKey"/> must be stable across retries.</summary>
    Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default);

    /// <summary>Public catalog of the product (public plans, prices, advertised features). No second catalog is kept in the product.</summary>
    Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default);
}

public sealed record ReservationResult(bool Success, UsageReservation? Reservation, string? Reason, bool Replayed);
