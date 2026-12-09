namespace nexthire_api.Billing;

/// <summary>
/// Catalog keys (short form, product prefix "nexthire." removed) that NextHire enforces. Keys only: limits, plan names and
/// values always come from Nexa Billing at runtime. No key here may be invented: each exists in the Nexa catalog
/// (Nexa-Api docs/billing/nexthire-feature-availability.md).
/// </summary>
public static class NextHireBillingFeatures
{
    // Capacity (NextHire counts, Nexa decides)
    public const string Seats = "users.recruiter.max";
    public const string ActiveJobs = "jobs.active.max";
    public const string Candidates = "candidates.total.max";
    public const string ActiveSourcingCampaigns = "sourcing.campaigns.active.max";
    public const string ActiveWorkflows = "automation.workflows.active.max";
    public const string EmailTemplates = "messaging.email_templates.max";

    // Boolean gates
    public const string AiAgents = "ai.agents.enabled";
    public const string Automation = "automation.enabled";
    public const string MetaIntegration = "sourcing.meta_integration.enabled";
    public const string ScreeningQuestions = "jobs.screening_questions.enabled";

    // Consumption (Phase 4: abstractions only, not enforced yet)
    public const string AiTokensMonthly = "ai.tokens.monthly";
    public const string EmailMonthly = "messaging.email.monthly";
    public const string WhatsAppMonthly = "messaging.whatsapp.monthly";
    public const string AutomationExecutionsMonthly = "automation.executions.monthly";

    /// <summary>Capacity features NextHire can count today (reconciliation and usage endpoints).</summary>
    public static readonly IReadOnlyList<string> CountedCapacities =
        [Seats, ActiveJobs, Candidates, ActiveSourcingCampaigns, ActiveWorkflows, EmailTemplates];

    /// <summary>Job statuses that consume an active-job slot (status is free text; compared case-insensitively).</summary>
    public static bool IsActiveJobStatus(string? status) =>
        status is not null && (status.Trim().Equals("open", StringComparison.OrdinalIgnoreCase) || status.Trim().Equals("active", StringComparison.OrdinalIgnoreCase));

    public static bool IsActiveCampaignStatus(string? status) =>
        status is not null && status.Trim().Equals("active", StringComparison.OrdinalIgnoreCase);
}
