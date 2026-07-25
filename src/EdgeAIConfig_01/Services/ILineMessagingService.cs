namespace EdgeAIConfig_01.Services;

/// <summary>Sends push messages via LINE Messaging API.</summary>
public interface ILineMessagingService
{
    /// <summary>
    /// Pushes a text message to the configured LINE target (User/Group ID).
    /// Returns true on HTTP 200, false when credentials are missing or API errors.
    /// </summary>
    Task<bool> SendAsync(string message, string? imageUrl = null, CancellationToken ct = default);
}
