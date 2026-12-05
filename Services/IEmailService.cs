namespace nexthire_api.Services;

public interface IEmailService
{
    /// <summary>System email (authentication, invitations, platform notices). Not billed to the organization.</summary>
    Task SendEmailAsync(string toEmail, string subject, string plainText, string html, CancellationToken cancellationToken = default);

    /// <summary>
    /// Email sent on behalf of an organization (candidate outreach, workflows, agents, HR notifications). Metered: one unit per recipient,
    /// reserved before submission and confirmed when the Messenger reports provider acceptance. Throws BillingDeniedException in
    /// Enforced mode when the monthly email allowance is exhausted.
    /// </summary>
    Task SendOrgEmailAsync(Guid orgId, string operation, string toEmail, string subject, string plainText, string html, CancellationToken cancellationToken = default);
    Task SendMagicLinkAsync(string toEmail, string magicLinkToken, CancellationToken cancellationToken = default);
    Task SendPasswordResetLinkAsync(string toEmail, string resetToken, CancellationToken cancellationToken = default);
}
