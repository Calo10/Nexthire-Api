using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using nexthire_api.Controllers;
using nexthire_api.Services;
using Xunit;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>Email, WhatsApp and workflow-execution metering, reconciliation and usage status (mocked Messenger and Nexa).</summary>
public class UnitMeteringTests
{
    private const string Email = NextHireBillingFeatures.EmailMonthly;
    private const string WhatsApp = NextHireBillingFeatures.WhatsAppMonthly;
    private const string Executions = NextHireBillingFeatures.AutomationExecutionsMonthly;

    private static EmailService EmailServiceFor(MeteringFixture f, ScriptedHandler messenger) => new(new HttpClient(messenger),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MessengerFunction:Url"] = "https://messenger.test/api/messages/email",
            ["MessengerFunction:Code"] = "code",
            ["MessengerFunction:TenantId"] = "nexthire",
        }).Build(), NullLogger<EmailService>.Instance, f.Meter());

    [Fact]
    public async Task Email_reserves_one_unit_per_recipient_and_confirms_on_provider_acceptance()
    {
        var f = new MeteringFixture();
        var messenger = new ScriptedHandler().Then(HttpStatusCode.Accepted, "{\"messageId\":\"x\",\"status\":\"queued\"}");

        await EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "agent.candidate_outreach", "c@example.invalid", "s", "t", "<p>t</p>");

        messenger.Requests.Single().Headers.GetValues("X-Message-Id").Single().Should().NotBeNullOrEmpty();
        var r = f.Store.Single();
        (r.Kind, r.Status, r.Quantity, r.TenantId).Should().Be((MeterKinds.Email, MeterStatuses.Submitted, 1L, "nexthire"));
        f.Nexa.ReservedOf(Email).Should().Be(1);

        f.Outcomes.Outcome = "accepted";
        f.Store.Records[r.Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Confirmed);
        f.Nexa.UsedOf(Email).Should().Be(1);
        f.Nexa.ReservedOf(Email).Should().Be(0);
    }

    [Fact]
    public async Task Email_rejected_by_the_provider_is_released()
    {
        var f = new MeteringFixture();
        await EmailServiceFor(f, new ScriptedHandler().Then(HttpStatusCode.Accepted, "{}"))
            .SendOrgEmailAsync(f.Org, "email.manual", "c@example.invalid", "s", "t", "h");
        f.Outcomes.Outcome = "failed";
        f.Store.Records[f.Store.Single().Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Released);
        f.Nexa.UsedOf(Email).Should().Be(0);
        f.Nexa.ReservedOf(Email).Should().Be(0);
    }

    [Fact]
    public async Task Email_refused_by_the_messenger_releases_immediately()
    {
        var f = new MeteringFixture();
        var act = () => EmailServiceFor(f, new ScriptedHandler().Then(HttpStatusCode.BadRequest, "{}"))
            .SendOrgEmailAsync(f.Org, "email.manual", "c@example.invalid", "s", "t", "h");

        await act.Should().ThrowAsync<InvalidOperationException>();
        f.Store.Single().Status.Should().Be(MeterStatuses.Released);
        f.Nexa.ReservedOf(Email).Should().Be(0);
    }

    [Fact]
    public async Task Email_allowance_exhausted_blocks_before_submission()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Email] = 0;
        var messenger = new ScriptedHandler().Then(HttpStatusCode.Accepted, "{}");

        var act = () => EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "email.manual", "c@example.invalid", "s", "t", "h");

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.UsageLimitExceeded);
        messenger.Requests.Should().BeEmpty("nothing is sent when the allowance is exhausted");
        f.Store.Single().Status.Should().Be(MeterStatuses.Blocked);
    }

    [Fact]
    public async Task Uncertain_submission_is_never_resent_and_becomes_unresolved_after_the_window()
    {
        var f = new MeteringFixture();
        var messenger = new ScriptedHandler().ThenThrow(new HttpRequestException("connection reset"));

        var act = () => EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "email.manual", "c@example.invalid", "s", "t", "h");
        await act.Should().ThrowAsync<HttpRequestException>();

        var r = f.Store.Single();
        r.Status.Should().Be(MeterStatuses.Submitted);
        r.LastError.Should().StartWith("uncertain");
        f.Nexa.ReservedOf(Email).Should().Be(1, "the reservation is kept until the outcome is known");

        f.Outcomes.Outcome = "pending";
        f.Store.Age(r.Id, TimeSpan.FromHours(25));
        f.Store.Records[r.Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Unresolved);
        messenger.Requests.Should().HaveCount(1, "an uncertain message is never resent blindly");
    }

    [Fact]
    public async Task Messenger_reporting_an_uncertain_provider_outcome_becomes_unresolved_immediately()
    {
        var f = new MeteringFixture();
        var messenger = new ScriptedHandler().Then(HttpStatusCode.Accepted, "{\"messageId\":\"m\",\"status\":\"queued\"}");
        await EmailServiceFor(f, messenger).SendOrgEmailAsync(f.Org, "email.manual", "c@example.invalid", "s", "t", "h");

        f.Outcomes.Outcome = "uncertain"; // Messenger: provider timeout, will not resend
        f.Store.Records[f.Store.Single().Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);

        var r = f.Store.Single();
        (r.Status, r.LastError).Should().Be((MeterStatuses.Unresolved, "provider_outcome_uncertain"));
        f.Nexa.UsedOf(Email).Should().Be(0, "never guessed: an operator replays or releases it");
        messenger.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Whatsapp_is_reserved_before_submit_and_confirmed_on_acceptance_with_provider_id()
    {
        var f = new MeteringFixture();
        var messenger = new ScriptedHandler().Then(HttpStatusCode.Accepted, "{\"messageId\":\"m\",\"status\":\"queued\"}");
        var client = new NexaMessengerWhatsAppClient(new HttpClient(messenger), new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["MessengerFunction:WhatsAppUrl"] = "https://messenger.test/api/messages/whatsapp", ["MessengerFunction:Code"] = "c" }).Build(),
            NullLogger<NexaMessengerWhatsAppClient>.Instance, f.Meter());

        await client.SendMessageAsync(f.Org.ToString("D"), "+15550000000", "hola",
            new nexthire_api.Options.TwilioOrgCredentials { AccountSid = "AC1", AuthToken = "t", DefaultFromWhatsAppNumber = "+15551111111" });

        f.Nexa.ReservedOf(WhatsApp).Should().Be(1);
        f.Outcomes.Outcome = "accepted";
        f.Store.Records[f.Store.Single().Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);

        var r = f.Store.Single();
        (r.Status, r.ProviderMessageId, r.OrgId).Should().Be((MeterStatuses.Confirmed, "SM-provider-id", f.Org));
        f.Nexa.UsedOf(WhatsApp).Should().Be(1);
    }

    [Fact]
    public async Task Duplicate_delivery_of_the_same_logical_unit_consumes_once()
    {
        var f = new MeteringFixture();
        var meter = f.Meter();

        var first = await meter.ReserveAsync(f.Org, MeterKinds.WhatsApp, WhatsApp, "whatsapp.outbound", 1, "msg-1");
        await meter.MarkSubmittedAsync(first, "msg-1");
        var again = await meter.ReserveAsync(f.Org, MeterKinds.WhatsApp, WhatsApp, "whatsapp.outbound", 1, "msg-1");

        again.AlreadyProcessed.Should().BeTrue();
        again.RecordId.Should().Be(first.RecordId);
        f.Nexa.ReservedOf(WhatsApp).Should().Be(1);
    }

    [Fact]
    public async Task Metering_keys_cannot_cross_organizations()
    {
        var f = new MeteringFixture();
        var meter = f.Meter();
        await meter.ReserveAsync(f.Org, MeterKinds.Email, Email, "x", 1, "shared-key");

        var act = () => meter.ReserveAsync(Guid.NewGuid(), MeterKinds.Email, Email, "x", 1, "shared-key");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Workflow_execution_counts_once_per_execution_id_including_retries()
    {
        var f = new MeteringFixture();
        var executionId = Guid.NewGuid();
        var inserted = 0;

        var created = await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, executionId, "trigger", () => { inserted++; return Task.FromResult(true); }, default);
        var duplicate = await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, executionId, "trigger", () => Task.FromResult(false), default);

        (created, duplicate, inserted).Should().Be((true, false, 1));
        f.Nexa.UsedOf(Executions).Should().Be(1);
        f.Nexa.ReservedOf(Executions).Should().Be(0);
    }

    [Fact]
    public async Task Workflow_execution_blocked_when_executions_are_not_included()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Executions] = 0; // e.g. Starter: 0 executions
        var inserted = false;

        var act = () => WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, Guid.NewGuid(), "manual", () => { inserted = true; return Task.FromResult(true); }, default);

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.UsageLimitExceeded);
        inserted.Should().BeFalse();
    }

    [Fact]
    public async Task Failed_execution_insert_releases_the_unit()
    {
        var f = new MeteringFixture();

        var act = () => WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, Guid.NewGuid(), "manual", () => throw new InvalidOperationException("db"), default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        f.Store.Single().Status.Should().Be(MeterStatuses.Released);
        f.Nexa.ReservedOf(Executions).Should().Be(0);
    }

    [Fact]
    public async Task A_unit_blocked_by_an_exhausted_allowance_can_run_after_renewal()
    {
        var f = new MeteringFixture();
        f.Nexa.Limits[Executions] = 0;
        var id = Guid.NewGuid();
        var act = () => WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, id, "trigger", () => Task.FromResult(true), default);
        await act.Should().ThrowAsync<BillingDeniedException>();

        f.Nexa.Limits[Executions] = 5000; // renewal / upgrade
        var created = await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, id, "trigger", () => Task.FromResult(true), default);

        created.Should().BeTrue();
        f.Nexa.UsedOf(Executions).Should().Be(1);
    }

    [Fact]
    public async Task Confirmation_outage_is_retried_by_the_reconciler_without_double_counting()
    {
        var f = new MeteringFixture();
        f.Nexa.UsageOutage = new BillingServiceException("down", 503);
        await WorkflowExecutionMetering.StartAsync(f.Meter(), f.Org, Guid.NewGuid(), "manual", () => Task.FromResult(true), default);
        f.Store.Single().Status.Should().Be(MeterStatuses.PendingConfirmation);

        f.Nexa.UsageOutage = null;
        f.Store.Records[f.Store.Single().Id].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Reconciler().RunOnceAsync(default);
        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Confirmed);
        f.Nexa.UsedOf(Executions).Should().Be(1);
    }

    [Fact]
    public async Task Observe_only_units_are_recorded_locally_without_reservations()
    {
        var f = new MeteringFixture();
        f.Enforcement.Mode = BillingEnforcementMode.ObserveOnly;
        f.Nexa.Limits[Email] = 0;

        var ticket = await f.Meter().ReserveAsync(f.Org, MeterKinds.Email, Email, "x", 3, "k");

        ticket.Mode.Should().Be(BillingEnforcementMode.ObserveOnly);
        f.Store.Single().Status.Should().Be(MeterStatuses.Observed);
        f.Store.Single().Quantity.Should().Be(3);
        f.Nexa.Reservations.Should().BeEmpty();
    }

    [Fact]
    public async Task Billing_outage_fails_closed_for_units_in_enforced_mode()
    {
        var f = new MeteringFixture();
        f.Nexa.Outage = new BillingServiceException("down", 503);

        var act = () => f.Meter().ReserveAsync(f.Org, MeterKinds.WhatsApp, WhatsApp, "x", 1, "k");

        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
    }

    [Fact]
    public async Task Unit_never_submitted_after_a_crash_is_released()
    {
        var f = new MeteringFixture();
        var ticket = await f.Meter().ReserveAsync(f.Org, MeterKinds.Email, Email, "x", 1, "crash");
        f.Store.Age(ticket.RecordId!.Value, TimeSpan.FromHours(1));

        await f.Reconciler().RunOnceAsync(default);

        f.Store.Single().Status.Should().Be(MeterStatuses.Released);
        f.Nexa.ReservedOf(Email).Should().Be(0);
    }

    [Theory]
    [InlineData(0, 0, 100, null, "ok", false)]
    [InlineData(69, 0, 100, null, "ok", false)]
    [InlineData(65, 5, 100, null, "warning_70", false)]
    [InlineData(90, 0, 100, null, "critical_90", false)]
    [InlineData(100, 0, 100, null, "exhausted", true)]
    [InlineData(100, 0, 100, 500.0, "included_exhausted_using_credits", false)]
    [InlineData(0, 0, 0, null, "not_included", true)]
    public void Usage_status_thresholds(double used, double reserved, double limit, double? credits, string threshold, bool restricted)
    {
        var s = UsageStatus.Evaluate((decimal)used, (decimal)reserved, (decimal)limit, (decimal?)credits);
        (s.Threshold, s.Restricted).Should().Be((threshold, restricted));
    }

    [Fact]
    public void Usage_status_unlimited()
    {
        UsageStatus.Evaluate(10, 0, null, null).Threshold.Should().Be("unlimited");
    }

    [Theory]
    [InlineData("sent", "accepted")]
    [InlineData("queued", "pending")]
    [InlineData("failed", "failed")]
    [InlineData("deadlettered", "failed")]
    [InlineData("uncertain", "uncertain")]
    [InlineData("something", "unknown")]
    public void Messenger_status_mapping(string status, string outcome) =>
        MessengerOutcomeReader.Map(status).Should().Be(outcome);
}
