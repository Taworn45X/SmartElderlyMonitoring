using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EdgeAIConfig_01.Services;

/// <summary>
/// Sends push messages via LINE Messaging API.
/// POST https://api.line.me/v2/bot/message/push
/// Token priority: LINE_CHANNEL_ACCESS_TOKEN env var -> config channel_access_token.
/// Target priority: LINE_TARGET_ID env var -> config target_id.
/// </summary>
public sealed class LineMessagingService(
    IHttpClientFactory httpClientFactory,
    IConfigService configService,
    ILogger<LineMessagingService> logger)
    : ILineMessagingService
{
    private const string PushApiUrl = "https://api.line.me/v2/bot/message/push";

    public async Task<bool> SendAsync(string message, string? imageUrl = null, CancellationToken ct = default)
    {
        var (token, targetId) = await ResolveCredentialsAsync(ct);

        if (string.IsNullOrWhiteSpace(token))
        {
            logger.LogWarning("LINE push skipped -- channel_access_token not set (LINE_CHANNEL_ACCESS_TOKEN env var or config)");
            return false;
        }
        if (string.IsNullOrWhiteSpace(targetId))
        {
            logger.LogWarning("LINE push skipped -- target_id not set (LINE_TARGET_ID env var or config)");
            return false;
        }

        var messageList = new List<object> { new { type = "text", text = message } };
        if (!string.IsNullOrWhiteSpace(imageUrl))
        {
            messageList.Add(new
            {
                type = "image",
                originalContentUrl = imageUrl,
                previewImageUrl = imageUrl
            });
        }

        var payload = new
        {
            to       = targetId,
            messages = messageList.ToArray()
        };

        using var http = httpClientFactory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var json    = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            var response = await http.PostAsync(PushApiUrl, content, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("LINE push sent to {Target}", targetId[..Math.Min(6, targetId.Length)] + "...");
                return true;
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            logger.LogWarning("LINE Messaging API returned {Status}: {Body}", (int)response.StatusCode, body);
            return false;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "LINE Messaging API HTTP request failed");
            return false;
        }
    }

    private async Task<(string token, string targetId)> ResolveCredentialsAsync(CancellationToken ct)
    {
        var envToken    = Environment.GetEnvironmentVariable("LINE_CHANNEL_ACCESS_TOKEN") ?? "";
        var envTargetId = Environment.GetEnvironmentVariable("LINE_TARGET_ID") ?? "";

        if (!string.IsNullOrWhiteSpace(envToken) && !string.IsNullOrWhiteSpace(envTargetId))
            return (envToken, envTargetId);

        var config = await configService.GetAsync(ct).ConfigureAwait(false);
        var ln     = config.LineNotifications;
        return (
            !string.IsNullOrWhiteSpace(envToken)    ? envToken    : ln.ChannelAccessToken,
            !string.IsNullOrWhiteSpace(envTargetId) ? envTargetId : ln.TargetId
        );
    }
}
