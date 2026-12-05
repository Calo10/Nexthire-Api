using System.ClientModel;
using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using OpenAI.Chat;

namespace nexthire_api.Billing.Metering;

/// <summary>Who is paying for an AI call and why. The organization id must come from a trusted source (token claims or the owning record).</summary>
public sealed record AiCall(Guid OrgId, string Operation, string? AgentId = null, string? GateFeature = null, string? Deployment = null);

/// <summary>
/// The only way NextHire calls Azure OpenAI chat models. Every invocation is metered with the provider-reported usage:
/// gate (ai.enabled + optional feature) → estimate upper bound → reserve tokens and cost in Nexa → invoke with the same output cap →
/// record actual usage (confirms the reservation, releases the rest). Usage is stored durably before and after each Nexa call so a
/// failure to confirm is retried by the reconciler and never lost.
/// </summary>
public interface IMeteredChatClient
{
    Task<ChatCompletion> CompleteAsync(AiCall call, IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct = default);

    /// <summary>
    /// Meters any other provider invocation (e.g. image generation). <paramref name="invoke"/> returns the result and the provider-reported
    /// usage (null when the provider reports none: the record is then kept unresolved for operators instead of guessing).
    /// </summary>
    Task<T> InvokeAsync<T>(AiCall call, string deployment, long estimatedInputTokens, long estimatedOutputTokens,
        Func<CancellationToken, Task<(T Result, ProviderUsage? Usage)>> invoke, CancellationToken ct = default);
}

/// <summary>Provider-reported token usage. Input includes cached; output includes reasoning.</summary>
public sealed record ProviderUsage(long InputTokens, long OutputTokens, long CachedInputTokens, long? ReasoningTokens)
{
    public static ProviderUsage? From(ChatTokenUsage? usage) => usage is null ? null : new(usage.InputTokenCount, usage.OutputTokenCount,
        usage.InputTokenDetails?.CachedTokenCount ?? 0, usage.OutputTokenDetails?.ReasoningTokenCount);
}

public sealed class MeteredChatClient : IMeteredChatClient
{
    private readonly IConfiguration _configuration;
    private readonly IMeteringStore _store;
    private readonly IBillingClient _billing;
    private readonly IBillingContext _context;
    private readonly IBillingGuard _guard;
    private readonly IOptionsMonitor<BillingEnforcementOptions> _enforcement;
    private readonly IOptionsMonitor<MeteringOptions> _options;
    private readonly IChatInvoker _invoker;
    private readonly ILogger<MeteredChatClient> _logger;

    public MeteredChatClient(IConfiguration configuration, IMeteringStore store, IBillingClient billing, IBillingContext context, IBillingGuard guard,
        IOptionsMonitor<BillingEnforcementOptions> enforcement, IOptionsMonitor<MeteringOptions> options, IChatInvoker invoker,
        ILogger<MeteredChatClient> logger)
    {
        _configuration = configuration;
        _store = store;
        _billing = billing;
        _context = context;
        _guard = guard;
        _enforcement = enforcement;
        _options = options;
        _invoker = invoker;
        _logger = logger;
    }

    public async Task<ChatCompletion> CompleteAsync(AiCall call, IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct = default)
    {
        var deployment = call.Deployment
            ?? _configuration["AzureOpenAI:ChatDeployment"]
            ?? _configuration["AzureOpenAI:Deployment"]
            ?? "gpt-4o-mini";
        var opts = _options.CurrentValue;
        // The provider output limit always equals the reserved output estimate.
        var maxOutput = Math.Clamp(options.MaxOutputTokenCount ?? opts.DefaultMaxOutputTokens, 1, opts.MaxOutputTokensCap);
        options.MaxOutputTokenCount = maxOutput;
        return await InvokeAsync(call, deployment, EstimateInputTokens(messages, opts.CharsPerTokenEstimate), maxOutput, async token =>
        {
            var completion = await _invoker.CompleteAsync(deployment, messages, options, token);
            return (completion, ProviderUsage.From(completion.Usage));
        }, ct);
    }

    public async Task<T> InvokeAsync<T>(AiCall call, string deployment, long estimatedInputTokens, long estimatedOutputTokens,
        Func<CancellationToken, Task<(T Result, ProviderUsage? Usage)>> invoke, CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        var mode = _enforcement.CurrentValue.ModeFor(NextHireBillingFeatures.AiTokensMonthly);
        if (mode == BillingEnforcementMode.Disabled)
            return (await invoke(ct)).Result;

        if (call.OrgId == Guid.Empty) throw new ArgumentException("A trusted organization id is required for AI metering.", nameof(call));
        await _guard.RequireFeatureAsync(call.OrgId, "ai.enabled", ct);
        if (call.GateFeature is not null) await _guard.RequireFeatureAsync(call.OrgId, call.GateFeature, ct);

        var billing = _context.For(call.OrgId);
        var model = opts.Deployments.TryGetValue(deployment, out var m) && !string.IsNullOrWhiteSpace(m) ? m : deployment;
        var record = new MeterRecord
        {
            Id = Guid.NewGuid(), OrgId = call.OrgId, Product = billing.Product, Kind = MeterKinds.Ai, FeatureKey = NextHireBillingFeatures.AiTokensMonthly,
            Operation = call.Operation, AgentId = call.AgentId, Mode = mode.ToString(),
            Status = mode == BillingEnforcementMode.Enforced ? MeterStatuses.Reserving : MeterStatuses.Invoking,
            Provider = opts.AiProvider, Model = model, Deployment = deployment, Quantity = 0,
            EstimatedInputTokens = Math.Max(1, estimatedInputTokens), EstimatedOutputTokens = Math.Max(1, estimatedOutputTokens),
            CorrelationId = billing.CorrelationId,
        };
        // Each provider invocation is its own unit: a genuinely repeated call is additional consumption.
        record.OperationKey = $"ai:{record.Id:N}";
        await _store.CreateAsync(record, ct);

        if (mode == BillingEnforcementMode.Enforced)
            await ReserveAsync(record, billing, ct);

        T result;
        ProviderUsage? usage;
        try
        {
            if (mode == BillingEnforcementMode.Enforced)
            {
                record.Status = MeterStatuses.Invoking;
                await _store.UpdateAsync(record, ct);
            }
            (result, usage) = await invoke(ct);
        }
        catch (ClientResultException ex) when (ex.Status is >= 400 and < 600)
        {
            // The provider answered with an error: no completion tokens were produced for this request.
            record.LastError = $"provider_error:{ex.Status}";
            await SettleWithoutUsageAsync(record, mode, ct);
            throw;
        }
        catch (ProviderRejectedException ex)
        {
            record.LastError = $"provider_error:{ex.StatusCode}";
            await SettleWithoutUsageAsync(record, mode, ct);
            throw;
        }
        catch (Exception ex)
        {
            // Timeout / cancellation / transport failure after sending: the provider may have processed the prompt. The record stays
            // unresolved for operators (never estimated into the customer's usage), and the reservation is returned.
            record.LastError = $"uncertain:{ex.GetType().Name}";
            if (mode == BillingEnforcementMode.Enforced && record.ReservationId is not null)
                await MeterSettlement.ReleaseAsync(_store, _billing, _context, record, _logger, CancellationToken.None);
            record.Status = MeterStatuses.Unresolved;
            await _store.UpdateAsync(record, CancellationToken.None);
            throw;
        }

        await RecordActualAsync(record, usage, mode);
        return result;
    }

    private async Task ReserveAsync(MeterRecord record, BillingCallContext billing, CancellationToken ct)
    {
        AiReservationResult result;
        try
        {
            result = await _billing.ReserveAiAsync(billing, new AiReserveRequest(record.Provider!, record.Model!, record.Deployment,
                record.EstimatedInputTokens!.Value, record.EstimatedOutputTokens!.Value, record.Operation, record.AgentId,
                _options.CurrentValue.AiReservationTtlSeconds), $"nh:{record.Id:N}:reserve", ct);
        }
        catch (BillingServiceException ex)
        {
            record.Status = MeterStatuses.Blocked;
            record.LastError = $"billing_unavailable:{ex.StatusCode}:{ex.ErrorCode}";
            await _store.UpdateAsync(record, CancellationToken.None);
            // Fail closed in Enforced: a paid AI call is never made without a reservation.
            var code = ex.StatusCode == 403 ? BillingErrorCodes.FromDecision(ex.ErrorCode ?? "no_access", FeatureTypes.Consumption, record.FeatureKey) : BillingErrorCodes.ServiceUnavailable;
            throw new BillingDeniedException(Denial(billing, record, code, ex.ErrorCode));
        }

        if (!result.Success)
        {
            record.Status = MeterStatuses.Blocked;
            record.LastError = result.Reason;
            await _store.UpdateAsync(record, CancellationToken.None);
            var code = result.Reason switch
            {
                ReservationReasons.ModelPricingMissing => BillingErrorCodes.FeatureUnavailable, // no price → no paid call
                // Allowance, credits or internal budget: one customer-safe code; internal budgets are never exposed.
                ReservationReasons.LimitExceeded or ReservationReasons.InsufficientBalance or ReservationReasons.AiBudgetExceeded => BillingErrorCodes.AiTokensExhausted,
                // no_access (no subscription), access_restricted, feature_not_included...
                _ => BillingErrorCodes.FromDecision(result.Reason ?? "no_access", FeatureTypes.Consumption, record.FeatureKey),
            };
            BillingTelemetry.Decision(billing.Product, record.FeatureKey, "denied", code);
            _logger.LogInformation("AI call {Operation} for org {OrgId} refused by billing: {Reason}", record.Operation, record.OrgId, result.Reason);
            throw new BillingDeniedException(Denial(billing, record, code, result.Reason));
        }

        record.Status = MeterStatuses.Reserved;
        record.ReservationId = result.Reservation?.Id;
        await _store.UpdateAsync(record, ct);
    }

    private async Task SettleWithoutUsageAsync(MeterRecord record, BillingEnforcementMode mode, CancellationToken ct)
    {
        if (mode == BillingEnforcementMode.Enforced)
            await MeterSettlement.ReleaseAsync(_store, _billing, _context, record, _logger, CancellationToken.None);
        else
        {
            record.Status = MeterStatuses.Released;
            await _store.UpdateAsync(record, CancellationToken.None);
        }
    }

    private async Task RecordActualAsync(MeterRecord record, ProviderUsage? usage, BillingEnforcementMode mode)
    {
        if (usage is null)
        {
            // The provider did not report usage: never invent it. Keep the record for operators; the reservation is returned.
            record.LastError = "provider_usage_missing";
            if (mode == BillingEnforcementMode.Enforced)
                await MeterSettlement.ReleaseAsync(_store, _billing, _context, record, _logger, CancellationToken.None);
            record.Status = MeterStatuses.Unresolved;
            await _store.UpdateAsync(record, CancellationToken.None);
            return;
        }
        record.InputTokens = usage.InputTokens;
        record.OutputTokens = usage.OutputTokens;
        record.CachedInputTokens = Math.Min(usage.CachedInputTokens, usage.InputTokens);
        // Informational: providers already include reasoning tokens in the output count; Nexa never adds them again.
        record.ReasoningTokens = usage.ReasoningTokens;

        if (mode != BillingEnforcementMode.Enforced)
        {
            // ObserveOnly: recorded locally (visible to operators), never sent to Nexa: no allowance, credits or budget are consumed.
            record.Status = MeterStatuses.Observed;
            await _store.UpdateAsync(record, CancellationToken.None);
            return;
        }

        record.Status = MeterStatuses.PendingConfirmation;
        await _store.UpdateAsync(record, CancellationToken.None);
        await AiSettlement.ConfirmAsync(_store, _billing, _context, record, _logger, CancellationToken.None);
    }

    public static long EstimateInputTokens(IReadOnlyList<ChatMessage> messages, double charsPerToken)
    {
        long chars = 0;
        foreach (var message in messages)
            foreach (var part in message.Content)
                chars += part.Text?.Length ?? 0;
        var ratio = charsPerToken <= 0 ? 3.0 : charsPerToken;
        // Upper bound: characters / ratio, plus per-message framing overhead.
        return Math.Max(1, (long)Math.Ceiling(chars / ratio) + 8L * messages.Count + 16);
    }

    private static BillingDenial Denial(BillingCallContext billing, MeterRecord r, string code, string? reason) =>
        new(code, BillingGuard.MessageFor(code), billing.Product, r.FeatureKey, null, null, r.EstimatedInputTokens + r.EstimatedOutputTokens, null,
            BillingErrorCodes.IsUpgradeEligible(code), billing.CorrelationId, reason);
}

internal static class AiSettlement
{
    public static async Task ConfirmAsync(IMeteringStore store, IBillingClient client, IBillingContext context, MeterRecord r, ILogger logger, CancellationToken ct)
    {
        var call = context.For(r.OrgId) with { CorrelationId = r.CorrelationId ?? context.For(r.OrgId).CorrelationId };
        try
        {
            AiUsageRecorded recorded;
            try
            {
                recorded = await client.RecordAiUsageAsync(call, Report(r, r.ReservationId), $"nh:{r.Id:N}:usage", ct);
            }
            catch (BillingServiceException ex) when (ex.StatusCode == 409 && r.ReservationId is not null)
            {
                // Reservation released meanwhile (expired before confirmation): the tokens were still consumed → record directly.
                recorded = await client.RecordAiUsageAsync(call, Report(r, null), $"nh:{r.Id:N}:usage-direct", ct);
            }
            r.BillableTokens = recorded.BillableTokens;
            r.EstimatedCost = recorded.EstimatedCost;
            r.Quantity = recorded.BillableTokens;
            r.Status = MeterStatuses.Confirmed;
            r.LastError = null;
            r.NextAttemptAt = null;
        }
        catch (BillingServiceException ex)
        {
            r.Status = MeterStatuses.PendingConfirmation;
            r.Attempts++;
            r.LastError = $"confirm_failed:{ex.StatusCode}:{ex.ErrorCode}";
            r.NextAttemptAt = DateTimeOffset.UtcNow + MeterSettlement.Backoff(r.Attempts);
            logger.LogWarning("AI usage confirmation {RecordId} failed ({Status} {Code}); queued for reconciliation.", r.Id, ex.StatusCode, ex.ErrorCode);
        }
        await store.UpdateAsync(r, CancellationToken.None);
    }

    private static AiUsageReport Report(MeterRecord r, Guid? reservationId) => new(reservationId, r.Provider!, r.Model!, r.Deployment,
        r.InputTokens ?? 0, r.OutputTokens ?? 0, Math.Min(r.CachedInputTokens ?? 0, r.InputTokens ?? 0), r.ReasoningTokens, r.Operation, r.AgentId, r.CreatedAt);
}

/// <summary>Raw Azure OpenAI chat invocation (one per call; seam for tests).</summary>
public interface IChatInvoker
{
    Task<ChatCompletion> CompleteAsync(string deployment, IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct);
}

public sealed class AzureOpenAiChatInvoker : IChatInvoker
{
    private readonly IConfiguration _configuration;
    public AzureOpenAiChatInvoker(IConfiguration configuration) => _configuration = configuration;

    public async Task<ChatCompletion> CompleteAsync(string deployment, IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct)
    {
        var apiKey = _configuration["AzureOpenAI:ApiKey"] ?? _configuration["AzureOpenAI:ChatApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("AzureOpenAI configuration is missing.");
        var client = new AzureOpenAIClient(ResolveResourceUri(), new AzureKeyCredential(apiKey));
        var response = await client.GetChatClient(deployment).CompleteChatAsync(messages, options, ct);
        return response.Value;
    }

    private Uri ResolveResourceUri()
    {
        var chatResource = _configuration["AzureOpenAI:ChatResource"]?.Trim();
        if (!string.IsNullOrEmpty(chatResource)) return new Uri(chatResource.TrimEnd('/') + "/");
        var endpoint = _configuration["AzureOpenAI:Endpoint"]?.Trim();
        if (!string.IsNullOrEmpty(endpoint))
        {
            var uri = new Uri(endpoint);
            return new Uri($"{uri.Scheme}://{uri.Authority}/");
        }
        var resource = _configuration["AzureOpenAI:Resource"]?.Trim();
        if (!string.IsNullOrEmpty(resource)) return new Uri(resource.TrimEnd('/') + "/");
        throw new InvalidOperationException("AzureOpenAI configuration is missing.");
    }
}

/// <summary>A provider HTTP call (outside the OpenAI SDK) answered with an error status: nothing was produced or billed.</summary>
public sealed class ProviderRejectedException : Exception
{
    public int StatusCode { get; }
    public ProviderRejectedException(int statusCode, string message) : base(message) => StatusCode = statusCode;
}
