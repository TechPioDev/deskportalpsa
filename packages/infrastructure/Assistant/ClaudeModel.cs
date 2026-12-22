using System.Net;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Desk.Application.Assistant;
using Desk.Application.Common;
using Desk.Domain.Assistant;

namespace Desk.Infrastructure.Assistant;

/// <summary>
/// Anthropic Claude through the official C# SDK (the <c>Anthropic</c> package).
///
/// The key is the tenant's own and is passed in code on every call. The SDK then reads nothing from
/// the machine: no ANTHROPIC_API_KEY, no profile, no base-address variable. One server can hold many
/// tenants' keys and must never fall back to a key or an address it happens to find lying around.
///
/// Thinking is always on for the current Opus models and cannot be switched off; how hard the model
/// thinks is set by effort. Medium suits a technician waiting for an answer about one ticket.
/// Server-side fallback is on: if a model declines for a policy reason, the API retries on the
/// model's own default substitute instead of returning nothing.
/// </summary>
public sealed class ClaudeModel(HttpClient http) : IAssistantModel
{
    /// <summary>The only address the key is ever sent to.</summary>
    public const string ApiBase = "https://api.anthropic.com";

    /// <summary>
    /// Room for thinking as well as the answer: max_tokens covers both, and the answers themselves
    /// are short. Too low and a hard question ends in thinking with no text.
    /// </summary>
    public const int MaxTokens = 16000;

    public string Provider => AssistantProviders.Claude;

    public async Task<string> CompleteAsync(
        string apiKey, string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        // Not disposed: disposing the SDK client also disposes the HttpClient it was given, which
        // belongs to the HttpClientFactory. With a plain key the client holds nothing else.
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = apiKey,
            BaseUrl = ApiBase,
            HttpClient = http,
            MaxRetries = 1,
        });

        var request = new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            System = systemPrompt,
            Messages = [new BetaUserMessageParam(userPrompt)],
            OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
        };

        BetaMessage reply;
        try
        {
            reply = await client.Beta.Messages.Create(request, ct);
        }
        catch (AnthropicApiException e)
        {
            // Say which half is wrong: a rejected key is an administrator's job, a rate limit or a
            // busy service is a matter of waiting.
            throw new ValidationFailedException(e switch
            {
                AnthropicUnauthorizedException or AnthropicForbiddenException =>
                    "Anthropic rejected the API key. Check it in Assistant settings.",
                AnthropicPaymentRequiredException =>
                    "Anthropic refused the request for billing reasons. Check the account's credit in the Claude Console.",
                AnthropicRateLimitException =>
                    "Anthropic is rate-limiting this key right now. Try again in a moment.",
                AnthropicOverloadedException or AnthropicServiceUnavailableException or Anthropic5xxException =>
                    "Claude is busy right now. Try again in a moment.",
                AnthropicNotFoundException =>
                    $"Anthropic does not know the model \"{model}\". Check the model name in Assistant settings.",
                AnthropicBadRequestException =>
                    $"Anthropic rejected the request{Detail(e)}",
                _ => $"The assistant failed ({(int)e.StatusCode}){Detail(e)}",
            });
        }
        catch (Exception e) when (e is AnthropicIOException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ValidationFailedException("The assistant could not be reached. Try again shortly.");
        }

        // A refusal is an answer of a kind, not a crash: say so plainly rather than show half a reply.
        if (reply.StopReason == BetaStopReason.Refusal)
            throw new ValidationFailedException("Claude declined to answer this one. Try rewording the question.");

        var text = string.Concat(reply.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        return string.IsNullOrWhiteSpace(text)
            ? throw new ValidationFailedException("The assistant returned nothing for this ticket.")
            : text.Trim();
    }

    private static string Detail(AnthropicApiException e)
        => e.ApiMessage is { Length: > 0 } m ? $": {m}" : ".";
}
