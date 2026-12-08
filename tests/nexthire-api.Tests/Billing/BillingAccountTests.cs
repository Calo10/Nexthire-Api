using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Account;
using nexthire_api.Controllers;
using Xunit;

namespace nexthire_api.Tests.Billing;

public class BillingAccountTests
{
    private sealed record Sent(HttpMethod Method, string Path, object? Body, string? Key);

    private sealed class FakeNexa : INexaCustomerBilling
    {
        public string Permission = "granted";
        public readonly List<Sent> Calls = new();
        public Func<string, NexaCallResult> Respond = _ => new NexaCallResult(200, JsonDocument.Parse("{}").RootElement);
        public Guid? LastOrg;

        public Task<NexaCallResult> SendAsync(Guid orgId, Guid nexaUserId, HttpMethod method, string path, object? body = null, string? idempotencyKey = null,
            CancellationToken ct = default)
        {
            LastOrg = orgId;
            Calls.Add(new Sent(method, path, body, idempotencyKey));
            return Task.FromResult(Respond(path));
        }

        public Task<BillingPermission> GetPermissionAsync(Guid orgId, Guid nexaUserId, CancellationToken ct = default) =>
            Task.FromResult(new BillingPermission(Permission));
    }

    private sealed class NoBreakdown : IAiUsageBreakdown
    {
        public Task<IReadOnlyList<AiUsageByOperation>> ByAgentAndOperationAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AiUsageByOperation>>(new[] { new AiUsageByOperation("agent-1", "nexthire.ai.screening", 3, 1200) });
    }

    private static readonly Guid Org = Guid.NewGuid();

    private static (BillingAccountController C, FakeNexa Nexa) Build(string permission = "granted",
        BillingEnforcementMode mode = BillingEnforcementMode.ObserveOnly)
    {
        var nexa = new FakeNexa { Permission = permission };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:BaseUrl"] = "https://app.nexthire.test/" }).Build();
        var c = new BillingAccountController(nexa, new NoBreakdown(), new FixedContext(),
            new StaticOptions<BillingEnforcementOptions>(new BillingEnforcementOptions { Mode = mode }), config);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("org_id", Org.ToString()), new Claim("nexa_user_id", Guid.NewGuid().ToString())], "test"));
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return (c, nexa);
    }

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static NexaCallResult Body(string json) => new(200, JsonDocument.Parse(json).RootElement.Clone());

    [Theory]
    [InlineData("denied", BillingAccountErrors.AdminRequired)]
    [InlineData("reauth_required", BillingAccountErrors.ReauthRequired)]
    [InlineData("unavailable", BillingErrorCodes.ServiceUnavailable)]
    public async Task Financial_operations_are_refused_without_billing_admin_and_nothing_reaches_Nexa(string permission, string code)
    {
        var (c, nexa) = Build(permission);
        var ops = new Func<Task>[]
        {
            () => c.SubscriptionCheckout(new PlanSelectionRequest("nexthire_starter", "month"), default),
            () => c.AddonCheckout(new AddonCheckoutBody("ai_boost_s", 1), default),
            () => c.PreviewChange(new PlanSelectionRequest("nexthire_business", "year"), default),
            () => c.Change(new PlanSelectionRequest("nexthire_business", "year"), "key-12345678", default),
            () => c.CancelPendingChange(default),
            () => c.Cancel(default),
            () => c.Reactivate(default),
            () => c.SetAddon("extra_seats", new AddonQuantityBody(2), "key-12345678", default),
            () => c.Portal(default),
            () => c.Invoices(null, 1, 10, default),
            () => c.Agreement(default),
            () => c.PreviewAddon("extra_seats", new AddonQuantityBody(1), default),
        };
        foreach (var op in ops)
            (await op.Should().ThrowAsync<BillingAccountException>()).Which.Code.Should().Be(code);
        nexa.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Account_reports_permission_mode_and_missing_subscription_without_failing()
    {
        var (c, nexa) = Build("denied", BillingEnforcementMode.Disabled);
        nexa.Respond = _ => throw new BillingAccountException(404, BillingAccountErrors.NotFound, "not_found", "No subscription for this product.");
        var json = Json(await c.Account(default));
        json.GetProperty("canManageBilling").GetBoolean().Should().BeFalse();
        json.GetProperty("permission").GetString().Should().Be("denied");
        json.GetProperty("enforcement").GetString().Should().Be("Disabled");
        json.GetProperty("subscription").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("subscriptionState").GetString().Should().Be("ok");
        nexa.LastOrg.Should().Be(Org);
    }

    [Fact]
    public async Task Account_distinguishes_an_outage_from_no_subscription()
    {
        var (c, nexa) = Build();
        nexa.Respond = _ => throw NexaCustomerBilling.Unavailable();
        var json = Json(await c.Account(default));
        json.GetProperty("subscriptionState").GetString().Should().Be("unavailable");
    }

    [Fact]
    public async Task Checkout_return_urls_are_fixed_server_side_and_only_https_provider_urls_are_returned()
    {
        var (c, nexa) = Build();
        nexa.Respond = _ => Body("""{"checkoutId":"c1","url":"https://checkout.stripe.com/c/pay/cs_test_1"}""");
        var json = Json(await c.SubscriptionCheckout(new PlanSelectionRequest("nexthire_starter", "YEAR"), default));
        json.GetProperty("url").GetString().Should().StartWith("https://checkout.stripe.com/");
        var body = JsonSerializer.SerializeToElement(nexa.Calls.Single().Body);
        body.GetProperty("successUrl").GetString().Should().Be("https://app.nexthire.test/app/settings/billing/return?flow=subscription&result=success");
        body.GetProperty("cancelUrl").GetString().Should().Be("https://app.nexthire.test/app/settings/billing/return?flow=subscription&result=canceled");
        body.GetProperty("interval").GetString().Should().Be("year");
        nexa.Calls.Single().Path.Should().Be("products/nexthire/checkout/subscription");

        nexa.Respond = _ => Body("""{"url":"javascript:alert(1)"}""");
        (await FluentActions.Awaiting(() => c.Portal(default)).Should().ThrowAsync<BillingAccountException>())
            .Which.Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
    }

    [Theory]
    [InlineData(null, "month")]
    [InlineData("nexthire_starter", "week")]
    [InlineData("", "year")]
    public async Task Invalid_plan_selections_are_rejected_before_Nexa(string? plan, string interval)
    {
        var (c, nexa) = Build();
        (await FluentActions.Awaiting(() => c.PreviewChange(new PlanSelectionRequest(plan, interval), default)).Should().ThrowAsync<BillingAccountException>())
            .Which.Code.Should().Be(BillingAccountErrors.InvalidRequest);
        nexa.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    public async Task Plan_changes_require_an_idempotency_key(string? key)
    {
        var (c, nexa) = Build();
        (await FluentActions.Awaiting(() => c.Change(new PlanSelectionRequest("nexthire_business", "month"), key, default)).Should()
            .ThrowAsync<BillingAccountException>()).Which.Reason.Should().Be("idempotency_key_required");
        nexa.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Plan_change_forwards_the_idempotency_key()
    {
        var (c, nexa) = Build();
        nexa.Respond = _ => Body("""{"kind":"downgrade","status":"scheduled"}""");
        await c.Change(new PlanSelectionRequest("nexthire_starter", "month"), "chg-0001-abcdef", default);
        nexa.Calls.Single().Key.Should().Be("chg-0001-abcdef");
    }

    [Fact]
    public async Task Invoices_are_filtered_by_product_and_status_and_unpaid_is_never_collected()
    {
        var (c, nexa) = Build();
        nexa.Respond = _ => Body("""
            [{"id":"1","product":"nexthire","number":"A-1","status":"paid","currency":"usd","amountDueMinor":14900,"amountPaidMinor":14900},
             {"id":"2","product":"nexthire","number":"A-2","status":"open","currency":"usd","amountDueMinor":39900,"amountPaidMinor":0},
             {"id":"3","product":"leadsphere","number":"L-1","status":"open","currency":"usd","amountDueMinor":5000,"amountPaidMinor":0},
             {"id":"4","product":"nexthire","number":"A-3","status":"void","currency":"usd","amountDueMinor":1000,"amountPaidMinor":0}]
            """);
        var all = Json(await c.Invoices(null, 1, 10, default));
        all.GetProperty("total").GetInt32().Should().Be(3);
        var items = all.GetProperty("items").EnumerateArray().ToList();
        items.Single(i => i.GetProperty("number").GetString() == "A-2").GetProperty("outstandingMinor").GetInt64().Should().Be(39900);
        items.Single(i => i.GetProperty("number").GetString() == "A-2").GetProperty("amountPaidMinor").GetInt64().Should().Be(0);
        items.Single(i => i.GetProperty("number").GetString() == "A-3").GetProperty("outstandingMinor").GetInt64().Should().Be(0);

        var open = Json(await c.Invoices("open", 1, 10, default));
        open.GetProperty("total").GetInt32().Should().Be(1);
        var paged = Json(await c.Invoices(null, 2, 2, default));
        paged.GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Ai_credits_expose_tokens_and_the_support_flag_but_never_costs()
    {
        var (c, nexa) = Build();
        nexa.Respond = path => path switch
        {
            "products/nexthire/ai/usage" => Body("""{"period":{"start":"2026-12-01T00:00:00Z","end":"2027-01-01T00:00:00Z"},"tokens":{"limit":1000000,"unlimited":false,"used":400,"reserved":0,"remaining":999600},"budgetBlocked":true}"""),
            "products/nexthire/usage" => Body("""{"credits":{"aiTokens":{"available":5000000,"reserved":0,"nextExpiry":"2027-12-01T00:00:00Z"}}}"""),
            _ => Body("""[{"id":"g1","creditType":"ai_tokens","source":"addon","originalAmount":5000000,"remainingAmount":5000000},{"id":"g2","creditType":"other","source":"x"}]"""),
        };
        var json = Json(await c.AiCredits(default));
        json.GetProperty("budgetBlocked").GetBoolean().Should().BeTrue();
        json.GetProperty("grants").GetArrayLength().Should().Be(1);
        json.GetProperty("purchased").GetProperty("available").GetInt64().Should().Be(5000000);
        json.GetProperty("byAgentAndOperation")[0].GetProperty("tokens").GetInt64().Should().Be(1200);
        json.GetRawText().Should().NotContainAny("cost", "Cost", "budgetUsd", "multiplier");
    }

    [Fact]
    public void Nexa_errors_map_to_billing_codes_and_outages_are_not_restrictions()
    {
        JsonElement Err(string code) => JsonDocument.Parse("{\"error\":{\"code\":\"" + code + "\",\"message\":\"m\"}}").RootElement;
        NexaCustomerBilling.Map(403, Err("billing_role_required")).Code.Should().Be(BillingAccountErrors.AdminRequired);
        NexaCustomerBilling.Map(401, null).Code.Should().Be(BillingAccountErrors.ReauthRequired);
        NexaCustomerBilling.Map(401, null).Status.Should().Be(403, "a 401 would sign the user out of NextHire");
        NexaCustomerBilling.Map(402, Err("subscription_required")).Code.Should().Be(BillingErrorCodes.SubscriptionRequired);
        NexaCustomerBilling.Map(409, Err("same_plan")).Reason.Should().Be("same_plan");
        NexaCustomerBilling.Map(500, null).Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
        NexaCustomerBilling.Map(502, null).Status.Should().Be(503);
    }

    [Fact]
    public void Token_organization_is_read_for_tenant_isolation()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var org = Guid.NewGuid();
        NexaCustomerBilling.TokenOrgId($"{B64("{\"alg\":\"HS256\"}")}.{B64($"{{\"org_id\":\"{org}\",\"sub\":\"x\"}}")}.sig").Should().Be(org);
        NexaCustomerBilling.TokenOrgId($"{B64("{}")}.{B64("{\"sub\":\"x\"}")}.sig").Should().BeNull();
        NexaCustomerBilling.TokenOrgId("garbage").Should().BeNull();
    }
}
