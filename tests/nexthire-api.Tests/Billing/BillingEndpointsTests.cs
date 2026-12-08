using System.Data;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Controllers;
using nexthire_api.Data;
using nexthire_api.DTOs;
using nexthire_api.Repositories;
using Xunit;

namespace nexthire_api.Tests.Billing;

public class BillingEndpointsTests
{
    private sealed class Roles(params string[] codes) : IRoleRepository
    {
        public Task EnsureDefaultRolesAsync(Guid orgId) => Task.CompletedTask;
        public Task<IReadOnlyList<RoleDto>> ListRolesAsync(Guid orgId) => throw new NotSupportedException();
        public Task<RoleDto?> GetRoleByIdAsync(Guid orgId, Guid roleId) => throw new NotSupportedException();
        public Task<bool> NhUserExistsInOrgAsync(Guid orgId, Guid nhUserId) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserRoleDto>> ListUserRolesAsync(Guid orgId, Guid userId) => throw new NotSupportedException();
        public Task<bool> UserRoleExistsAsync(Guid orgId, Guid userId, Guid roleId) => throw new NotSupportedException();
        public Task<UserRoleDto?> InsertUserRoleAsync(Guid orgId, Guid userId, Guid roleId) => throw new NotSupportedException();
        public Task<bool> DeleteUserRoleAsync(Guid orgId, Guid userId, Guid roleId) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListRoleCodesByNexaUserAsync(Guid orgId, Guid nexaUserId) => Task.FromResult<IReadOnlyList<string>>(codes);
    }

    private sealed class NoDb : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => throw new InvalidOperationException("no database in unit tests");
    }

    private static (BillingController Controller, FakeEntitlements Ent, FakeCapacity Cap) Build(Guid org, FakeCounter counter, params string[] roles)
    {
        var ent = new FakeEntitlements();
        var cap = new FakeCapacity();
        var reconciliation = new BillingReconciliationService(counter, ent, cap, new FixedContext(), new NoDb(), NullLogger<BillingReconciliationService>.Instance);
        var controller = new BillingController(ent, counter, null!, new FixedContext(),
            new StaticOptions<BillingEnforcementOptions>(new BillingEnforcementOptions { Mode = BillingEnforcementMode.Enforced }),
            reconciliation, new Roles(roles), NullLogger<BillingController>.Instance);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("org_id", org.ToString()), new Claim("nexa_user_id", Guid.NewGuid().ToString())], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return (controller, ent, cap);
    }

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static FeatureEntitlement Hidden(string key) => new() { Key = key, Type = FeatureTypes.Consumption, Enabled = true, Limit = 5, Source = "override", CustomerVisible = false };

    [Fact]
    public async Task Entitlements_show_only_customer_visible_features_without_internal_fields()
    {
        var org = Guid.NewGuid();
        var (c, ent, _) = Build(org, new FakeCounter(0));
        ent.Snapshot = () => Snapshots.Of(org, AccessLevels.Full, "active",
            Snapshots.Capacity(NextHireBillingFeatures.ActiveJobs, 10), Snapshots.Bool(NextHireBillingFeatures.AiAgents, true), Hidden("ai.cost.budget_usd"));

        var json = Json(await c.Entitlements(default));

        var features = json.GetProperty("features");
        features.TryGetProperty("ai.cost.budget_usd", out _).Should().BeFalse();
        features.GetProperty("jobs.active.max").GetProperty("limit").GetDecimal().Should().Be(10);
        features.GetProperty("ai.agents.enabled").GetProperty("limit").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetRawText().Should().NotContain("source").And.NotContain("override");
    }

    [Fact]
    public async Task Usage_uses_live_counts_and_flags_over_capacity()
    {
        var org = Guid.NewGuid();
        var (c, ent, _) = Build(org, new FakeCounter(12));
        ent.Snapshot = () => Snapshots.Of(org, AccessLevels.Full, "active", Snapshots.Capacity(NextHireBillingFeatures.ActiveJobs, 10));

        var json = Json(await c.Usage(default));

        var jobs = json.GetProperty("capacity").EnumerateArray().Single();
        jobs.GetProperty("used").GetDecimal().Should().Be(12);
        jobs.GetProperty("overCapacity").GetBoolean().Should().BeTrue();
        jobs.GetProperty("remaining").GetDecimal().Should().Be(0);
        json.GetProperty("overCapacity").EnumerateArray().Select(x => x.GetString()).Should().Equal(NextHireBillingFeatures.ActiveJobs);
    }

    [Fact]
    public async Task Access_reports_read_only_state()
    {
        var org = Guid.NewGuid();
        var (c, ent, _) = Build(org, new FakeCounter(0));
        ent.Snapshot = () => Snapshots.Of(org, AccessLevels.Restricted, "past_due_grace_expired");

        var json = Json(await c.Access(default));

        json.GetProperty("level").GetString().Should().Be("restricted");
        json.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        json.GetProperty("canCreatePaidResources").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Billing_outage_returns_503_with_the_standard_code()
    {
        var org = Guid.NewGuid();
        var (c, ent, _) = Build(org, new FakeCounter(0));
        ent.Failure = new BillingServiceException("down", errorCode: "unreachable");

        var r = (ObjectResult)await c.Subscription(default);

        r.StatusCode.Should().Be(503);
        Json(r).GetProperty("error").GetProperty("code").GetString().Should().Be(BillingErrorCodes.ServiceUnavailable);
    }

    [Fact]
    public async Task Reconciliation_requires_account_admin()
    {
        var org = Guid.NewGuid();
        var (c, _, _) = Build(org, new FakeCounter(0), "recruiter");
        (await c.Reconcile(true, default)).Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Reconciliation_dry_run_reports_diffs_without_writing_and_apply_reports_snapshots()
    {
        var org = Guid.NewGuid();
        var (c, ent, cap) = Build(org, new FakeCounter(7), "account_admin");
        var jobs = Snapshots.Capacity(NextHireBillingFeatures.ActiveJobs, 5);
        ent.Snapshot = () => Snapshots.Of(org, AccessLevels.Full, "active", new FeatureEntitlement
        {
            Key = jobs.Key, Type = jobs.Type, Enabled = true, Limit = 5, Used = 4, Rollout = "available", CustomerVisible = true,
        });

        var dry = (ReconciliationReport)((ObjectResult)await c.Reconcile(true, default)).Value!;
        dry.DryRun.Should().BeTrue();
        dry.Capacities.Should().ContainSingle(d => d.FeatureKey == NextHireBillingFeatures.ActiveJobs && d.Differs && d.OverCapacity && d.LocalCount == 7);
        cap.Reports.Should().BeEmpty();

        var applied = (ReconciliationReport)((ObjectResult)await c.Reconcile(false, default)).Value!;
        applied.SnapshotsReported.Should().Be(1);
        cap.Reports.Should().ContainSingle().Which.Should().Be((NextHireBillingFeatures.ActiveJobs, 7L));
    }
}
