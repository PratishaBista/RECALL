using System.Text.Json.Serialization;

namespace Recall.Core.Services.Raindrop;

// Only fields documented at https://developer.raindrop.io are mapped.

public record RaindropRef([property: JsonPropertyName("$id")] long Id);

public record RaindropItem(
    [property: JsonPropertyName("_id")] long Id,
    string? Title,
    string? Link,
    string? Domain,
    DateTimeOffset? Created,
    RaindropRef? Collection);

public record RaindropCollection([property: JsonPropertyName("_id")] long Id, string? Title, RaindropRef? Parent = null);

public record RaindropUser([property: JsonPropertyName("_id")] long Id, string? FullName);

/// <param name="Count">Bookmarks outside the trash.</param>
/// <param name="ChangeMarker">Opaque value that changes when the library does.</param>
public record RaindropStats(int Count, string? ChangeMarker);

/// <param name="PauseUntil">Set when the rate-limit budget is nearly spent: stop calling until then.</param>
public record RaindropPage(IReadOnlyList<RaindropItem> Items, DateTimeOffset? PauseUntil);
