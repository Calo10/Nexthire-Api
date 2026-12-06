using FluentAssertions;
using Nexa.Billing.Client;
using nexthire_api.Agents;
using nexthire_api.DTOs.AiAgents;
using Xunit;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>§11: an exhausted shared AI pool stops scheduled agents without a retry loop.</summary>
public class AgentBillingRestrictionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T12:00:00Z");

    [Fact]
    public void Denied_scheduled_run_is_marked_and_waits_a_full_cadence_period()
    {
        var c = new AgentContextDto { Cadence = "daily", NextRunAt = Now.AddMinutes(-1) };

        AriaSourcingPlaybook.StampBillingRestricted(c, BillingErrorCodes.AiTokensExhausted, Now);

        (c.BillingRestrictedAt, c.BillingRestrictionCode).Should().Be((Now, BillingErrorCodes.AiTokensExhausted));
        AriaSourcingPlaybook.IsDue(c, Now.AddMinutes(1)).Should().BeFalse("the next poll must not retry");
        AriaSourcingPlaybook.IsDue(c, Now.AddDays(1)).Should().BeTrue();
    }

    [Fact]
    public void Billing_outage_retries_after_fifteen_minutes_not_every_poll()
    {
        var c = new AgentContextDto { Cadence = "daily" };
        AriaSourcingPlaybook.StampBillingRestricted(c, BillingErrorCodes.ServiceUnavailable, Now);
        AriaSourcingPlaybook.IsDue(c, Now.AddMinutes(14)).Should().BeFalse();
        AriaSourcingPlaybook.IsDue(c, Now.AddMinutes(15)).Should().BeTrue();
    }

    [Fact]
    public void Manual_cadence_is_never_rescheduled()
    {
        var c = new AgentContextDto { Cadence = "manual" };
        AriaSourcingPlaybook.StampBillingRestricted(c, BillingErrorCodes.AiTokensExhausted, Now);
        c.NextRunAt.Should().BeNull();
        AriaSourcingPlaybook.IsDue(c, Now.AddDays(30)).Should().BeFalse();
    }
}
