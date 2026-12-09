using Dapper;
using nexthire_api.Data;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace nexthire_api.Billing;

/// <summary>
/// NextHire free trial (Phase 9.1.B). The trial itself is a Nexa product trial (one per organization and per verified identity, authoritative
/// UTC start/end, automatic expiry, conversion only through a confirmed Stripe Checkout). NextHire only decides WHEN to ask for it:
/// <list type="number">
/// <item>Public registration (<c>POST /api/onboarding/provision</c>) records a pending trial request for the NEW organization and its admin
/// (<c>dbo.nh_trial_requests</c>). Existing organizations never get one: no request, no trial.</item>
/// <item>The admin's first sign-in after verifying the e-mail (magic link) asks Nexa to start it. Nexa re-checks everything (verified e-mail,
/// owner/admin role, no subscription, identity not used before) and is idempotent; a refusal is recorded and never blocks the sign-in.</item>
/// </list>
/// Rollout: nothing happens while BillingEnforcement mode (feature <c>trial</c>) is Disabled.
/// </summary>
public interface ITrialStarter
{
    Task RecordRequestAsync(Guid orgId, Guid adminUserId, CancellationToken ct = default);
    Task TryStartOnSignInAsync(Guid orgId, Guid userId, CancellationToken ct = default);
    Task EnsureSchemaAsync(CancellationToken ct = default);
}

public sealed class TrialStarter : ITrialStarter
{
    public const string FeatureKey = "trial";

    private readonly IDbConnectionFactory _db;
    private readonly IBillingExtrasClient _billing;
    private readonly IBillingContext _context;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _options;
    private readonly ILogger<TrialStarter> _logger;

    public TrialStarter(IDbConnectionFactory db, IBillingExtrasClient billing, IBillingContext context, IOptionsMonitor<BillingEnforcementOptions> options,
        ILogger<TrialStarter> logger)
    {
        _db = db;
        _billing = billing;
        _context = context;
        _options = options;
        _logger = logger;
    }

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        // Additive only.
        const string sql = @"
IF OBJECT_ID(N'dbo.nh_trial_requests', N'U') IS NULL
CREATE TABLE dbo.nh_trial_requests
(
    org_id        UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_nh_trial_requests PRIMARY KEY,
    admin_user_id UNIQUEIDENTIFIER NOT NULL,
    status        NVARCHAR(20)     NOT NULL CONSTRAINT DF_nh_trial_requests_status DEFAULT N'pending',
    last_error    NVARCHAR(200)    NULL,
    attempts      INT              NOT NULL CONSTRAINT DF_nh_trial_requests_attempts DEFAULT 0,
    created_at    DATETIMEOFFSET   NOT NULL,
    updated_at    DATETIMEOFFSET   NOT NULL,
    CONSTRAINT CK_nh_trial_requests_status CHECK (status IN (N'pending', N'started', N'refused'))
);";
        using var c = _db.CreateConnection();
        await c.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task RecordRequestAsync(Guid orgId, Guid adminUserId, CancellationToken ct = default)
    {
        using var c = _db.CreateConnection();
        // Idempotent: a repeated registration of the same organization keeps the first request.
        await c.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (SELECT 1 FROM dbo.nh_trial_requests WHERE org_id = @orgId)
INSERT INTO dbo.nh_trial_requests (org_id, admin_user_id, created_at, updated_at) VALUES (@orgId, @adminUserId, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());",
            new { orgId, adminUserId }, cancellationToken: ct));
    }

    public async Task TryStartOnSignInAsync(Guid orgId, Guid userId, CancellationToken ct = default)
    {
        if (_options.CurrentValue.ModeFor(FeatureKey) == BillingEnforcementMode.Disabled) return;
        try
        {
            using var c = _db.CreateConnection();
            var pending = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(1) FROM dbo.nh_trial_requests WHERE org_id = @orgId AND admin_user_id = @userId AND status = N'pending' AND attempts < 20",
                new { orgId, userId }, cancellationToken: ct));
            if (pending == 0) return;

            string status;
            string? error = null;
            try
            {
                var started = await _billing.StartTrialAsync(_context.For(orgId), userId, ct);
                status = "started";
                _logger.LogInformation("NextHire trial for org {OrgId} active until {EndsAt}", orgId, started.Trial.EndsAt);
            }
            catch (BillingServiceException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // Not verified yet / trial switched off: stays pending (the next sign-in retries). Every other refusal is final (already used, has a plan…).
                error = ex.ErrorCode ?? $"http_{ex.StatusCode}";
                status = error is "email_not_verified" or "trial_not_available" ? "pending" : "refused";
                _logger.LogInformation("NextHire trial for org {OrgId} not started: {Reason}", orgId, error);
            }
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.nh_trial_requests SET status = @status, last_error = @error, attempts = attempts + 1, updated_at = SYSDATETIMEOFFSET() WHERE org_id = @orgId",
                new { orgId, status, error }, cancellationToken: ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never blocks the sign-in; the next sign-in retries (Nexa start is idempotent).
            _logger.LogWarning(ex, "Trial start for org {OrgId} deferred", orgId);
        }
    }
}
