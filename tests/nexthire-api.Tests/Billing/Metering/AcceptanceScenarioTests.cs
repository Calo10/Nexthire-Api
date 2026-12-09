using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using nexthire_api.Services;
using OpenAI.Chat;
using Xunit;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>
/// Phase 4 acceptance scenarios A, B and E (mocked ledger and provider). C, D and F are covered by
/// AiMeteringTests.Purchased_credits_cover_usage_beyond_the_included_allowance, UnitMeteringTests.Email_allowance_exhausted_blocks_before_submission
/// and UnitMeteringTests.Confirmation_outage_is_retried_by_the_reconciler_without_double_counting (+ the real-chain MeteringIntegrationTests).
/// </summary>
public class AcceptanceScenarioTests
{
    private const string Ai = NextHireBillingFeatures.AiTokensMonthly;
    private const string Email = NextHireBillingFeatures.EmailMonthly;
    private const string Executions = NextHireBillingFeatures.AutomationExecutionsMonthly;

    private static EmailService EmailServiceFor(MeteringFixture f, ScriptedHandler messenger) => new(new HttpClient(messenger),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MessengerFunction:Url"] = "https://messenger.test/api/messages/email",
            ["MessengerFunction:Code"] = "code",
            ["MessengerFunction:TenantId"] = "nexthire",
        }).Build(), NullLogger<EmailService>.Instance, f.Meter());

    private static Task<ChatCompletion> AgentCall(MeteringFixture f, string agent) =>
        f.Ai().CompleteAsync(new AiCall(f.Org, "agent.chat", agent), [new UserChatMessage("hola")], new ChatCompletionOptions { MaxOutputTokenCount = 100 });

    [Fact]
    public async Task A_exhausted_ai_allowance_blocks_paid_ai_only_other_metered_operations_continue()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Ai] = 50;

        await f.Invoking(x => x.Chat()).Should().ThrowAsync<BillingDeniedException>();
        var messenger = new ScriptedHandler().Then(HttpStatusCode.Accepted, "{\"messageId\":\"m\",\"status\":\"queued\"}");
        await EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "hr.report_schedule", "a@example.invalid", "s", "t", "h");

        f.Provider.Calls.Should().Be(0);
        messenger.Requests.Should().HaveCount(1, "AI exhaustion does not restrict other allowances (ATS operations are not metered at all)");
        f.Nexa.ReservedOf(Email).Should().Be(1);
    }

    [Fact]
    public async Task B_all_agents_consume_one_org_token_pool_and_are_blocked_together_when_it_is_exhausted()
    {
        var f = new MeteringFixture();
        foreach (var agent in new[] { "aria", "vera", "kai", "lena", "mira" }) await AgentCall(f, agent);

        var perCall = f.Nexa.UsedOf(Ai) / 5;
        perCall.Should().BeGreaterThan(0);
        f.Store.Records.Values.Select(r => r.AgentId).Distinct().Should().HaveCount(5, "usage stays attributable per agent");

        f.Nexa.Limits[Ai] = f.Nexa.UsedOf(Ai) + 10; // the shared pool is now (almost) exhausted
        foreach (var agent in new[] { "aria", "kai" })
            (await f.Invoking(x => AgentCall(x, agent)).Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.AiTokensExhausted);
        f.Provider.Calls.Should().Be(5);
    }

    [Fact]
    public async Task E_workflow_with_ai_and_messaging_accounts_each_metric_once_even_when_retried()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Executions] = 10;
        var executionId = Guid.NewGuid();
        var messenger = new ScriptedHandler()
            .Then(HttpStatusCode.Accepted, "{\"messageId\":\"m\",\"status\":\"queued\"}")
            .Then(HttpStatusCode.Accepted, "{\"messageId\":\"m\",\"status\":\"queued\",\"duplicate\":true}");

        async Task RunWorkflowOnce()
        {
            await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, executionId, "trigger", () => Task.FromResult(true), default);
            await f.Ai().CompleteAsync(new AiCall(f.Org, $"workflow.run_ai:{executionId:N}"), [new UserChatMessage("resume")], new ChatCompletionOptions { MaxOutputTokenCount = 50 });
            await EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "workflow.send_email", "c@example.invalid", "s", "t", "h");
        }

        await RunWorkflowOnce();
        f.Outcomes.Outcome = "accepted";
        foreach (var r in f.Store.Records.Values) r.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);

        f.Nexa.UsedOf(Executions).Should().Be(1);
        f.Nexa.UsedOf(Email).Should().Be(1);
        var aiUsed = f.Nexa.UsedOf(Ai);
        aiUsed.Should().BeGreaterThan(0);
        f.Store.Records.Values.Select(r => r.Kind).Should().BeEquivalentTo([MeterKinds.WorkflowExecution, MeterKinds.Ai, MeterKinds.Email]);

        // A retry of the same execution id consumes no execution unit (AI and messages inside it are new provider work, metered as such).
        var created = await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, executionId, "trigger", () => Task.FromResult(false), default);
        created.Should().BeFalse();
        f.Nexa.UsedOf(Executions).Should().Be(1);
    }
}
