namespace nexthire_api.Billing.Metering;

/// <summary>Section "BillingMetering". Commercial values (allowances, prices, budgets) are NOT here: they come from Nexa's catalog.</summary>
public sealed class MeteringOptions
{
    public const string SectionName = "BillingMetering";

    /// <summary>Provider id used for pricing lookups in Nexa (ai_model_pricing.provider).</summary>
    public string AiProvider { get; set; } = "azure-openai";

    /// <summary>
    /// Deployment → underlying model, used to resolve Nexa's model pricing (provider + model + deployment).
    /// A deployment missing here is metered with the deployment name as model; in Enforced mode Nexa refuses it if no pricing exists.
    /// </summary>
    public Dictionary<string, string> Deployments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Output cap applied when a caller does not set one (the reservation always matches the cap sent to the provider).</summary>
    public int DefaultMaxOutputTokens { get; set; } = 1000;

    /// <summary>Hard ceiling for any single call's output tokens.</summary>
    public int MaxOutputTokensCap { get; set; } = 8000;

    /// <summary>Conservative characters-per-token ratio for the input estimate (an upper bound; actual tokens are what gets billed).</summary>
    public double CharsPerTokenEstimate { get; set; } = 3.0;

    public int AiReservationTtlSeconds { get; set; } = 900;
    public int MessageReservationTtlSeconds { get; set; } = 7200;
    public int ExecutionReservationTtlSeconds { get; set; } = 900;

    /// <summary>Reconciler cadence and limits.</summary>
    public int ReconcileIntervalSeconds { get; set; } = 30;
    public int MaxReconcileAttempts { get; set; } = 30;
    public int StaleInFlightMinutes { get; set; } = 15;
    public int MessageAcceptanceTimeoutHours { get; set; } = 24;
}
