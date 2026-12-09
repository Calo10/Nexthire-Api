using Dapper;
using nexthire_api.Data;

namespace nexthire_api.Billing.Metering;

/// <summary>Kinds of metered paid execution.</summary>
public static class MeterKinds
{
    public const string Ai = "ai";
    public const string Email = "email";
    public const string WhatsApp = "whatsapp";
    public const string WorkflowExecution = "workflow_execution";
}

/// <summary>
/// Lifecycle of one metered unit of work (one provider invocation, one logical message, one workflow execution).
/// reserving → reserved → invoking/submitted → confirmed | released, with pending_confirmation / pending_release retried by the
/// reconciler and unresolved kept for operators. blocked = refused before execution. observed = ObserveOnly (never sent to Nexa).
/// </summary>
public static class MeterStatuses
{
    public const string Reserving = "reserving";
    public const string Reserved = "reserved";
    public const string Invoking = "invoking";
    public const string Submitted = "submitted";
    public const string PendingConfirmation = "pending_confirmation";
    public const string PendingRelease = "pending_release";
    public const string Confirmed = "confirmed";
    public const string Released = "released";
    public const string Blocked = "blocked";
    public const string Observed = "observed";
    public const string Unresolved = "unresolved";

    public static bool IsFinal(string s) => s is Confirmed or Released or Blocked or Observed;
}

public sealed class MeterRecord
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Product { get; set; } = "";
    public string Kind { get; set; } = "";
    public string FeatureKey { get; set; } = "";
    public string OperationKey { get; set; } = "";
    public string Operation { get; set; } = "";
    public string? AgentId { get; set; }
    public string Mode { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid? ReservationId { get; set; }
    public long Quantity { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? Deployment { get; set; }
    public long? EstimatedInputTokens { get; set; }
    public long? EstimatedOutputTokens { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public long? BillableTokens { get; set; }
    public decimal? EstimatedCost { get; set; }
    public string? ExternalId { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? TenantId { get; set; }
    public string? CorrelationId { get; set; }
    public string? LastError { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public interface IMeteringStore
{
    Task EnsureSchemaAsync(CancellationToken ct = default);
    /// <summary>Inserts a new record; returns the existing one when the operation key was already recorded (idempotent per logical unit).</summary>
    Task<(MeterRecord Record, bool Created)> CreateAsync(MeterRecord record, CancellationToken ct = default);
    Task UpdateAsync(MeterRecord record, CancellationToken ct = default);
    Task<MeterRecord?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>Claims up to <paramref name="max"/> records that need reconciliation (lease = next_attempt_at pushed forward).</summary>
    Task<IReadOnlyList<MeterRecord>> ClaimDueAsync(DateTimeOffset now, TimeSpan staleAfter, int max, TimeSpan lease, CancellationToken ct = default);
    Task<IReadOnlyList<MeterRecord>> ListAsync(Guid? orgId, string? status, int max, CancellationToken ct = default);
    Task<IReadOnlyList<UsageTotal>> SumAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default);
}

public sealed record UsageTotal(string Kind, string Status, long Quantity, long Records);

public sealed class SqlMeteringStore : IMeteringStore
{
    private readonly IDbConnectionFactory _db;
    public SqlMeteringStore(IDbConnectionFactory db) => _db = db;

    private const string Columns = @"id Id, org_id OrgId, product Product, kind Kind, feature_key FeatureKey, operation_key OperationKey, operation Operation,
        agent_id AgentId, mode Mode, status Status, reservation_id ReservationId, quantity Quantity, provider Provider, model Model, deployment Deployment,
        estimated_input_tokens EstimatedInputTokens, estimated_output_tokens EstimatedOutputTokens, input_tokens InputTokens, output_tokens OutputTokens,
        cached_input_tokens CachedInputTokens, reasoning_tokens ReasoningTokens, billable_tokens BillableTokens, estimated_cost EstimatedCost,
        external_id ExternalId, provider_message_id ProviderMessageId, tenant_id TenantId, correlation_id CorrelationId, last_error LastError,
        attempts Attempts, next_attempt_at NextAttemptAt, created_at CreatedAt, updated_at UpdatedAt";

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        // Additive only: a new table and indexes. Never drops or rewrites data.
        const string sql = @"
IF OBJECT_ID(N'dbo.nh_billing_usage', N'U') IS NULL
CREATE TABLE dbo.nh_billing_usage
(
    id                      UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_nh_billing_usage PRIMARY KEY,
    org_id                  UNIQUEIDENTIFIER NOT NULL,
    product                 NVARCHAR(50)     NOT NULL,
    kind                    NVARCHAR(40)     NOT NULL,
    feature_key             NVARCHAR(120)    NOT NULL,
    operation_key           NVARCHAR(200)    NOT NULL,
    operation               NVARCHAR(120)    NOT NULL,
    agent_id                NVARCHAR(100)    NULL,
    mode                    NVARCHAR(20)     NOT NULL,
    status                  NVARCHAR(30)     NOT NULL,
    reservation_id          UNIQUEIDENTIFIER NULL,
    quantity                BIGINT           NOT NULL,
    provider                NVARCHAR(50)     NULL,
    model                   NVARCHAR(100)    NULL,
    deployment              NVARCHAR(100)    NULL,
    estimated_input_tokens  BIGINT           NULL,
    estimated_output_tokens BIGINT           NULL,
    input_tokens            BIGINT           NULL,
    output_tokens           BIGINT           NULL,
    cached_input_tokens     BIGINT           NULL,
    reasoning_tokens        BIGINT           NULL,
    billable_tokens         BIGINT           NULL,
    estimated_cost          DECIMAL(19, 8)   NULL,
    external_id             NVARCHAR(200)    NULL,
    provider_message_id     NVARCHAR(200)    NULL,
    tenant_id               NVARCHAR(100)    NULL,
    correlation_id          NVARCHAR(200)    NULL,
    last_error              NVARCHAR(1000)   NULL,
    attempts                INT              NOT NULL CONSTRAINT DF_nh_billing_usage_attempts DEFAULT (0),
    next_attempt_at         DATETIMEOFFSET   NULL,
    created_at              DATETIMEOFFSET   NOT NULL,
    updated_at              DATETIMEOFFSET   NOT NULL
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_nh_billing_usage_operation_key' AND object_id = OBJECT_ID(N'dbo.nh_billing_usage'))
    CREATE UNIQUE INDEX UX_nh_billing_usage_operation_key ON dbo.nh_billing_usage (operation_key);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_nh_billing_usage_due' AND object_id = OBJECT_ID(N'dbo.nh_billing_usage'))
    CREATE INDEX IX_nh_billing_usage_due ON dbo.nh_billing_usage (status, next_attempt_at);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_nh_billing_usage_org' AND object_id = OBJECT_ID(N'dbo.nh_billing_usage'))
    CREATE INDEX IX_nh_billing_usage_org ON dbo.nh_billing_usage (org_id, created_at);";
        using var c = _db.CreateConnection();
        await c.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<(MeterRecord Record, bool Created)> CreateAsync(MeterRecord r, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (r.Id == Guid.Empty) r.Id = Guid.NewGuid();
        r.CreatedAt = r.UpdatedAt = now;
        using var c = _db.CreateConnection();
        try
        {
            await c.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.nh_billing_usage (id, org_id, product, kind, feature_key, operation_key, operation, agent_id, mode, status, reservation_id, quantity,
    provider, model, deployment, estimated_input_tokens, estimated_output_tokens, external_id, tenant_id, correlation_id, attempts, next_attempt_at, created_at, updated_at)
VALUES (@Id, @OrgId, @Product, @Kind, @FeatureKey, @OperationKey, @Operation, @AgentId, @Mode, @Status, @ReservationId, @Quantity,
    @Provider, @Model, @Deployment, @EstimatedInputTokens, @EstimatedOutputTokens, @ExternalId, @TenantId, @CorrelationId, 0, @NextAttemptAt, @CreatedAt, @UpdatedAt);",
                r, cancellationToken: ct));
            return (r, true);
        }
        catch (System.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627)
        {
            var existing = await c.QuerySingleAsync<MeterRecord>(new CommandDefinition(
                $"SELECT {Columns} FROM dbo.nh_billing_usage WHERE operation_key = @k", new { k = r.OperationKey }, cancellationToken: ct));
            return (existing, false);
        }
    }

    public async Task UpdateAsync(MeterRecord r, CancellationToken ct = default)
    {
        r.UpdatedAt = DateTimeOffset.UtcNow;
        if (r.LastError is { Length: > 1000 }) r.LastError = r.LastError[..1000];
        using var c = _db.CreateConnection();
        await c.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.nh_billing_usage SET status = @Status, reservation_id = @ReservationId, quantity = @Quantity, input_tokens = @InputTokens,
    output_tokens = @OutputTokens, cached_input_tokens = @CachedInputTokens, reasoning_tokens = @ReasoningTokens, billable_tokens = @BillableTokens,
    estimated_cost = @EstimatedCost, external_id = @ExternalId, provider_message_id = @ProviderMessageId, last_error = @LastError, attempts = @Attempts,
    next_attempt_at = @NextAttemptAt, model = @Model, updated_at = @UpdatedAt
WHERE id = @Id;", r, cancellationToken: ct));
    }

    public async Task<MeterRecord?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var c = _db.CreateConnection();
        return await c.QuerySingleOrDefaultAsync<MeterRecord>(new CommandDefinition(
            $"SELECT {Columns} FROM dbo.nh_billing_usage WHERE id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<MeterRecord>> ClaimDueAsync(DateTimeOffset now, TimeSpan staleAfter, int max, TimeSpan lease, CancellationToken ct = default)
    {
        // Due: explicit retries (pending_*), messages waiting for provider acceptance, and in-flight records left behind by a crash.
        // The UPDATE ... OUTPUT claim (READPAST) lets several instances reconcile without picking the same record.
        using var c = _db.CreateConnection();
        var ids = (await c.QueryAsync<Guid>(new CommandDefinition(@"
WITH due AS (
    SELECT TOP (@max) id, next_attempt_at FROM dbo.nh_billing_usage WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE (status IN ('pending_confirmation', 'pending_release', 'submitted') AND (next_attempt_at IS NULL OR next_attempt_at <= @now))
       OR (status IN ('reserving', 'reserved', 'invoking') AND updated_at <= @stale AND (next_attempt_at IS NULL OR next_attempt_at <= @now))
    ORDER BY next_attempt_at
)
UPDATE due SET next_attempt_at = @leaseUntil OUTPUT inserted.id;",
            new { max, now, stale = now - staleAfter, leaseUntil = now + lease }, cancellationToken: ct))).ToList();
        if (ids.Count == 0) return Array.Empty<MeterRecord>();
        var rows = await c.QueryAsync<MeterRecord>(new CommandDefinition(
            $"SELECT {Columns} FROM dbo.nh_billing_usage WHERE id IN @ids", new { ids }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<MeterRecord>> ListAsync(Guid? orgId, string? status, int max, CancellationToken ct = default)
    {
        using var c = _db.CreateConnection();
        var rows = await c.QueryAsync<MeterRecord>(new CommandDefinition($@"
SELECT TOP (@max) {Columns} FROM dbo.nh_billing_usage
WHERE (@orgId IS NULL OR org_id = @orgId) AND (@status IS NULL OR status = @status)
ORDER BY created_at DESC", new { orgId, status, max = Math.Clamp(max, 1, 500) }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<UsageTotal>> SumAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default)
    {
        using var c = _db.CreateConnection();
        var rows = await c.QueryAsync<UsageTotal>(new CommandDefinition(@"
SELECT kind Kind, status Status, SUM(CASE WHEN kind = 'ai' THEN COALESCE(billable_tokens, input_tokens + output_tokens, 0) ELSE quantity END) Quantity, COUNT_BIG(1) Records
FROM dbo.nh_billing_usage WHERE org_id = @orgId AND created_at >= @from GROUP BY kind, status", new { orgId, from }, cancellationToken: ct));
        return rows.ToList();
    }
}
