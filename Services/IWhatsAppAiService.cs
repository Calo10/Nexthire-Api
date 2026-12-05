using nexthire_api.Billing.Metering;
using OpenAI.Chat;

namespace nexthire_api.Services;

public interface IWhatsAppAiService
{
    /// <summary>Generates a reply with Azure OpenAI. <paramref name="call"/> identifies the paying organization (metered per invocation).</summary>
    Task<string> GenerateReplyAsync(
        AiCall call,
        string systemPrompt,
        IReadOnlyList<ChatMessage> messages,
        string? modelOverride,
        CancellationToken cancellationToken);
}
