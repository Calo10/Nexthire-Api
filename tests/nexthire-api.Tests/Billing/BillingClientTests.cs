using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using Xunit;

namespace nexthire_api.Tests.Billing;

public class BillingClientTests
{
    private static readonly Guid Org = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly BillingCallContext Ctx = new(Org, "nexthire", "corr-1");

    private static (NexaBillingClient Client, ScriptedHandler Handler) Build(int maxRetries = 2)
    {
        var handler = new ScriptedHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://nexa.test/") };
        var options = new StaticOptions<BillingClientOptions>(new BillingClientOptions
        {
            BaseUrl = "http://nexa.test/", ServiceKey = "svc-secret", Product = "nexthire", MaxRetries = maxRetries, TimeoutSeconds = 2,
        });
        var client = new NexaBillingClient(http, options, NullLogger<NexaBillingClient>.Instance) { Delay = (_, _) => Task.CompletedTask };
        return (client, handler);
    }

    private const string EntitlementsJson = """
    {"organizationId":"11111111-2222-3333-4444-555555555555","product":"nexthire","subscriptionStatus":"active",
     "plan":{"key":"nexthire_starter","name":"Starter","interval":"month"},
     "access":{"level":"full","reason":"active","graceEndsAt":null},
     "currentPeriod":{"start":"2026-12-01T00:00:00Z","end":"2027-01-01T00:00:00Z"},
     "features":{
       "jobs.active.max":{"type":"capacity","enabled":true,"limit":10,"unlimited":false,"used":4,"reserved":null,"remaining":6,"unit":"jobs","resetPeriod":null,"rollout":"available","source":"plan","customerVisible":true},
       "ai.agents.enabled":{"type":"boolean","enabled":false,"limit":null,"unlimited":false,"used":null,"reserved":null,"remaining":null,"unit":null,"resetPeriod":null,"rollout":"available","source":"plan","customerVisible":true},
       "internal.cost.budget":{"type":"consumption","enabled":true,"limit":5,"unlimited":false,"used":1,"reserved":0,"remaining":4,"unit":"usd","resetPeriod":"month","rollout":"available","source":"plan","customerVisible":false}
     },"resolvedAt":"2026-12-05T10:00:00Z"}
    """;

    [Fact]
    public async Task Entitlements_are_scoped_and_parsed()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.OK, EntitlementsJson);

        var s = await client.GetEntitlementsAsync(Ctx, fresh: false);

        var req = handler.Requests.Single();
        req.RequestUri!.AbsolutePath.Should().Be($"/v1/internal/billing/orgs/{Org:D}/products/nexthire/entitlements");
        req.Headers.GetValues(NexaBillingClient.ServiceKeyHeader).Single().Should().Be("svc-secret");
        req.Headers.GetValues(NexaBillingClient.CorrelationHeader).Single().Should().Be("corr-1");
        s.Access.IsFull.Should().BeTrue();
        s.Plan!.Key.Should().Be("nexthire_starter");
        s.Get("JOBS.ACTIVE.MAX")!.Limit.Should().Be(10);
        s.Get("ai.agents.enabled")!.Enabled.Should().BeFalse();
        s.Get("internal.cost.budget")!.CustomerVisible.Should().BeFalse();
    }

    [Fact]
    public async Task Check_sends_current_and_requested()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.OK, """{"allowed":false,"reason":"limit_exceeded","featureKey":"jobs.active.max","limit":10,"current":10,"requested":1,"remaining":0}""");

        var d = await client.CheckAsync(Ctx, "jobs.active.max", 1, 10);

        handler.Requests.Single().RequestUri!.PathAndQuery.Should().EndWith("/entitlements/jobs.active.max/check?quantity=1&current=10");
        d.Allowed.Should().BeFalse();
        d.Reason.Should().Be("limit_exceeded");
        d.Current.Should().Be(10);
    }

    [Fact]
    public async Task Reads_are_retried_on_transient_failures()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.ServiceUnavailable).ThenThrow(new HttpRequestException("reset")).Then(HttpStatusCode.OK, EntitlementsJson);

        var s = await client.GetEntitlementsAsync(Ctx, fresh: true);

        s.Product.Should().Be("nexthire");
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task Caller_errors_are_not_retried()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.Forbidden, """{"error":{"code":"product_not_allowed","message":"no"}}""");

        var act = () => client.GetEntitlementsAsync(Ctx, false);

        var ex = (await act.Should().ThrowAsync<BillingServiceException>()).Which;
        ex.StatusCode.Should().Be(403);
        ex.ErrorCode.Should().Be("product_not_allowed");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Unkeyed_mutations_are_never_retried()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.BadGateway);

        var act = () => client.CommitAsync(Ctx, Guid.NewGuid(), 5);

        await act.Should().ThrowAsync<BillingServiceException>();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Keyed_mutations_retry_with_the_same_idempotency_key()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.ServiceUnavailable)
            .Then(HttpStatusCode.OK, """{"reservation":{"id":"aaaaaaaa-0000-0000-0000-000000000001","feature":"nexthire.ai.tokens.monthly","quantity":100,"status":"reserved"},"replayed":true}""");

        var r = await client.ReserveAsync(Ctx, "ai.tokens.monthly", 100, 300, "run-42:reserve");

        r.Success.Should().BeTrue();
        r.Replayed.Should().BeTrue();
        handler.Requests.Should().HaveCount(2);
        handler.Requests.Select(q => q.Headers.GetValues(NexaBillingClient.IdempotencyHeader).Single()).Distinct().Should().Equal("run-42:reserve");
    }

    [Fact]
    public async Task Mutations_without_an_idempotency_key_are_rejected_locally()
    {
        var (client, handler) = Build();
        var act = () => client.RecordUsageAsync(Ctx, "messaging.email.monthly", 1, "test", null, "");
        await act.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Reservation_denial_is_a_result_not_a_retry()
    {
        var (client, handler) = Build();
        handler.Then(HttpStatusCode.PaymentRequired, """{"error":{"code":"limit_exceeded","message":"The request exceeds the available allowance.","details":{}}}""");

        var r = await client.ReserveAsync(Ctx, "messaging.email.monthly", 10, null, "k1");

        r.Success.Should().BeFalse();
        r.Reason.Should().Be("limit_exceeded");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Unconfigured_client_fails_without_calling()
    {
        var handler = new ScriptedHandler();
        var client = new NexaBillingClient(new HttpClient(handler) { BaseAddress = new Uri("http://x/") },
            new StaticOptions<BillingClientOptions>(new BillingClientOptions()), NullLogger<NexaBillingClient>.Instance);
        var act = () => client.GetEntitlementsAsync(Ctx, false);
        (await act.Should().ThrowAsync<BillingServiceException>()).Which.ErrorCode.Should().Be("not_configured");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Context_requires_an_organization()
    {
        var act = () => new BillingCallContext(Guid.Empty, "nexthire", "c").Validate();
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Cache_is_isolated_per_org_and_product_and_protects_against_stampedes()
    {
        var cache = new MemoryBillingCache(new MemoryCache(new MemoryCacheOptions()),
            new StaticOptions<BillingClientOptions>(new BillingClientOptions { CacheSeconds = 60 }));
        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        var loads = 0;
        Func<Guid, Func<CancellationToken, Task<EntitlementsSnapshot>>> loader = org => async _ =>
        {
            Interlocked.Increment(ref loads);
            await Task.Delay(50);
            return Snapshots.Of(org);
        };

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => cache.GetOrLoadAsync(orgA, "nexthire", loader(orgA), default)));
        loads.Should().Be(1);
        concurrent.Should().OnlyContain(s => s.OrganizationId == orgA);

        (await cache.GetOrLoadAsync(orgB, "nexthire", loader(orgB), default)).OrganizationId.Should().Be(orgB);
        await cache.GetOrLoadAsync(orgA, "leadsphere", loader(orgA), default);
        loads.Should().Be(3);

        cache.Invalidate(orgA, "nexthire");
        await cache.GetOrLoadAsync(orgA, "nexthire", loader(orgA), default);
        loads.Should().Be(4);
    }

    [Fact]
    public async Task Cache_rejects_a_snapshot_of_another_tenant()
    {
        var cache = new MemoryBillingCache(new MemoryCache(new MemoryCacheOptions()), new StaticOptions<BillingClientOptions>(new BillingClientOptions()));
        var act = () => cache.GetOrLoadAsync(Guid.NewGuid(), "nexthire", _ => Task.FromResult(Snapshots.Of(Guid.NewGuid())), default);
        (await act.Should().ThrowAsync<BillingServiceException>()).Which.ErrorCode.Should().Be("tenant_mismatch");
    }

    [Theory]
    [InlineData("no_access", "capacity", "jobs.active.max", "no_subscription", BillingErrorCodes.SubscriptionRequired)]
    [InlineData("no_access", "capacity", "jobs.active.max", "awaiting_payment", BillingErrorCodes.SubscriptionInactive)]
    [InlineData("access_suspended", "boolean", "ai.agents.enabled", null, BillingErrorCodes.SubscriptionSuspended)]
    [InlineData("access_restricted", "capacity", "jobs.active.max", null, BillingErrorCodes.SubscriptionInactive)]
    [InlineData("feature_not_included", "boolean", "ai.agents.enabled", null, BillingErrorCodes.FeatureNotIncluded)]
    [InlineData("feature_disabled", "boolean", "ai.agents.enabled", null, BillingErrorCodes.FeatureUnavailable)]
    [InlineData("unknown_feature", "boolean", "x.y", null, BillingErrorCodes.FeatureUnavailable)]
    [InlineData("limit_exceeded", "capacity", "jobs.active.max", null, BillingErrorCodes.CapacityExceeded)]
    [InlineData("limit_exceeded", "consumption", "messaging.email.monthly", null, BillingErrorCodes.UsageLimitExceeded)]
    [InlineData("limit_exceeded", "consumption", "ai.tokens.monthly", null, BillingErrorCodes.AiTokensExhausted)]
    [InlineData("ai_budget_exceeded", "consumption", "ai.tokens.monthly", null, BillingErrorCodes.AiTokensExhausted)]
    [InlineData("something_new", "capacity", "jobs.active.max", null, BillingErrorCodes.FeatureUnavailable)]
    public void Nexa_reasons_map_to_standard_codes(string reason, string type, string key, string? access, string expected) =>
        BillingErrorCodes.FromDecision(reason, type, key, access).Should().Be(expected);

    [Fact]
    public void Error_response_contains_only_customer_safe_fields()
    {
        var denial = new BillingDenial(BillingErrorCodes.CapacityExceeded, "limit", "nexthire", "jobs.active.max", 10, 10, 1, 0, true, "corr-9", "limit_exceeded");
        var result = BillingDeniedExceptionFilter.ToResult(denial);
        result.StatusCode.Should().Be(402);
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        json.Should().Contain("\"code\":\"BILLING_CAPACITY_EXCEEDED\"").And.Contain("\"correlationId\":\"corr-9\"").And.Contain("\"upgradeEligible\":true");
        json.Should().NotContain("limit_exceeded", "internal Nexa reasons are not exposed");
    }
}
