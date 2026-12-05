using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using Xunit;
using Xunit.Abstractions;

namespace nexthire_api.Tests.Billing;

/// <summary>
/// End-to-end against a running Nexa-Api (dev) with a NextHire-only service key. Opt-in: runs only when
/// NEXA_BILLING_IT_BASEURL, NEXA_BILLING_IT_KEY, NEXA_BILLING_IT_ORG (org with a NextHire subscription) and
/// NEXA_BILLING_IT_ORG_NOSUB (org without one) are set; otherwise each test reports "not configured" and returns.
/// Never point it at production.
/// </summary>
public class NexaBillingIntegrationTests
{
    private readonly ITestOutputHelper _out;
    private static readonly string? BaseUrl = Environment.GetEnvironmentVariable("NEXA_BILLING_IT_BASEURL");
    private static readonly string? Key = Environment.GetEnvironmentVariable("NEXA_BILLING_IT_KEY");
    private static readonly Guid Org = Guid.TryParse(Environment.GetEnvironmentVariable("NEXA_BILLING_IT_ORG"), out var g) ? g : Guid.Empty;
    private static readonly Guid OrgNoSub = Guid.TryParse(Environment.GetEnvironmentVariable("NEXA_BILLING_IT_ORG_NOSUB"), out var h) ? h : Guid.Empty;

    public NexaBillingIntegrationTests(ITestOutputHelper output) => _out = output;

    private bool Configured()
    {
        var ok = !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Key) && Org != Guid.Empty && OrgNoSub != Guid.Empty;
        if (!ok) _out.WriteLine("Integration not configured (NEXA_BILLING_IT_*): skipped.");
        return ok;
    }

    private static (NexaBillingClient Client, EntitlementService Entitlements, CapacityService Capacity, IBillingContext Context) Real(string product = "nexthire")
    {
        var options = new StaticOptions<BillingClientOptions>(new BillingClientOptions { BaseUrl = BaseUrl!, ServiceKey = Key!, Product = product, CacheSeconds = 60 });
        var client = new NexaBillingClient(new HttpClient { BaseAddress = new Uri(BaseUrl!.TrimEnd('/') + "/") }, options, NullLogger<NexaBillingClient>.Instance);
        var cache = new MemoryBillingCache(new MemoryCache(new MemoryCacheOptions()), options);
        var context = new BillingContextFactory(options);
        return (client, new EntitlementService(client, cache, context), new CapacityService(client, context, cache, NullLogger<CapacityService>.Instance), context);
    }

    private static BillingGuard Guard(FakeCounter counter, ICapacityLock? capacityLock = null)
    {
        var (_, entitlements, capacity, context) = Real();
        return new BillingGuard(new StaticOptions<BillingEnforcementOptions>(new BillingEnforcementOptions { Mode = BillingEnforcementMode.Enforced }),
            entitlements, capacity, counter, capacityLock ?? new InMemoryCapacityLock(), context, NullLogger<BillingGuard>.Instance);
    }

    [Fact]
    public async Task Entitlements_are_read_dynamically_from_nexa()
    {
        if (!Configured()) return;
        var (client, _, _, _) = Real();
        var s = await client.GetEntitlementsAsync(new BillingCallContext(Org, "nexthire", "it-ent"), fresh: true);
        s.OrganizationId.Should().Be(Org);
        s.Access.IsFull.Should().BeTrue();
        s.Features.Should().ContainKey(NextHireBillingFeatures.ActiveJobs);
        s.Features.Values.Should().Contain(f => f.CustomerVisible, "Nexa-Api exposes the customer visibility flag");
        _out.WriteLine($"plan={s.Plan?.Key} features={s.Features.Count} jobs.active.max={s.Get(NextHireBillingFeatures.ActiveJobs)?.Limit}");
    }

    [Fact]
    public async Task Race_at_limit_minus_one_lets_exactly_one_activation_through()
    {
        if (!Configured()) return;
        var (_, entitlements, _, _) = Real();
        var limit = (long)(await entitlements.GetAsync(Org, fresh: true)).Get(NextHireBillingFeatures.ActiveJobs)!.Limit!.Value;
        var counter = new FakeCounter(limit - 1);
        var guard = Guard(counter);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            try { return (await guard.WithCapacityAsync(Org, NextHireBillingFeatures.ActiveJobs, 1, counter.CreateAsync), (string?)null); }
            catch (BillingDeniedException ex) { return (false, ex.Code); }
        })));

        results.Count(r => r.Item1).Should().Be(1);
        results.Single(r => !r.Item1).Item2.Should().Be(BillingErrorCodes.CapacityExceeded);
        counter.Value.Should().Be(limit);
        _out.WriteLine($"limit={limit}, final={counter.Value}");
    }

    [Fact]
    public async Task Capacity_snapshot_is_reported_to_nexa()
    {
        if (!Configured()) return;
        var counter = new FakeCounter(3);
        var guard = Guard(counter);
        await guard.ReportCapacityAsync(Org, NextHireBillingFeatures.ActiveJobs);
        var (_, entitlements, _, _) = Real();
        var used = (await entitlements.GetAsync(Org, fresh: true)).Get(NextHireBillingFeatures.ActiveJobs)!.Used;
        used.Should().Be(3);
    }

    [Fact]
    public async Task Organization_without_subscription_is_denied()
    {
        if (!Configured()) return;
        var guard = Guard(new FakeCounter(0));
        var act = () => guard.WithCapacityAsync(OrgNoSub, NextHireBillingFeatures.ActiveJobs, 1, _ => Task.FromResult(true));
        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.SubscriptionRequired);
    }

    [Fact]
    public async Task Boolean_gates_match_the_plan()
    {
        if (!Configured()) return;
        var (_, entitlements, _, _) = Real();
        var s = await entitlements.GetAsync(Org, fresh: true);
        var guard = Guard(new FakeCounter(0));
        var included = s.Features.Values.First(f => f.Type == FeatureTypes.Boolean && f.Enabled && f.Rollout != "disabled");
        await guard.RequireFeatureAsync(Org, included.Key);
        var excluded = s.Features.Values.FirstOrDefault(f => f.Type == FeatureTypes.Boolean && !f.Enabled);
        if (excluded is not null)
        {
            var act = () => guard.RequireFeatureAsync(Org, excluded.Key);
            (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.FeatureNotIncluded);
        }
        _out.WriteLine($"included={included.Key} excluded={excluded?.Key}");
    }

    [Fact]
    public async Task NextHire_key_cannot_read_another_products_billing()
    {
        if (!Configured()) return;
        var (client, _, _, _) = Real("leadsphere");
        var act = () => client.GetEntitlementsAsync(new BillingCallContext(Org, "leadsphere", "it-xprod"), fresh: false);
        var ex = (await act.Should().ThrowAsync<BillingServiceException>()).Which;
        ex.StatusCode.Should().Be(403);
        ex.ErrorCode.Should().Be("product_not_allowed");
    }

    [Fact]
    public async Task Invalid_service_key_is_rejected()
    {
        if (!Configured()) return;
        var options = new StaticOptions<BillingClientOptions>(new BillingClientOptions { BaseUrl = BaseUrl!, ServiceKey = "not-a-valid-key", Product = "nexthire" });
        var client = new NexaBillingClient(new HttpClient { BaseAddress = new Uri(BaseUrl!.TrimEnd('/') + "/") }, options, NullLogger<NexaBillingClient>.Instance);
        var act = () => client.GetEntitlementsAsync(new BillingCallContext(Org, "nexthire", "it-badkey"), false);
        (await act.Should().ThrowAsync<BillingServiceException>()).Which.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task Capacity_report_on_a_boolean_feature_is_refused()
    {
        if (!Configured()) return;
        var (client, _, _, _) = Real();
        var act = () => client.ReportCapacityAsync(new BillingCallContext(Org, "nexthire", "it-cap"), NextHireBillingFeatures.AiAgents, 1, "it");
        (await act.Should().ThrowAsync<BillingServiceException>()).Which.ErrorCode.Should().Be("not_capacity_feature");
    }
}
