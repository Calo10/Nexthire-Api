using System.Data;
using Xunit;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Data;

namespace nexthire_api.Tests.Billing;

/// <summary>NextHire free trial (Phase 9.1.B): NextHire only decides WHEN to ask Nexa; it must never touch the database or Nexa while billing is Disabled.</summary>
public class TrialStarterTests
{
    private sealed class ThrowingDb : IDbConnectionFactory
    {
        public int Opened;
        public IDbConnection CreateConnection() { Opened++; throw new InvalidOperationException("db must not be used"); }
    }

    private sealed class Options(BillingEnforcementOptions v) : IOptionsMonitor<BillingEnforcementOptions>
    {
        public BillingEnforcementOptions CurrentValue => v;
        public BillingEnforcementOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<BillingEnforcementOptions, string?> listener) => null;
    }

    [Fact]
    public async Task Disabled_mode_does_nothing()
    {
        var db = new ThrowingDb();
        var starter = new TrialStarter(db, null!, null!, new Options(new BillingEnforcementOptions { Mode = BillingEnforcementMode.Disabled }), NullLogger<TrialStarter>.Instance);
        await starter.TryStartOnSignInAsync(Guid.NewGuid(), Guid.NewGuid());
        db.Opened.Should().Be(0);
    }

    [Fact]
    public async Task A_failure_never_blocks_the_sign_in()
    {
        var db = new ThrowingDb();
        var starter = new TrialStarter(db, null!, null!, new Options(new BillingEnforcementOptions { Mode = BillingEnforcementMode.Enforced }), NullLogger<TrialStarter>.Instance);
        await starter.TryStartOnSignInAsync(Guid.NewGuid(), Guid.NewGuid());   // must not throw
        db.Opened.Should().Be(1);
    }

    [Fact]
    public void Trial_feature_key_is_the_rollout_switch_shared_with_the_other_product() => TrialStarter.FeatureKey.Should().Be("trial");
}
