using FluentAssertions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using Xunit;

namespace nexthire_api.Tests.Billing;

public class BillingGuardTests
{
    [Fact]
    public async Task Two_concurrent_activations_at_9_of_10_only_one_succeeds()
    {
        var f = new GuardFixture { Counter = new FakeCounter(9) };
        f.Capacity.Limit = 10;
        f.Capacity.CheckDelay = TimeSpan.FromMilliseconds(20);
        var guard = f.Build();

        var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            try
            {
                return await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
            }
            catch (BillingDeniedException ex)
            {
                ex.Code.Should().Be(BillingErrorCodes.CapacityExceeded);
                ex.Denial.Usage.Should().Be(10);
                ex.Denial.Limit.Should().Be(10);
                ex.Denial.Requested.Should().Be(1);
                ex.Denial.UpgradeEligible.Should().BeTrue();
                return false;
            }
        })).ToArray();
        var results = await Task.WhenAll(attempts);

        results.Count(r => r).Should().Be(1);
        f.Counter.Value.Should().Be(10);
    }

    [Fact]
    public async Task Many_concurrent_activations_never_exceed_the_limit()
    {
        var f = new GuardFixture { Counter = new FakeCounter(5) };
        f.Capacity.Limit = 10;
        var guard = f.Build();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            try { return await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync); }
            catch (BillingDeniedException) { return false; }
        })));

        results.Count(r => r).Should().Be(5);
        f.Counter.Value.Should().Be(10);
    }

    [Fact]
    public async Task Without_the_capacity_lock_the_race_would_over_allocate()
    {
        // Documents why the lock exists: both requests see 9/10 and both pass.
        var f = new GuardFixture { Counter = new FakeCounter(9), Lock = new NoLock() };
        f.Capacity.CheckDelay = TimeSpan.FromMilliseconds(20);
        var guard = f.Build();

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            try { return await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync); }
            catch (BillingDeniedException) { return false; }
        })));

        results.Count(r => r).Should().Be(2);
        f.Counter.Value.Should().Be(11);
    }

    [Fact]
    public async Task Locks_are_isolated_per_organization()
    {
        var locks = new InMemoryCapacityLock();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var heldA = await locks.TryAcquireAsync(a, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromSeconds(1));
        var heldB = await locks.TryAcquireAsync(b, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromMilliseconds(50));
        var secondA = await locks.TryAcquireAsync(a, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromMilliseconds(50));
        heldB.Should().NotBeNull();
        secondA.Should().BeNull();
        await heldB!.DisposeAsync();
    }

    [Fact]
    public async Task Disabled_mode_makes_no_billing_calls()
    {
        var f = new GuardFixture { Counter = new FakeCounter(50) };
        f.Options.Mode = BillingEnforcementMode.Disabled;
        f.Capacity.Failure = new BillingServiceException("down");
        var guard = f.Build();

        (await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync)).Should().BeTrue();
        await guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.MetaIntegration);

        f.Capacity.Checks.Should().Be(0);
        f.Entitlements.Calls.Should().Be(0);
        f.Capacity.Reports.Should().BeEmpty();
    }

    [Fact]
    public async Task ObserveOnly_logs_but_never_blocks()
    {
        var f = new GuardFixture { Counter = new FakeCounter(10) };
        f.Options.Mode = BillingEnforcementMode.ObserveOnly;
        var guard = f.Build();

        (await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync)).Should().BeTrue();
        await guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.MetaIntegration);

        f.Counter.Value.Should().Be(11);
        f.Capacity.Checks.Should().Be(1);
    }

    [Fact]
    public async Task Per_feature_mode_overrides_the_global_mode()
    {
        var f = new GuardFixture { Counter = new FakeCounter(10) };
        f.Options.Features[NextHireBillingFeatures.ActiveJobs] = BillingEnforcementMode.ObserveOnly;
        var guard = f.Build();

        (await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync)).Should().BeTrue();
        var act = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.MetaIntegration);
        await act.Should().ThrowAsync<BillingDeniedException>();
    }

    [Fact]
    public async Task Outage_fails_closed_for_new_paid_resources_when_enforced()
    {
        var f = new GuardFixture { Counter = new FakeCounter(0) };
        f.Capacity.Failure = new BillingServiceException("timeout", errorCode: "timeout");
        var guard = f.Build();

        var act = () => guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
        var ex = (await act.Should().ThrowAsync<BillingDeniedException>()).Which;
        ex.Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
        ex.Denial.UpgradeEligible.Should().BeFalse();
        BillingDeniedExceptionFilter.StatusFor(ex.Code).Should().Be(503);
        f.Counter.Value.Should().Be(0, "nothing may be created when billing cannot decide");
    }

    [Fact]
    public async Task Outage_never_means_unlimited_for_boolean_gates()
    {
        var f = new GuardFixture();
        f.Entitlements.Failure = new BillingServiceException("unreachable", errorCode: "unreachable");
        var guard = f.Build();

        var act = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.AiAgents);
        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.ServiceUnavailable);
        (await guard.IsFeatureAllowedAsync(f.Org, NextHireBillingFeatures.AiAgents)).Should().BeFalse();
    }

    [Fact]
    public async Task Outage_in_observe_mode_does_not_block()
    {
        var f = new GuardFixture();
        f.Options.Mode = BillingEnforcementMode.ObserveOnly;
        f.Capacity.Failure = new BillingServiceException("down");
        var guard = f.Build();

        (await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync)).Should().BeTrue();
    }

    [Fact]
    public async Task Lock_timeout_fails_closed()
    {
        var f = new GuardFixture { Lock = new NeverLock() };
        var guard = f.Build();
        var act = () => guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.NexaReason.Should().Be("capacity_lock_timeout");
        f.Counter.Value.Should().Be(0);
    }

    [Fact]
    public async Task Reductions_and_drafts_are_never_checked_even_over_capacity()
    {
        var f = new GuardFixture { Counter = new FakeCounter(15) };
        f.Capacity.Limit = 10;
        var guard = f.Build();

        var ran = await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 0, _ => Task.FromResult(true));

        ran.Should().BeTrue();
        f.Capacity.Checks.Should().Be(0);
        f.Capacity.Reports.Should().ContainSingle().Which.Quantity.Should().Be(15);
    }

    [Fact]
    public async Task Over_capacity_after_downgrade_blocks_new_creation_but_keeps_data()
    {
        var f = new GuardFixture { Counter = new FakeCounter(12) };
        f.Capacity.Limit = 10;
        var guard = f.Build();

        var act = () => guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
        await act.Should().ThrowAsync<BillingDeniedException>();
        f.Counter.Value.Should().Be(12);
    }

    [Fact]
    public async Task Successful_creation_reports_the_new_count()
    {
        var f = new GuardFixture { Counter = new FakeCounter(3) };
        var guard = f.Build();
        await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
        f.Capacity.Reports.Should().ContainSingle().Which.Should().Be((NextHireBillingFeatures.ActiveJobs, 4L));
    }

    [Fact]
    public async Task Restricted_access_blocks_paid_operations()
    {
        var f = new GuardFixture();
        f.Entitlements.Snapshot = () => Snapshots.Of(f.Org, AccessLevels.Restricted, "past_due_grace_expired",
            Snapshots.Capacity(NextHireBillingFeatures.ActiveJobs, 10), Snapshots.Bool(NextHireBillingFeatures.AiAgents, true));
        var guard = f.Build();

        var cap = () => guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync);
        (await cap.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.SubscriptionInactive);
        var flag = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.AiAgents);
        (await flag.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.SubscriptionInactive);
        f.Capacity.Checks.Should().Be(0);
    }

    [Theory]
    [InlineData("no_subscription", BillingErrorCodes.SubscriptionRequired)]
    [InlineData("canceled", BillingErrorCodes.SubscriptionInactive)]
    [InlineData("contract_expired", BillingErrorCodes.SubscriptionInactive)]
    [InlineData("subscription_suspended", BillingErrorCodes.SubscriptionSuspended)]
    [InlineData("organization_suspended", BillingErrorCodes.SubscriptionSuspended)]
    public async Task No_access_maps_to_subscription_codes(string accessReason, string expected)
    {
        var f = new GuardFixture();
        f.Entitlements.Snapshot = () => Snapshots.Of(f.Org, AccessLevels.None, accessReason, Snapshots.Bool(NextHireBillingFeatures.AiAgents, true));
        var guard = f.Build();
        var act = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.AiAgents);
        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(expected);
    }

    [Fact]
    public async Task Boolean_gates_follow_entitlements_and_rollout()
    {
        var f = new GuardFixture();
        f.Entitlements.Snapshot = () => Snapshots.Of(f.Org, AccessLevels.Full, "active",
            Snapshots.Bool(NextHireBillingFeatures.AiAgents, true),
            Snapshots.Bool(NextHireBillingFeatures.MetaIntegration, false),
            Snapshots.Bool(NextHireBillingFeatures.Automation, true, rollout: "disabled"));
        var guard = f.Build();

        await guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.AiAgents);
        var notIncluded = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.MetaIntegration);
        (await notIncluded.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.FeatureNotIncluded);
        var disabled = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.Automation);
        (await disabled.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.FeatureUnavailable);
        var unknown = () => guard.RequireFeatureAsync(f.Org, NextHireBillingFeatures.ScreeningQuestions);
        (await unknown.Should().ThrowAsync<BillingDeniedException>()).Which.Code.Should().Be(BillingErrorCodes.FeatureUnavailable);
    }

    [Fact]
    public async Task Unlimited_capacity_allows_creation()
    {
        var f = new GuardFixture { Counter = new FakeCounter(100_000) };
        f.Capacity.Unlimited = true;
        var guard = f.Build();
        (await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync)).Should().BeTrue();
    }

    [Theory]
    [InlineData("Open", true)]
    [InlineData(" active ", true)]
    [InlineData("Draft", false)]
    [InlineData("Closed", false)]
    [InlineData("Filled", false)]
    [InlineData(null, false)]
    public void Active_job_statuses(string? status, bool active) =>
        NextHireBillingFeatures.IsActiveJobStatus(status).Should().Be(active);
}
