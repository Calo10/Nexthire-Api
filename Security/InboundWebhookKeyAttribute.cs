using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace nexthire_api.Security;

/// <summary>
/// Shared-key check for webhooks forwarded by the Nexa Messenger Function (header X-Nexa-Webhook-Key, SHA-256 hash configured in
/// Webhooks:InboundKeySha256). Inbound traffic can trigger paid work (AI replies, workflow executions) billed to an organization,
/// so production must configure the key. When the hash is not configured the request is accepted (legacy) and a warning is logged.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class InboundWebhookKeyAttribute : Attribute, IAsyncActionFilter
{
    public const string Header = "X-Nexa-Webhook-Key";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var expected = services.GetRequiredService<IConfiguration>()["Webhooks:InboundKeySha256"];
        if (string.IsNullOrWhiteSpace(expected))
        {
            services.GetRequiredService<ILogger<InboundWebhookKeyAttribute>>()
                .LogWarning("Inbound webhook accepted without a shared key (Webhooks:InboundKeySha256 is not configured).");
            await next();
            return;
        }

        var presented = context.HttpContext.Request.Headers[Header].ToString();
        var hash = Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(presented))).ToLowerInvariant());
        if (string.IsNullOrEmpty(presented) || !CryptographicOperations.FixedTimeEquals(hash, Encoding.UTF8.GetBytes(expected.Trim().ToLowerInvariant())))
        {
            context.Result = new UnauthorizedResult();
            return;
        }
        await next();
    }
}
