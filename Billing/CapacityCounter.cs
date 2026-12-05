using Dapper;
using Microsoft.Extensions.Options;
using nexthire_api.Data;

namespace nexthire_api.Billing;

/// <summary>Counts NextHire-owned resources per organization (the product is the source of truth for quantities).</summary>
public interface ICapacityCounter
{
    bool CanCount(string featureKey);
    Task<long> CountAsync(Guid orgId, string featureKey, CancellationToken ct = default);
}

public sealed class SqlCapacityCounter : ICapacityCounter
{
    private readonly IDbConnectionFactory _db;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _options;

    public SqlCapacityCounter(IDbConnectionFactory db, IOptionsMonitor<BillingEnforcementOptions> options)
    {
        _db = db;
        _options = options;
    }

    private string? SqlFor(string featureKey) => featureKey switch
    {
        // Seats: members of the org plus pending invitations that have not expired (unless pending invites are excluded).
        // Rows created before expiry tracking (invite_expires_at NULL) keep counting until the next sync stores their expiry.
        NextHireBillingFeatures.Seats => _options.CurrentValue.CountPendingInvitesAsSeats
            ? "SELECT COUNT_BIG(1) FROM nh_users WHERE org_id = @orgId AND (nexa_user_id IS NOT NULL OR invite_expires_at IS NULL OR invite_expires_at > SYSDATETIMEOFFSET())"
            : "SELECT COUNT_BIG(1) FROM nh_users WHERE org_id = @orgId AND nexa_user_id IS NOT NULL",
        // Drafts, closed and filled jobs do not consume a slot.
        NextHireBillingFeatures.ActiveJobs => "SELECT COUNT_BIG(1) FROM jobs WHERE org_id = @orgId AND LOWER(LTRIM(RTRIM(status))) IN ('open','active')",
        // Unique candidate records (sourcing leads are a separate, recoverable intake table and do not count).
        NextHireBillingFeatures.Candidates => "SELECT COUNT_BIG(1) FROM candidates WHERE org_id = @orgId",
        NextHireBillingFeatures.ActiveSourcingCampaigns => "SELECT COUNT_BIG(1) FROM sourcing_campaigns WHERE org_id = @orgId AND status = N'active'",
        NextHireBillingFeatures.ActiveWorkflows => "SELECT COUNT_BIG(1) FROM dbo.nh_wf_definitions WHERE organization_id = @orgId AND status = 'Published'",
        NextHireBillingFeatures.EmailTemplates => "SELECT COUNT_BIG(1) FROM message_templates WHERE org_id = @orgId AND LOWER(channel) = 'email' AND is_active = 1",
        _ => null,
    };

    public bool CanCount(string featureKey) => SqlFor(featureKey) is not null;

    public async Task<long> CountAsync(Guid orgId, string featureKey, CancellationToken ct = default)
    {
        var sql = SqlFor(featureKey) ?? throw new ArgumentException($"No counter for '{featureKey}'.");
        using var connection = _db.CreateConnection();
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(sql, new { orgId }, cancellationToken: ct));
    }
}
