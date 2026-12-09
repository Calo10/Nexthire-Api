using System.Collections.Concurrent;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Billing.Metering;
using OpenAI.Chat;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>In-memory metering store with the same idempotency (unique operation key) and claim semantics as SqlMeteringStore.</summary>
internal sealed class InMemoryMeteringStore : IMeteringStore
{
    public ConcurrentDictionary<Guid, MeterRecord> Records { get; } = new();
    private readonly object _gate = new();

    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<(MeterRecord Record, bool Created)> CreateAsync(MeterRecord record, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var existing = Records.Values.FirstOrDefault(r => r.OperationKey == record.OperationKey);
            if (existing is not null) return Task.FromResult((Clone(existing), false));
            if (record.Id == Guid.Empty) record.Id = Guid.NewGuid();
            record.CreatedAt = record.UpdatedAt = DateTimeOffset.UtcNow;
            Records[record.Id] = Clone(record);
            return Task.FromResult((record, true));
        }
    }

    public Task UpdateAsync(MeterRecord record, CancellationToken ct = default)
    {
        lock (_gate)
        {
            record.UpdatedAt = DateTimeOffset.UtcNow;
            var copy = Clone(record);
            copy.CreatedAt = Records.TryGetValue(record.Id, out var old) ? old.CreatedAt : record.CreatedAt;
            Records[record.Id] = copy;
        }
        return Task.CompletedTask;
    }

    public Task<MeterRecord?> GetAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Records.TryGetValue(id, out var r) ? Clone(r) : null);

    public Task<IReadOnlyList<MeterRecord>> ClaimDueAsync(DateTimeOffset now, TimeSpan staleAfter, int max, TimeSpan lease, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var due = Records.Values.Where(r =>
                    (r.Status is MeterStatuses.PendingConfirmation or MeterStatuses.PendingRelease or MeterStatuses.Submitted && (r.NextAttemptAt is null || r.NextAttemptAt <= now))
                    || (r.Status is MeterStatuses.Reserving or MeterStatuses.Reserved or MeterStatuses.Invoking && r.UpdatedAt <= now - staleAfter
                        && (r.NextAttemptAt is null || r.NextAttemptAt <= now)))
                .Take(max).ToList();
            foreach (var r in due) r.NextAttemptAt = now + lease;
            return Task.FromResult<IReadOnlyList<MeterRecord>>(due.Select(Clone).ToList());
        }
    }

    public Task<IReadOnlyList<MeterRecord>> ListAsync(Guid? orgId, string? status, int max, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MeterRecord>>(Records.Values.Where(r => (orgId is null || r.OrgId == orgId) && (status is null || r.Status == status))
            .Take(max).Select(Clone).ToList());

    public Task<IReadOnlyList<UsageTotal>> SumAsync(Guid orgId, DateTimeOffset from, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UsageTotal>>(Array.Empty<UsageTotal>());

    public void Age(Guid id, TimeSpan by)
    {
        lock (_gate)
        {
            var r = Records[id];
            r.UpdatedAt -= by;
            r.CreatedAt -= by;
        }
    }

    public MeterRecord Single() => Records.Values.Single();

    private static MeterRecord Clone(MeterRecord r) => (MeterRecord)typeof(MeterRecord).GetMethod("MemberwiseClone",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(r, null)!;
}

/// <summary>
/// In-memory Nexa Billing with the ledger rules products rely on: keyed (replay-safe) reservations and usage, allowance → purchased credits →
/// refusal, internal AI cost budget, pricing catalog (missing pricing = 422), commit of released reservations = 409, outages.
/// </summary>
internal sealed class FakeNexa : IBillingClient
{
    private readonly object _gate = new();
    public Dictionary<string, long> Limits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> Used { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> Reserved { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long AiCredits { get; set; }
    public decimal? AiBudgetUsd { get; set; }
    public decimal AiCostUsed { get; private set; }
    /// <summary>(provider/model) → (input $/M, output $/M, cached $/M).</summary>
    public Dictionary<string, (decimal In, decimal Out, decimal Cached)> Pricing { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["azure-openai/gpt-4o-mini"] = (0.15m, 0.60m, 0.075m),
    };
    public Exception? Outage { get; set; }
    public Exception? UsageOutage { get; set; }
    public int UsageCalls;
    public List<AiUsageReport> AiReports { get; } = new();
    public List<(string Feature, long Quantity, string Key)> UnitUsage { get; } = new();
    public Dictionary<Guid, (string Feature, long Quantity, string Status, string Key)> Reservations { get; } = new();
    private readonly Dictionary<string, Guid> _reserveKeys = new();
    private readonly HashSet<string> _usageKeys = new();

    public long UsedOf(string feature) { lock (_gate) return Used.GetValueOrDefault(feature); }
    public long ReservedOf(string feature) { lock (_gate) return Reserved.GetValueOrDefault(feature); }

    public Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default) => throw new NotSupportedException();
    public Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default) => Task.CompletedTask;
    public Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default) =>
        Task.FromResult(new CreditBalance { CreditType = "ai_tokens", Remaining = AiCredits, Available = AiCredits });

    public Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default)
    {
        if (Outage is not null) throw Outage;
        lock (_gate)
        {
            if (_reserveKeys.TryGetValue(idempotencyKey, out var replay))
                return Task.FromResult(new ReservationResult(true, new UsageReservation { Id = replay, FeatureKey = featureKey, Quantity = quantity, Status = "active" }, null, true));
            var available = Limits.GetValueOrDefault(featureKey) - Used.GetValueOrDefault(featureKey) - Reserved.GetValueOrDefault(featureKey);
            if (available < quantity) return Task.FromResult(new ReservationResult(false, null, "limit_exceeded", false));
            var id = Guid.NewGuid();
            Reserved[featureKey] = Reserved.GetValueOrDefault(featureKey) + quantity;
            Reservations[id] = (featureKey, quantity, "active", idempotencyKey);
            _reserveKeys[idempotencyKey] = id;
            return Task.FromResult(new ReservationResult(true, new UsageReservation { Id = id, FeatureKey = featureKey, Quantity = quantity, Status = "active" }, null, false));
        }
    }

    public Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default)
    {
        if (UsageOutage is not null) throw UsageOutage;
        lock (_gate)
        {
            var r = Reservations[reservationId];
            if (r.Status == "committed") return Task.CompletedTask; // replay
            if (r.Status == "released") throw new BillingServiceException("released", 409, "reservation_released");
            Reserved[r.Feature] -= r.Quantity;
            Used[r.Feature] = Used.GetValueOrDefault(r.Feature) + actualQuantity;
            Reservations[reservationId] = r with { Status = "committed" };
            UnitUsage.Add((r.Feature, actualQuantity, r.Key));
        }
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default)
    {
        if (Outage is not null) throw Outage;
        lock (_gate)
        {
            var r = Reservations[reservationId];
            if (r.Status != "active") return Task.CompletedTask;
            Reserved[r.Feature] -= r.Quantity;
            Reservations[reservationId] = r with { Status = "released" };
        }
        return Task.CompletedTask;
    }

    /// <summary>Simulates the Nexa expiry sweeper releasing an active reservation.</summary>
    public void Expire(Guid reservationId) => ReleaseAsync(default!, reservationId).GetAwaiter().GetResult();

    public Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default)
    {
        if (UsageOutage is not null) throw UsageOutage;
        lock (_gate)
        {
            if (!_usageKeys.Add(idempotencyKey)) return Task.CompletedTask;
            Used[featureKey] = Used.GetValueOrDefault(featureKey) + quantity;
            UnitUsage.Add((featureKey, quantity, idempotencyKey));
        }
        return Task.CompletedTask;
    }

    public Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        if (Outage is not null) throw Outage;
        lock (_gate)
        {
            if (!Pricing.TryGetValue($"{request.Provider}/{request.Model}", out var price))
                return Task.FromResult(new AiReservationResult(false, null, ReservationReasons.ModelPricingMissing, false, 0, 0));
            var tokens = request.EstimatedInputTokens + request.EstimatedOutputTokens;
            var cost = (request.EstimatedInputTokens * price.In + request.EstimatedOutputTokens * price.Out) / 1_000_000m;
            if (_reserveKeys.TryGetValue(idempotencyKey, out var replay))
                return Task.FromResult(new AiReservationResult(true, new UsageReservation { Id = replay, Status = "active" }, null, true, tokens, cost));
            const string f = NextHireBillingFeatures.AiTokensMonthly;
            var included = Limits.GetValueOrDefault(f) - Used.GetValueOrDefault(f) - Reserved.GetValueOrDefault(f);
            if (included + AiCredits < tokens)
                return Task.FromResult(new AiReservationResult(false, null, AiCredits > 0 ? ReservationReasons.InsufficientBalance : ReservationReasons.LimitExceeded, false, tokens, cost));
            if (AiBudgetUsd is { } budget && AiCostUsed + cost > budget)
                return Task.FromResult(new AiReservationResult(false, null, ReservationReasons.AiBudgetExceeded, false, tokens, cost));
            var id = Guid.NewGuid();
            Reserved[f] = Reserved.GetValueOrDefault(f) + tokens;
            Reservations[id] = (f, tokens, "active", idempotencyKey);
            _reserveKeys[idempotencyKey] = id;
            return Task.FromResult(new AiReservationResult(true, new UsageReservation { Id = id, FeatureKey = f, Quantity = tokens, Status = "active" }, null, false, tokens, cost));
        }
    }

    public Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default)
    {
        Interlocked.Increment(ref UsageCalls);
        if (UsageOutage is not null) throw UsageOutage;
        lock (_gate)
        {
            var price = Pricing[$"{usage.Provider}/{usage.Model}"];
            // Nexa normalization: input includes cached (cached billed once, at its own weight); reasoning is part of output.
            var uncached = usage.InputTokens - usage.CachedInputTokens;
            var billable = uncached + usage.CachedInputTokens + usage.OutputTokens;
            var cost = (uncached * price.In + usage.CachedInputTokens * price.Cached + usage.OutputTokens * price.Out) / 1_000_000m;
            if (!_usageKeys.Add(idempotencyKey)) return Task.FromResult(new AiUsageRecorded(null, billable, cost));
            const string f = NextHireBillingFeatures.AiTokensMonthly;
            if (usage.ReservationId is { } rid)
            {
                var r = Reservations[rid];
                if (r.Status == "released") { _usageKeys.Remove(idempotencyKey); throw new BillingServiceException("released", 409, "reservation_released"); }
                if (r.Status == "active") Reserved[f] -= r.Quantity;
                Reservations[rid] = r with { Status = "committed" };
            }
            var included = Math.Max(0, Limits.GetValueOrDefault(f) - Used.GetValueOrDefault(f) - Reserved.GetValueOrDefault(f));
            var fromCredits = Math.Max(0, billable - included);
            AiCredits -= Math.Min(AiCredits, fromCredits);
            Used[f] = Used.GetValueOrDefault(f) + billable;
            AiCostUsed += cost;
            AiReports.Add(usage);
            return Task.FromResult(new AiUsageRecorded(Guid.NewGuid(), billable, cost));
        }
    }
}

/// <summary>Scripted provider: returns completions with the given usage, throws, or waits.</summary>
internal sealed class FakeChatInvoker : IChatInvoker
{
    public int Calls;
    public Func<ChatCompletionOptions, ChatCompletion>? Respond { get; set; }
    public Exception? Failure { get; set; }
    public TimeSpan Delay { get; set; }
    public List<ChatCompletionOptions> Options { get; } = new();

    public async Task<ChatCompletion> CompleteAsync(string deployment, IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        lock (Options) Options.Add(options);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        if (Failure is not null) throw Failure;
        return (Respond ?? (_ => Completion("ok", 100, 20)))(options);
    }

    public static ChatCompletion Completion(string text, int input, int output, int cached = 0, int reasoning = 0) =>
        OpenAIChatModelFactory.ChatCompletion(
            id: "cmpl-test",
            role: ChatMessageRole.Assistant,
            content: new ChatMessageContent(text),
            usage: OpenAIChatModelFactory.ChatTokenUsage(
                outputTokenCount: output,
                inputTokenCount: input,
                totalTokenCount: input + output,
                outputTokenDetails: OpenAIChatModelFactory.ChatOutputTokenUsageDetails(reasoningTokenCount: reasoning),
                inputTokenDetails: OpenAIChatModelFactory.ChatInputTokenUsageDetails(cachedTokenCount: cached)));

    public static ClientResultException ProviderError(int status) => new(new FakeResponse(status));

    private sealed class FakeResponse(int status) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => "error";
        public override Stream? ContentStream { get; set; } = new MemoryStream();
        public override BinaryData Content => BinaryData.FromString("{}");
        protected override PipelineResponseHeaders HeadersCore => throw new NotSupportedException();
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Content);
        public override void Dispose() { }
    }
}

/// <summary>Allows every boolean gate (the guard itself is covered by BillingGuardTests).</summary>
internal sealed class AllowAllGuard : IBillingGuard
{
    public List<string> Gates { get; } = new();
    public Task RequireFeatureAsync(Guid orgId, string featureKey, CancellationToken ct = default) { lock (Gates) Gates.Add(featureKey); return Task.CompletedTask; }
    public Task<bool> IsFeatureAllowedAsync(Guid orgId, string featureKey, CancellationToken ct = default) => Task.FromResult(true);
    public Task<T> WithCapacityAsync<T>(Guid orgId, string featureKey, long requested, Func<CancellationToken, Task<T>> action, CancellationToken ct = default) => action(ct);
    public Task ReportCapacityAsync(Guid orgId, string featureKey, CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class ScriptedOutcomes : IMessageOutcomeReader
{
    public string Outcome { get; set; } = "pending";
    public int Reads;
    public Task<(string Outcome, string? ProviderMessageId)> ReadAsync(string kind, string tenantId, string messageId, CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        return Task.FromResult((Outcome, (string?)(Outcome == "accepted" ? "SM-provider-id" : null)));
    }
}

internal sealed class MeteringFixture
{
    public Guid Org { get; } = Guid.NewGuid();
    public InMemoryMeteringStore Store { get; } = new();
    public FakeNexa Nexa { get; } = new();
    public FakeChatInvoker Provider { get; } = new();
    public AllowAllGuard Guard { get; } = new();
    public ScriptedOutcomes Outcomes { get; } = new();
    public BillingEnforcementOptions Enforcement { get; } = new() { Mode = BillingEnforcementMode.Enforced };
    public MeteringOptions Options { get; } = new() { Deployments = new(StringComparer.OrdinalIgnoreCase) { ["whatsapp-bot"] = "gpt-4o-mini" } };

    public MeteringFixture()
    {
        Nexa.Limits[NextHireBillingFeatures.AiTokensMonthly] = 5_000_000;
        Nexa.Limits[NextHireBillingFeatures.EmailMonthly] = 2000;
        Nexa.Limits[NextHireBillingFeatures.WhatsAppMonthly] = 500;
        Nexa.Limits[NextHireBillingFeatures.AutomationExecutionsMonthly] = 5000;
    }

    public IConfiguration Configuration { get; } = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["AzureOpenAI:ChatDeployment"] = "whatsapp-bot" }).Build();

    public MeteredChatClient Ai() => new(Configuration, Store, Nexa, new FixedContext(), Guard,
        new StaticOptions<BillingEnforcementOptions>(Enforcement), new StaticOptions<MeteringOptions>(Options), Provider, NullLogger<MeteredChatClient>.Instance);

    public ConsumptionMeter Meter() => new(Store, Nexa, new FixedContext(), new StaticOptions<BillingEnforcementOptions>(Enforcement),
        new StaticOptions<MeteringOptions>(Options), NullLogger<ConsumptionMeter>.Instance);

    public UsageReconciler Reconciler() => new(Store, Nexa, new FixedContext(), Outcomes, new StaticOptions<MeteringOptions>(Options), NullLogger<UsageReconciler>.Instance);

    public Task<ChatCompletion> Chat(string text = "hola", int maxOutput = 400, Guid? org = null, string op = "test.chat") =>
        Ai().CompleteAsync(new AiCall(org ?? Org, op, "agent-1"), [new UserChatMessage(text)], new ChatCompletionOptions { MaxOutputTokenCount = maxOutput });
}
