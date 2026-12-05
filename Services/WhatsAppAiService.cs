using nexthire_api.Billing.Metering;
using OpenAI.Chat;

namespace nexthire_api.Services;

/// <summary>Short chat replies (WhatsApp bot, lead fit scoring). Every call goes through the metered AI gateway.</summary>
public class WhatsAppAiService : IWhatsAppAiService
{
    private readonly IMeteredChatClient _ai;
    private readonly ILogger<WhatsAppAiService> _logger;

    public WhatsAppAiService(IMeteredChatClient ai, ILogger<WhatsAppAiService> logger)
    {
        _ai = ai;
        _logger = logger;
    }

    public async Task<string> GenerateReplyAsync(
        AiCall call,
        string systemPrompt,
        IReadOnlyList<ChatMessage> messages,
        string? modelOverride,
        CancellationToken cancellationToken)
    {
        var chatMessages = new List<ChatMessage> { new SystemChatMessage(systemPrompt) };
        chatMessages.AddRange(messages);

        var completion = await _ai.CompleteAsync(
            call with { Deployment = string.IsNullOrWhiteSpace(modelOverride) ? call.Deployment : modelOverride },
            chatMessages,
            new ChatCompletionOptions
            {
                MaxOutputTokenCount = 400,
                Temperature = 0.2f
            },
            cancellationToken);

        var content = completion.Content.FirstOrDefault()?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            _logger.LogWarning("Azure OpenAI returned empty content for WhatsApp reply.");
            return "Gracias por tu mensaje. Un reclutador te contactara pronto.";
        }

        return content;
    }
}
