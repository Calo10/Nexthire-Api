using System.Data;
using System.Data.SqlClient;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Data;
using Xunit;
using Xunit.Abstractions;

namespace nexthire_api.Tests.Billing;

/// <summary>
/// Real SQL Server checks of the capacity lock (sp_getapplock) and the live counters. Opt-in: NEXTHIRE_IT_DB = connection string of a
/// NextHire development database. Takes application locks and runs COUNT queries for random organization ids; the only write is the
/// idempotent additive schema step NextHire itself runs at startup.
/// </summary>
public class SqlCapacityIntegrationTests
{
    private readonly ITestOutputHelper _out;
    private static readonly string? Cs = Environment.GetEnvironmentVariable("NEXTHIRE_IT_DB");

    public SqlCapacityIntegrationTests(ITestOutputHelper output) => _out = output;

    private sealed class Factory(string cs) : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => new SqlConnection(cs);
    }

    private bool Configured()
    {
        if (string.IsNullOrWhiteSpace(Cs)) _out.WriteLine("NEXTHIRE_IT_DB not set: skipped.");
        return !string.IsNullOrWhiteSpace(Cs);
    }

    [Fact]
    public async Task Counters_run_against_the_real_schema()
    {
        if (!Configured()) return;
        // Same additive schema step NextHire runs at startup (adds nh_users.invite_expires_at when missing).
        await new nexthire_api.Repositories.UserRepository(new Factory(Cs!)).EnsureSchemaAsync();
        var counter = new SqlCapacityCounter(new Factory(Cs!), new StaticOptions<BillingEnforcementOptions>(new BillingEnforcementOptions()));
        var org = Guid.NewGuid();
        foreach (var key in NextHireBillingFeatures.CountedCapacities)
            (await counter.CountAsync(org, key)).Should().Be(0, key);
    }

    [Fact]
    public async Task Sql_application_lock_is_exclusive_per_org_and_feature()
    {
        if (!Configured()) return;
        var locks = new SqlCapacityLock(new Factory(Cs!));
        var org = Guid.NewGuid();
        await using (var first = await locks.TryAcquireAsync(org, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromSeconds(5)))
        {
            first.Should().NotBeNull();
            (await locks.TryAcquireAsync(org, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromMilliseconds(300))).Should().BeNull("another session holds it");
            var other = await locks.TryAcquireAsync(Guid.NewGuid(), NextHireBillingFeatures.ActiveJobs, TimeSpan.FromSeconds(5));
            other.Should().NotBeNull("other organizations are not blocked");
            await other!.DisposeAsync();
        }
        var again = await locks.TryAcquireAsync(org, NextHireBillingFeatures.ActiveJobs, TimeSpan.FromSeconds(5));
        again.Should().NotBeNull("released on dispose");
        await again!.DisposeAsync();
    }

    [Fact]
    public async Task Race_at_9_of_10_with_the_sql_lock_lets_one_through()
    {
        if (!Configured()) return;
        var f = new GuardFixture { Counter = new FakeCounter(9), Lock = new SqlCapacityLock(new Factory(Cs!)) };
        f.Capacity.Limit = 10;
        f.Capacity.CheckDelay = TimeSpan.FromMilliseconds(50);
        var guard = f.Build();

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            try { return await guard.WithCapacityAsync(f.Org, NextHireBillingFeatures.ActiveJobs, 1, f.Counter.CreateAsync); }
            catch (BillingDeniedException) { return false; }
        })));

        results.Count(r => r).Should().Be(1);
        f.Counter.Value.Should().Be(10);
    }
}
