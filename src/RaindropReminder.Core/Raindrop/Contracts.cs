using System.Text.Json.Serialization;

namespace RaindropReminder.Core.Raindrop;

// Only fields documented at https://developer.raindrop.io are mapped.

public record RaindropRef([property: JsonPropertyName("$id")] long Id);

public record RaindropItem(
    [property: JsonPropertyName("_id")] long Id,
    string? Title,
    string? Link,
    string? Domain,
    DateTimeOffset? Created,
    RaindropRef? Collection);

public record RaindropCollection([property: JsonPropertyName("_id")] long Id, string? Title);

public record RaindropUser([property: JsonPropertyName("_id")] long Id, string? FullName);

public record RaindropTokens(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] long ExpiresIn);

/// <param name="Count">Bookmarks outside the trash.</param>
/// <param name="ChangeMarker">Opaque value that changes when the library does.</param>
public record RaindropStats(int Count, string? ChangeMarker);

/// <param name="PauseUntil">Set when the rate-limit budget is nearly spent: stop calling until then.</param>
public record RaindropPage(IReadOnlyList<RaindropItem> Items, DateTimeOffset? PauseUntil);

/// <summary>Raindrop answered 429.</summary>
public class RaindropRateLimitedException(DateTimeOffset retryAt) : Exception($"Raindrop rate limit reached until {retryAt:O}.")
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}

/// <summary>The access token was rejected, or the connection can no longer be refreshed.</summary>
public class RaindropUnauthorizedException(string message) : Exception(message);
