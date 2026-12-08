using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using nexthire_api.DTOs;
using nexthire_api.Services;

namespace nexthire_api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/email")]
public class EmailController : ControllerBase
{
    private readonly IEmailService _emailService;
    private readonly ILogger<EmailController> _logger;

    public EmailController(IEmailService emailService, ILogger<EmailController> logger)
    {
        _emailService = emailService;
        _logger = logger;
    }

    [HttpPost("send")]
    public async Task<IActionResult> Send([FromBody] SendEmailRequestDto request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        try
        {
            // Billed to the caller's organization (from the validated token, never from the request body).
            if (!Guid.TryParse(User.FindFirst("nexa_org_id")?.Value, out var orgId) || orgId == Guid.Empty)
                return Unauthorized(new { message = "Missing org context. Login again." });
            await _emailService.SendOrgEmailAsync(
                orgId,
                "email.manual",
                request.ToEmail,
                request.Subject,
                request.PlainText,
                request.Html,
                cancellationToken);

            return Ok(new { message = "Email sent successfully" });
        }
        catch (Exception ex) when (ex is not Nexa.Billing.Client.BillingDeniedException)
        {
            _logger.LogError(ex, "Failed to send email via /v1/email/send endpoint");
            return StatusCode(500, new { error = "Failed to send email" });
        }
    }
}
