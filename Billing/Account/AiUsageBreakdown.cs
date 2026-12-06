using Dapper;
using nexthire_api.Data;
using nexthire_api.Billing.Metering;

namespace nexthire_api.Billing.Account;

public sealed record AiUsageByOperation(string? AgentId, string OperationKey, long Calls, long Tokens);

/// <summary>AI token usage of the organization grouped by agent and operation, from NextHire's own metering records (tokens only, never costs).</summary>
public interface IAiUsageBreakdown
{
    Task<IReadOnlyList<AiUsageByOperation>> ByAgentAndOperationAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default);
}

public sealed class SqlAiUsageBreakdown : IAiUsageBreakdown
{
    private readonly IDbConnectionFactory _db;
    public SqlAiUsageBreakdown(IDbConnectionFactory db) => _db = db;

    public async Task<IReadOnlyList<AiUsageByOperation>> ByAgentAndOperationAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default)
    {
        using var c = _db.CreateConnection();
        var rows = await c.QueryAsync<AiUsageByOperation>(new CommandDefinition(@"
SELECT agent_id AgentId, operation_key OperationKey, COUNT_BIG(1) Calls,
       SUM(COALESCE(billable_tokens, input_tokens + output_tokens, 0)) Tokens
FROM dbo.nh_billing_usage
WHERE org_id = @orgId AND kind = @kind AND status IN (@confirmed, @observed) AND created_at >= @from
GROUP BY agent_id, operation_key
ORDER BY Tokens DESC", new { orgId, kind = MeterKinds.Ai, confirmed = MeterStatuses.Confirmed, observed = MeterStatuses.Observed, from },
            cancellationToken: ct));
        return rows.ToList();
    }
}
