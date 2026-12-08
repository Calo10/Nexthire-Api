using System.Data;
using System.Data.SqlClient;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using nexthire_api.Data;
using OpenAI.Chat;
using Xunit;
using Xunit.Abstractions;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>
/// Real-chain metering checks against a running Nexa-Api (dev). Opt-in (NEXA_BILLING_IT_* as in NexaBillingIntegrationTests).
/// Optional: NEXTHIRE_IT_DB → durable records in the real nh_billing_usage table (NextHire dev DB);
/// NEXTHIRE_IT_AOAI_KEY + NEXTHIRE_IT_AOAI_RESOURCE → one bounded real Azure OpenAI call (tiny prompt, 16 output tokens).
/// Without them the store is in-memory and the provider is a mock (reported in the output). Never point it at production.
/// </summary>
public class MeteringIntegrationTests
{
    private readonly ITestOutputHelper _out;
    private static readonly string? BaseUrl = Environment.GetEnvironmentVariable("NEXA_BILLING_IT_BASEURL");
    private static readonly string? Key = Environment.GetEnvironmentVariable("NEXA_BILLING_IT_KEY");
    private static readonly Guid Org = Guid.TryParse(Environment.GetEnvironmentVariable("NEXA_BILLING_IT_ORG"), out var g) ? g : Guid.Empty;
    private static readonly Guid OrgNoSub = Guid.TryParse(Environment.GetEnvironmentVariable("NEXA_BILLING_IT_ORG_NOSUB"), out var h) ? h : Guid.Empty;
    private static readonly string? Db = Environment.GetEnvironmentVariable("NEXTHIRE_IT_DB");
    private static readonly string? AoaiKey = Environment.GetEnvironmentVariable("NEXTHIRE_IT_AOAI_KEY");
    private static readonly string? AoaiResource = Environment.GetEnvironmentVariable("NEXTHIRE_IT_AOAI_RESOURCE");

    public MeteringIntegrationTests(ITestOutputHelper output) => _out = output;

    private bool Configured()
    {
        var ok = !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Key) && Org != Guid.Empty && OrgNoSub != Guid.Empty;
        if (!ok) _out.WriteLine("Integration not configured (NEXA_BILLING_IT_*): skipped.");
        return ok;
    }

    private sealed class Factory(string cs) : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => new SqlConnection(cs);
    }

    private sealed record Chain(MeteredChatClient Ai, ConsumptionMeter Meter, IMeteringStore Store, NexaBillingClient Client, MeteringOptions Options);

    private async Task<Chain> BuildAsync()
    {
        var options = new StaticOptions<BillingClientOptions>(new BillingClientOptions { BaseUrl = BaseUrl!, ServiceKey = Key!, Product = "nexthire" });
        var client = new NexaBillingClient(new HttpClient { BaseAddress = new Uri(BaseUrl!.TrimEnd('/') + "/") }, options, NullLogger<NexaBillingClient>.Instance);
        var context = new BillingContextFactory(options);
        IMeteringStore store = string.IsNullOrWhiteSpace(Db) ? new InMemoryMeteringStore() : new SqlMeteringStore(new Factory(Db));
        await store.EnsureSchemaAsync();
        _out.WriteLine($"store={(store is SqlMeteringStore ? "SQL nh_billing_usage (real)" : "in-memory (mock)")}");

        IChatInvoker invoker;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:ApiKey"] = AoaiKey, ["AzureOpenAI:ChatResource"] = AoaiResource, ["AzureOpenAI:ChatDeployment"] = "whatsapp-bot",
        }).Build();
        if (!string.IsNullOrWhiteSpace(AoaiKey) && !string.IsNullOrWhiteSpace(AoaiResource))
        {
            invoker = new AzureOpenAiChatInvoker(config);
            _out.WriteLine("provider=Azure OpenAI whatsapp-bot (real, bounded)");
        }
        else
        {
            invoker = new FakeChatInvoker { Respond = _ => FakeChatInvoker.Completion("ok", 40, 5) };
            _out.WriteLine("provider=mock");
        }

        var enforcement = new StaticOptions<BillingEnforcementOptions>(new BillingEnforcementOptions { Mode = BillingEnforcementMode.Enforced });
        var metering = new MeteringOptions { Deployments = new(StringComparer.OrdinalIgnoreCase) { ["whatsapp-bot"] = "gpt-4o-mini" } };
        var ai = new MeteredChatClient(config, store, client, context, new AllowAllGuard(), enforcement, new StaticOptions<MeteringOptions>(metering), invoker,
            NullLogger<MeteredChatClient>.Instance);
        var meter = new ConsumptionMeter(store, client, context, enforcement, new StaticOptions<MeteringOptions>(metering), NullLogger<ConsumptionMeter>.Instance);
        return new Chain(ai, meter, store, client, metering);
    }

    private static async Task<FeatureEntitlement?> FeatureAsync(NexaBillingClient client, Guid org, string key) =>
        (await client.GetEntitlementsAsync(new BillingCallContext(org, "nexthire", "it-metering"), fresh: true)).Get(key);

    [Fact]
    public async Task Ai_call_is_reserved_priced_confirmed_and_visible_in_nexa()
    {
        if (!Configured()) return;
        var c = await BuildAsync();
        var before = (await FeatureAsync(c.Client, Org, NextHireBillingFeatures.AiTokensMonthly))?.Used ?? 0;

        var completion = await c.Ai.CompleteAsync(new AiCall(Org, "it.metering.chat", "it-agent"),
            [new SystemChatMessage("Answer with one word."), new UserChatMessage("Say OK.")], new ChatCompletionOptions { MaxOutputTokenCount = 16 });

        var records = await c.Store.ListAsync(Org, null, 20);
        var r = records.OrderByDescending(x => x.CreatedAt).First(x => x.Operation == "it.metering.chat");
        _out.WriteLine($"status={r.Status} in={r.InputTokens} out={r.OutputTokens} cached={r.CachedInputTokens} billable={r.BillableTokens} cost={r.EstimatedCost} reservation={r.ReservationId}");
        r.Status.Should().Be(MeterStatuses.Confirmed);
        r.ReservationId.Should().NotBeNull();
        r.BillableTokens.Should().Be(r.InputTokens + r.OutputTokens, "weights are 1 and cached tokens are counted once");
        r.EstimatedCost.Should().BeGreaterThan(0, "Nexa priced it from ai_model_pricing");
        var after = (await FeatureAsync(c.Client, Org, NextHireBillingFeatures.AiTokensMonthly))?.Used ?? 0;
        (after - before).Should().Be(r.BillableTokens!.Value);
        completion.Content.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Missing_pricing_blocks_before_the_provider_in_enforced_mode()
    {
        if (!Configured()) return;
        var c = await BuildAsync();
        c.Options.Deployments["whatsapp-bot"] = "it-model-without-pricing";

        var act = () => c.Ai.CompleteAsync(new AiCall(Org, "it.metering.no_price"), [new UserChatMessage("x")], new ChatCompletionOptions { MaxOutputTokenCount = 8 });

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.FeatureUnavailable);
    }

    [Fact]
    public async Task Org_without_subscription_cannot_use_paid_ai()
    {
        if (!Configured()) return;
        var c = await BuildAsync();

        var act = () => c.Ai.CompleteAsync(new AiCall(OrgNoSub, "it.metering.nosub"), [new UserChatMessage("x")], new ChatCompletionOptions { MaxOutputTokenCount = 8 });

        var denial = (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial;
        _out.WriteLine($"code={denial.Code} reason={denial.NexaReason}");
        denial.Code.Should().Be(BillingErrorCodes.SubscriptionRequired);
    }

    [Fact]
    public async Task Email_unit_is_reserved_and_confirmed_once_in_nexa()
    {
        if (!Configured()) return;
        var c = await BuildAsync();
        var before = (await FeatureAsync(c.Client, Org, NextHireBillingFeatures.EmailMonthly))?.Used ?? 0;
        var key = $"it-{Guid.NewGuid():N}";

        var ticket = await c.Meter.ReserveAsync(Org, MeterKinds.Email, NextHireBillingFeatures.EmailMonthly, "it.metering.email", 2, key, "it-tenant");
        await c.Meter.ConfirmAsync(ticket);
        var replay = await c.Meter.ReserveAsync(Org, MeterKinds.Email, NextHireBillingFeatures.EmailMonthly, "it.metering.email", 2, key, "it-tenant");

        replay.AlreadyProcessed.Should().BeTrue();
        var after = (await FeatureAsync(c.Client, Org, NextHireBillingFeatures.EmailMonthly))?.Used ?? 0;
        (after - before).Should().Be(2, "two recipients, counted once despite the duplicate delivery");
    }

    [Fact]
    public async Task Workflow_executions_not_included_in_the_plan_are_blocked()
    {
        if (!Configured()) return;
        var c = await BuildAsync();
        var limit = (await FeatureAsync(c.Client, Org, NextHireBillingFeatures.AutomationExecutionsMonthly))?.Limit;
        _out.WriteLine($"automation.executions.monthly limit={limit}");
        if (limit is not 0) { _out.WriteLine("Test org plan includes executions: skipped."); return; }

        var act = () => WorkflowExecutionMetering.StartAsync(c.Meter, Org, Guid.NewGuid(), "it", () => Task.FromResult(true), default);

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.UsageLimitExceeded);
    }
}
