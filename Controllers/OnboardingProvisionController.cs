using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using nexthire_api.DTOs;
using nexthire_api.Services;

namespace nexthire_api.Controllers;

/// <summary>
/// Trial / public registration: provisions org + admin in Nexa (no prior login).
/// </summary>
[ApiController]
[Route("api/onboarding")]
[AllowAnonymous]
public class OnboardingProvisionController : ControllerBase
{
    private readonly IOrgProvisioningService _provisioning;
    private readonly ILogger<OnboardingProvisionController> _logger;
    private readonly nexthire_api.Billing.ITrialStarter? _trials;

    public OnboardingProvisionController(
        IOrgProvisioningService provisioning,
        ILogger<OnboardingProvisionController> logger,
        nexthire_api.Billing.ITrialStarter? trials = null)
    {
        _trials = trials;
        _provisioning = provisioning;
        _logger = logger;
    }

    /// <summary>
    /// Creates organization and admin user in Nexa via server-side provisioning key.
    /// </summary>
    [HttpPost("provision")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(PublicRegistrationRateLimit.PolicyName)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProvisionOrganizationResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ProvisionOrganizationResponseDto>> Provision(
        [FromBody] ProvisionOrganizationRequestDto request,
        CancellationToken cancellationToken)
    {
        // Public self-service registration can be switched off (Registration:PublicEnabled=false) while administrator-driven onboarding,
        // invitations and password setup keep working: those never go through this anonymous endpoint.
        if (!HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetValue("Registration:PublicEnabled", true))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "registration_disabled", message = "Self-service registration is currently closed. Contact your account manager to get access." });
        try
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var result = await _provisioning.ProvisionAsync(request, cancellationToken);
            // Only a NEW organization with a NEW admin can ask for the free trial (an existing account re-registering cannot reset it).
            if (_trials is not null && result.AdminUserCreated && result.OrganizationId != Guid.Empty
                && Guid.TryParse(result.AdminUserId.ToString(), out var newAdmin) && newAdmin != Guid.Empty)
            {
                var newOrg = result.OrganizationId;
                try { await _trials.RecordRequestAsync(newOrg, newAdmin, cancellationToken); }
                catch (Exception ex) { _logger.LogWarning(ex, "Trial request for org {OrgId} could not be recorded", newOrg); }
            }
            return CreatedAtAction(nameof(Provision), new { id = result.OrganizationId }, result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Provisioning configuration error");
            return StatusCode(503, new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error provisioning organization");
            return StatusCode(500, new { message = "An error occurred while creating your organization." });
        }
    }
}

/// <summary>Per-client-address limit on anonymous sign-ups (RateLimits:PublicRegistration:PerHour, default 20).</summary>
public static class PublicRegistrationRateLimit
{
    public const string PolicyName = "public-registration";
}
