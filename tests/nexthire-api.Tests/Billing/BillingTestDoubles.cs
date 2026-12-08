using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using nexthire_api.Billing;

namespace nexthire_api.Tests.Billing;

internal sealed class StaticOptions<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; set; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal sealed class FixedContext : IBillingContext
{
    public string Product => "nexthire";
    public BillingCallContext For(Guid organizationId) => new(organizationId, Product, "test-correlation");
}

internal static class Snapshots
{
    public static EntitlementsSnapshot Of(Guid org, string level = AccessLevels.Full, string reason = "active", params FeatureEntitlement[] features) => new()
    {
        OrganizationId = org,
        Product = "nexthire",
        SubscriptionStatus = level == AccessLevels.Full ? "active" : "past_due",
        Plan = new PlanInfo { Key = "nexthire_starter", Name = "Starter", Interval = "month" },
        Access = new AccessInfo { Level = level, Reason = reason },
        Features = features.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase),
        FetchedAt = DateTimeOffset.UtcNow,
    };

    public static FeatureEntitlement Bool(string key, bool enabled, string rollout = "available") =>
        new() { Key = key, Type = FeatureTypes.Boolean, Enabled = enabled, Rollout = rollout, CustomerVisible = true };

    public static FeatureEntitlement Capacity(string key, decimal? limit, bool unlimited = false) =>
        new() { Key = key, Type = FeatureTypes.Capacity, Enabled = true, Limit = limit, Unlimited = unlimited, Rollout = "available", CustomerVisible = true };
}

internal sealed class FakeEntitlements : IEntitlementService
{
    public Func<EntitlementsSnapshot>? Snapshot { get; set; }
    public Exception? Failure { get; set; }
    public int Calls;

    public Task<EntitlementsSnapshot> GetAsync(Guid organizationId, bool fresh = false, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Calls);
        if (Failure is not null) throw Failure;
        return Task.FromResult(Snapshot!());
    }

    public void Invalidate(Guid organizationId) { }
}

/// <summary>Applies the same rule as Nexa-Api EntitlementResolver.Check for capacity (current + requested ≤ limit).</summary>
internal sealed class FakeCapacity : ICapacityService
{
    public decimal? Limit { get; set; } = 10;
    public bool Unlimited { get; set; }
    public Exception? Failure { get; set; }
    public TimeSpan CheckDelay { get; set; } = TimeSpan.Zero;
    public int Checks;
    public ConcurrentQueue<(string Key, long Quantity)> Reports { get; } = new();

    public async Task<EntitlementDecision> CheckAsync(Guid organizationId, string featureKey, long currentQuantity, long requested, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Checks);
        if (CheckDelay > TimeSpan.Zero) await Task.Delay(CheckDelay, ct);
        if (Failure is not null) throw Failure;
        if (Unlimited) return new EntitlementDecision { Allowed = true, Reason = "unlimited", FeatureKey = featureKey, Current = currentQuantity, Requested = requested };
        var limit = Limit ?? 0;
        var ok = currentQuantity + requested <= limit;
        return new EntitlementDecision
        {
            Allowed = ok, Reason = ok ? "ok" : "limit_exceeded", FeatureKey = featureKey, Limit = limit, Current = currentQuantity,
            Requested = requested, Remaining = Math.Max(0, limit - currentQuantity) - (ok ? requested : 0),
        };
    }

    public Task<bool> TryReportAsync(Guid organizationId, string featureKey, long quantity, string source, CancellationToken ct = default)
    {
        Reports.Enqueue((featureKey, quantity));
        return Task.FromResult(true);
    }
}

/// <summary>In-memory resource store: Count is what NextHire would count in SQL; Create adds one after a small delay (like an INSERT).</summary>
internal sealed class FakeCounter : ICapacityCounter
{
    private long _count;
    public FakeCounter(long initial) => _count = initial;
    public long Value => Interlocked.Read(ref _count);
    public bool CanCount(string featureKey) => true;
    public Task<long> CountAsync(Guid orgId, string featureKey, CancellationToken ct = default) => Task.FromResult(Value);

    public async Task<bool> CreateAsync(CancellationToken ct)
    {
        await Task.Delay(30, ct);
        Interlocked.Increment(ref _count);
        return true;
    }
}

/// <summary>Lock that does not serialize (to show why the capacity lock is needed).</summary>
internal sealed class NoLock : ICapacityLock
{
    public Task<IAsyncDisposable?> TryAcquireAsync(Guid orgId, string featureKey, TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult<IAsyncDisposable?>(new Nothing());

    private sealed class Nothing : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class NeverLock : ICapacityLock
{
    public Task<IAsyncDisposable?> TryAcquireAsync(Guid orgId, string featureKey, TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult<IAsyncDisposable?>(null);
}

internal sealed class GuardFixture
{
    public Guid Org { get; } = Guid.NewGuid();
    public FakeEntitlements Entitlements { get; } = new();
    public FakeCapacity Capacity { get; } = new();
    public FakeCounter Counter { get; set; } = new(0);
    public ICapacityLock Lock { get; set; } = new InMemoryCapacityLock();
    public BillingEnforcementOptions Options { get; } = new() { Mode = BillingEnforcementMode.Enforced };

    public GuardFixture()
    {
        Entitlements.Snapshot = () => Snapshots.Of(Org, AccessLevels.Full, "active",
            Snapshots.Capacity(NextHireBillingFeatures.ActiveJobs, 10),
            Snapshots.Bool(NextHireBillingFeatures.AiAgents, true),
            Snapshots.Bool(NextHireBillingFeatures.MetaIntegration, false));
    }

    public BillingGuard Build() => new(new StaticOptions<BillingEnforcementOptions>(Options), Entitlements, Capacity, Counter, Lock,
        new FixedContext(), NullLogger<BillingGuard>.Instance);
}

/// <summary>Scripted HTTP responses; records every request.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public ScriptedHandler Then(HttpStatusCode status, string? json = null)
    {
        _responses.Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = json is null ? new StringContent("") : new StringContent(json, Encoding.UTF8, "application/json"),
        });
        return this;
    }

    public ScriptedHandler ThenThrow(Exception ex)
    {
        _responses.Enqueue(_ => throw ex);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
        if (_responses.Count == 0) throw new InvalidOperationException("No scripted response left.");
        return _responses.Dequeue()(request);
    }
}
