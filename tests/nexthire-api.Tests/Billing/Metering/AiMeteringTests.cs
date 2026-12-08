using FluentAssertions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using OpenAI.Chat;
using Xunit;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>AI token metering through the single gateway (mocked provider and in-memory Nexa).</summary>
public class AiMeteringTests
{
    private const string Ai = NextHireBillingFeatures.AiTokensMonthly;

    [Fact]
    public async Task Reserve_invoke_confirm_actual_and_release_unused()
    {
        var f = new MeteringFixture();
        f.Provider.Respond = _ => FakeChatInvoker.Completion("hi", input: 120, output: 30);

        await f.Chat(maxOutput: 400);

        f.Provider.Calls.Should().Be(1);
        f.Provider.Options.Single().MaxOutputTokenCount.Should().Be(400, "the provider cap equals the reserved output estimate");
        var r = f.Store.Single();
        r.Status.Should().Be(MeterStatuses.Confirmed);
        r.EstimatedOutputTokens.Should().Be(400);
        (r.InputTokens, r.OutputTokens).Should().Be((120, 30));
        r.Model.Should().Be("gpt-4o-mini");
        r.Deployment.Should().Be("whatsapp-bot");
        r.AgentId.Should().Be("agent-1");
        f.Nexa.UsedOf(Ai).Should().Be(150, "actual provider usage is billed, not the estimate");
        f.Nexa.ReservedOf(Ai).Should().Be(0, "the unused part of the reservation is released");
    }

    [Fact]
    public async Task Cached_tokens_are_reported_inside_input_and_not_counted_twice()
    {
        var f = new MeteringFixture();
        f.Provider.Respond = _ => FakeChatInvoker.Completion("hi", input: 1000, output: 50, cached: 800);

        await f.Chat();

        var report = f.Nexa.AiReports.Single();
        (report.InputTokens, report.CachedInputTokens).Should().Be((1000, 800));
        f.Nexa.UsedOf(Ai).Should().Be(1050);
    }

    [Fact]
    public async Task Reasoning_tokens_are_informational_and_not_added_to_output_again()
    {
        var f = new MeteringFixture();
        f.Provider.Respond = _ => FakeChatInvoker.Completion("hi", input: 100, output: 300, reasoning: 250);

        await f.Chat();

        var report = f.Nexa.AiReports.Single();
        (report.OutputTokens, report.ReasoningTokens).Should().Be((300, 250));
        f.Nexa.UsedOf(Ai).Should().Be(400);
    }

    [Fact]
    public async Task Missing_pricing_blocks_the_paid_call_in_enforced_mode()
    {
        var f = new MeteringFixture();
        f.Options.Deployments["whatsapp-bot"] = "model-without-price";

        var act = () => f.Chat();

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.FeatureUnavailable);
        f.Provider.Calls.Should().Be(0);
        f.Store.Single().Status.Should().Be(MeterStatuses.Blocked);
        f.Store.Single().LastError.Should().Be(ReservationReasons.ModelPricingMissing);
    }

    [Fact]
    public async Task Exhausted_allowance_without_credits_blocks_before_the_provider_is_called()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Ai] = 100;

        var act = () => f.Chat();

        var denial = (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial;
        denial.Code.Should().Be(BillingErrorCodes.AiTokensExhausted);
        denial.UpgradeEligible.Should().BeTrue();
        f.Provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Exhausted_internal_budget_blocks_with_the_customer_safe_code_only()
    {
        var f = new MeteringFixture { };
        f.Nexa.AiBudgetUsd = 0.0000001m;

        var act = () => f.Chat();

        var denial = (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial;
        denial.Code.Should().Be(BillingErrorCodes.AiTokensExhausted, "internal budgets are never exposed to customers");
        denial.Message.Should().NotContain("budget");
        f.Provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Purchased_credits_cover_usage_beyond_the_included_allowance()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Ai] = 50;
        f.Nexa.AiCredits = 10_000;
        f.Provider.Respond = _ => FakeChatInvoker.Completion("hi", input: 100, output: 20);

        await f.Chat(maxOutput: 100);

        f.Provider.Calls.Should().Be(1);
        f.Nexa.AiCredits.Should().Be(10_000 - 70, "120 tokens: 50 included + 70 from credits");
    }

    [Fact]
    public async Task Concurrent_calls_cannot_overspend_the_allowance()
    {
        var f = new MeteringFixture();
        f.Provider.Delay = TimeSpan.FromMilliseconds(30);
        var estimate = MeteredChatClient.EstimateInputTokens([new UserChatMessage("hola")], 3.0) + 400;
        f.Nexa.Limits[Ai] = estimate + estimate / 2; // room for exactly one reservation

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try { await f.Chat(); return true; }
            catch (BillingDeniedException) { return false; }
        })));

        results.Count(ok => ok).Should().BeGreaterThanOrEqualTo(1);
        f.Provider.Calls.Should().Be(results.Count(ok => ok));
        f.Nexa.UsedOf(Ai).Should().BeLessThanOrEqualTo(f.Nexa.Limits[Ai]);
    }

    [Fact]
    public async Task Provider_error_releases_the_reservation_and_records_no_usage()
    {
        var f = new MeteringFixture();
        f.Provider.Failure = FakeChatInvoker.ProviderError(500);

        var act = () => f.Chat();

        await act.Should().ThrowAsync<System.ClientModel.ClientResultException>();
        f.Store.Single().Status.Should().Be(MeterStatuses.Released);
        f.Nexa.ReservedOf(Ai).Should().Be(0);
        f.Nexa.UsedOf(Ai).Should().Be(0);
    }

    [Fact]
    public async Task Timeout_after_sending_is_kept_unresolved_and_never_estimated_into_usage()
    {
        var f = new MeteringFixture();
        f.Provider.Failure = new TaskCanceledException("timeout");

        var act = () => f.Chat();

        await act.Should().ThrowAsync<TaskCanceledException>();
        var r = f.Store.Single();
        r.Status.Should().Be(MeterStatuses.Unresolved);
        r.LastError.Should().StartWith("uncertain");
        f.Nexa.UsedOf(Ai).Should().Be(0);
        f.Nexa.ReservedOf(Ai).Should().Be(0);
    }

    [Fact]
    public async Task Confirmation_failure_keeps_the_result_and_is_confirmed_later_exactly_once()
    {
        var f = new MeteringFixture();
        f.Nexa.UsageOutage = new BillingServiceException("down", 503, "unavailable");

        var completion = await f.Chat();

        completion.Content[0].Text.Should().Be("ok", "a consumed provider result is never thrown away");
        var r = f.Store.Single();
        r.Status.Should().Be(MeterStatuses.PendingConfirmation);
        r.InputTokens.Should().Be(100, "provider usage is stored durably before confirmation");

        f.Nexa.UsageOutage = null;
        f.Store.Records[r.Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);
        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Confirmed);
        f.Nexa.UsedOf(Ai).Should().Be(120);
        f.Nexa.AiReports.Should().HaveCount(1);
    }

    [Fact]
    public async Task Late_confirmation_after_reservation_expiry_is_recorded_directly()
    {
        var f = new MeteringFixture();
        f.Nexa.UsageOutage = new BillingServiceException("down", 503, "unavailable");
        await f.Chat();
        var r = f.Store.Single();
        f.Nexa.Expire(r.ReservationId!.Value);
        f.Nexa.UsageOutage = null;
        f.Store.Records[r.Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Confirmed);
        f.Nexa.UsedOf(Ai).Should().Be(120, "consumed usage is never silently discarded");
    }

    [Fact]
    public async Task Restart_reconciliation_resolves_calls_interrupted_during_the_provider_call()
    {
        var f = new MeteringFixture();
        var r = new MeterRecord
        {
            OrgId = f.Org, Product = "nexthire", Kind = MeterKinds.Ai, FeatureKey = Ai, OperationKey = "ai:crashed", Operation = "agent.chat",
            Mode = "Enforced", Status = MeterStatuses.Reserving, Provider = "azure-openai", Model = "gpt-4o-mini", EstimatedInputTokens = 10, EstimatedOutputTokens = 10,
        };
        await f.Store.CreateAsync(r);
        var reservation = await f.Nexa.ReserveAiAsync(new FixedContext().For(f.Org), new AiReserveRequest("azure-openai", "gpt-4o-mini", null, 10, 10, "agent.chat"), "k1");
        r.ReservationId = reservation.Reservation!.Id;
        r.Status = MeterStatuses.Invoking;
        await f.Store.UpdateAsync(r);
        f.Store.Age(r.Id, TimeSpan.FromHours(1));

        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Unresolved);
        f.Nexa.ReservedOf(Ai).Should().Be(0);
    }

    [Fact]
    public async Task Each_provider_invocation_is_metered_separately()
    {
        var f = new MeteringFixture();

        await f.Chat();
        await f.Chat();

        f.Store.Records.Should().HaveCount(2);
        f.Nexa.UsedOf(Ai).Should().Be(240, "a genuinely repeated invocation is additional consumption");
    }

    [Fact]
    public async Task Observe_only_records_locally_and_never_touches_nexa()
    {
        var f = new MeteringFixture();
        f.Enforcement.Mode = BillingEnforcementMode.ObserveOnly;
        f.Nexa.Limits[Ai] = 0; // would deny

        await f.Chat();

        f.Provider.Calls.Should().Be(1);
        f.Store.Single().Status.Should().Be(MeterStatuses.Observed);
        f.Store.Single().InputTokens.Should().Be(100);
        f.Nexa.Reservations.Should().BeEmpty();
        f.Nexa.UsageCalls.Should().Be(0, "ObserveOnly never deducts allowance or paid credits");
    }

    [Fact]
    public async Task Disabled_calls_the_provider_without_any_billing_or_records()
    {
        var f = new MeteringFixture();
        f.Enforcement.Mode = BillingEnforcementMode.Disabled;
        f.Nexa.Outage = new BillingServiceException("down", 503);

        await f.Chat();

        f.Provider.Calls.Should().Be(1);
        f.Store.Records.Should().BeEmpty();
        f.Guard.Gates.Should().BeEmpty();
    }

    [Fact]
    public async Task Billing_outage_fails_closed_in_enforced_mode()
    {
        var f = new MeteringFixture();
        f.Nexa.Outage = new BillingServiceException("down", 503, "unavailable");

        var act = () => f.Chat();

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
        f.Provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Per_feature_mode_override_applies_to_ai_tokens()
    {
        var f = new MeteringFixture();
        f.Enforcement.Features[Ai] = BillingEnforcementMode.ObserveOnly;
        f.Nexa.Limits[Ai] = 0;

        await f.Chat();

        f.Store.Single().Status.Should().Be(MeterStatuses.Observed);
    }

    [Fact]
    public async Task A_trusted_organization_is_required_and_gates_are_checked()
    {
        var f = new MeteringFixture();

        var act = () => f.Chat(org: Guid.Empty);
        await act.Should().ThrowAsync<ArgumentException>();

        await f.Ai().CompleteAsync(new AiCall(f.Org, "agent.chat", "a1", NextHireBillingFeatures.AiAgents), [new UserChatMessage("x")], new ChatCompletionOptions());
        f.Guard.Gates.Should().Contain(["ai.enabled", NextHireBillingFeatures.AiAgents]);
    }

    [Fact]
    public async Task Output_cap_defaults_and_is_bounded_so_reservation_and_provider_limit_match()
    {
        var f = new MeteringFixture();
        f.Options.MaxOutputTokensCap = 500;

        await f.Ai().CompleteAsync(new AiCall(f.Org, "x"), [new UserChatMessage("x")], new ChatCompletionOptions());
        await f.Ai().CompleteAsync(new AiCall(f.Org, "x"), [new UserChatMessage("x")], new ChatCompletionOptions { MaxOutputTokenCount = 100_000 });

        f.Provider.Options.Select(o => o.MaxOutputTokenCount).Should().Equal(500, 500);
        f.Store.Records.Values.Select(r => r.EstimatedOutputTokens).Should().AllBeEquivalentTo(500L);
    }

    [Fact]
    public async Task Provider_without_usage_report_is_kept_unresolved_not_guessed()
    {
        var f = new MeteringFixture();

        var result = await f.Ai().InvokeAsync(new AiCall(f.Org, "marketing.ad_image_generation"), "whatsapp-bot", 50, 1000,
            _ => Task.FromResult(("image", (ProviderUsage?)null)));

        result.Should().Be("image");
        f.Store.Single().Status.Should().Be(MeterStatuses.Unresolved);
        f.Store.Single().LastError.Should().Be("provider_usage_missing");
        f.Nexa.UsedOf(Ai).Should().Be(0);
        f.Nexa.ReservedOf(Ai).Should().Be(0);
    }

    [Fact]
    public async Task Operator_replay_of_an_unresolved_ai_record_confirms_once()
    {
        var f = new MeteringFixture();
        f.Nexa.UsageOutage = new BillingServiceException("down", 503);
        await f.Chat();
        var r = f.Store.Single();
        f.Store.Records[r.Id].Status = MeterStatuses.Unresolved;
        f.Nexa.UsageOutage = null;

        await f.Reconciler().ReplayAsync(r.Id, default);
        await f.Reconciler().ReplayAsync(r.Id, default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Confirmed);
        f.Nexa.AiReports.Should().HaveCount(1);
    }
}
