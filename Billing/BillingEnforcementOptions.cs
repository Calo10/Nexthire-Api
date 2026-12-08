namespace nexthire_api.Billing;

/// <summary>
/// Rollout of billing enforcement. Disabled: no billing calls (legacy behaviour). ObserveOnly: decisions are evaluated, logged
/// and measured but never block. Enforced: denials block the operation.
/// The mode comes from configuration only; no request parameter or header can change it.
/// </summary>
public enum BillingEnforcementMode
{
    Disabled = 0,
    ObserveOnly = 1,
    Enforced = 2,
}

/// <summary>Section "BillingEnforcement".</summary>
public sealed class BillingEnforcementOptions
{
    public const string SectionName = "BillingEnforcement";

    /// <summary>Global mode. Defaults to Disabled; production must be switched explicitly (never automatically).</summary>
    public BillingEnforcementMode Mode { get; set; } = BillingEnforcementMode.Disabled;

    /// <summary>Optional per-feature mode (short key → mode) for gradual rollout, e.g. { "jobs.active.max": "ObserveOnly" }.</summary>
    public Dictionary<string, BillingEnforcementMode> Features { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Restricted access (past due after grace, unpaid, paused): when true (default, conservative) every gated paid operation is
    /// blocked locally from the access state even before asking for a decision. Reads and exports are never gated.
    /// </summary>
    public bool BlockPaidOperationsWhenRestricted { get; set; } = true;

    /// <summary>Pending invitations hold a seat until accepted or revoked (prevents inviting more people than the plan allows).</summary>
    public bool CountPendingInvitesAsSeats { get; set; } = true;

    /// <summary>Max wait for the per-organization capacity lock.</summary>
    public int CapacityLockTimeoutSeconds { get; set; } = 15;

    /// <summary>Where customers manage their subscription (Nexa billing portal). Returned with denials and upgrade options.</summary>
    public string? ManageSubscriptionUrl { get; set; }

    public BillingEnforcementMode ModeFor(string featureKey) =>
        Mode == BillingEnforcementMode.Disabled
            ? BillingEnforcementMode.Disabled
            : Features.TryGetValue(featureKey, out var m) ? m : Mode;
}
