using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nexa.Billing.Client;

namespace nexthire_api.Billing;

/// <summary>Correlation id of the current request: incoming X-Correlation-Id (sanitized) or the ASP.NET trace identifier.</summary>
public sealed partial class HttpCorrelationIdAccessor : ICorrelationIdAccessor
{
    public const string Header = "X-Correlation-Id";
    private readonly IHttpContextAccessor _http;

    public HttpCorrelationIdAccessor(IHttpContextAccessor http) => _http = http;

    public string? CorrelationId
    {
        get
        {
            var ctx = _http.HttpContext;
            if (ctx is null) return null;
            var incoming = ctx.Request.Headers[Header].ToString();
            return !string.IsNullOrEmpty(incoming) && Safe().IsMatch(incoming) ? incoming : ctx.TraceIdentifier;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex Safe();
}

/// <summary>Maps billing denials to the standard error contract. Registered globally.</summary>
public sealed class BillingDeniedExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingDeniedException ex) return;
        context.Result = ToResult(ex.Denial);
        context.ExceptionHandled = true;
    }

    public static int StatusFor(string code) => code switch
    {
        BillingErrorCodes.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
        BillingErrorCodes.SubscriptionSuspended or BillingErrorCodes.FeatureUnavailable => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status402PaymentRequired,
    };

    public static ObjectResult ToResult(BillingDenial d)
    {
        var result = new ObjectResult(new
        {
            // "message" kept at the top level for existing clients that display it.
            message = d.Message,
            error = new
            {
                code = d.Code,
                message = d.Message,
                product = d.Product,
                featureKey = d.FeatureKey,
                usage = d.Usage,
                limit = d.Limit,
                requested = d.Requested,
                remaining = d.Remaining,
                upgradeEligible = d.UpgradeEligible,
            },
            correlationId = d.CorrelationId,
        })
        { StatusCode = StatusFor(d.Code) };
        return result;
    }
}
