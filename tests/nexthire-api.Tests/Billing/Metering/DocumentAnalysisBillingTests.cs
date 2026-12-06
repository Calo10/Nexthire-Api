using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using Xunit;

namespace nexthire_api.Tests.Billing.Metering;

/// <summary>Resume analysis is metered inside the Documents function (not here): its 402 becomes the standard billing denial.</summary>
public class DocumentAnalysisBillingTests
{
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    [Fact]
    public async Task Documents_function_402_maps_to_billing_denied_with_its_code()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.PaymentRequired,
            "{\"error\":\"billing_restricted\",\"code\":\"BILLING_AI_TOKENS_EXHAUSTED\",\"status\":\"billing_restricted\"}");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Documents:BaseUrl"] = "https://docs.test/api/NextHire/" }).Build();
        var svc = new nexthire_api.Services.DocumentService(new Factory(handler), config, NullLogger<nexthire_api.Services.DocumentService>.Instance);

        var act = () => svc.GetResumeAnalysisAsync(Guid.NewGuid(), Guid.NewGuid(), default);

        var denial = (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial;
        (denial.Code, denial.UpgradeEligible, denial.NexaReason).Should().Be((BillingErrorCodes.AiTokensExhausted, true, "documents_function"));
        handler.Requests.Should().HaveCount(1, "no retry: the Documents function already decided");
    }
}
