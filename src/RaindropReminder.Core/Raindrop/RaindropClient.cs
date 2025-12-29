using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace RaindropReminder.Core.Raindrop;

/// <summary>Typed client for the parts of the Raindrop REST API this application uses.</summary>
public class RaindropClient(HttpClient http, TimeProvider clock)
{
    public const int PageSize = 50; // documented maximum

    /// <summary>Requests left untouched by background scans so that user actions still go through.</summary>
    private const int RateLimitReserve = 10;

    public async Task<RaindropUser> GetUserAsync(string accessToken, CancellationToken ct) =>
        (await SendAsync<UserResponse>(HttpMethod.Get, "user", accessToken, null, ct)).Body.User
        ?? throw new InvalidDataException("Raindrop returned no user.");

    public async Task<RaindropStats> GetStatsAsync(string accessToken, CancellationToken ct)
    {
        var (body, _) = await SendAsync<StatsResponse>(HttpMethod.Get, "user/stats", accessToken, null, ct);
        var all = body.Items?.FirstOrDefault(i => i.Id == 0)
            ?? throw new InvalidDataException("Raindrop returned no bookmark count.");
        return new(all.Count, body.Meta?.ChangedBookmarksDate);
    }

    /// <summary>
    /// Every bookmark outside the trash, oldest first. In that order new bookmarks land on the last page instead of
    /// shifting the pages still to be read.
    /// </summary>
    public Task<RaindropPage> GetAllAsync(string accessToken, int page, CancellationToken ct) =>
        GetPageAsync(accessToken, $"raindrops/0?sort=created&perpage={PageSize}&page={page}", ct);

    /// <summary>Bookmarks last updated on the given day.</summary>
    public Task<RaindropPage> GetUpdatedOnAsync(string accessToken, DateOnly day, int page, CancellationToken ct)
    {
        var search = Uri.EscapeDataString($"lastUpdate:{day:yyyy-MM-dd}");
        return GetPageAsync(accessToken, $"raindrops/0?search={search}&sort=created&perpage={PageSize}&page={page}", ct);
    }

    public async Task<bool> ExistsAsync(string accessToken, long raindropId, CancellationToken ct)
    {
        try
        {
            await SendAsync<ItemResponse>(HttpMethod.Get, $"raindrop/{raindropId}", accessToken, null, ct);
            return true;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task MoveAsync(string accessToken, long raindropId, long collectionId, CancellationToken ct)
    {
        var request = new { collection = new RaindropRef(collectionId) };
        var (body, _) = await SendAsync<ItemResponse>(HttpMethod.Put, $"raindrop/{raindropId}", accessToken, request, ct);
        if (body.Item?.Collection?.Id != collectionId)
            throw new InvalidDataException("Raindrop accepted the update but did not move the bookmark.");
    }

    public async Task<IReadOnlyList<RaindropCollection>> GetRootCollectionsAsync(string accessToken, CancellationToken ct) =>
        (await SendAsync<CollectionsResponse>(HttpMethod.Get, "collections", accessToken, null, ct)).Body.Items
        ?? throw new InvalidDataException("Raindrop returned no collection list.");

    public async Task<IReadOnlyList<RaindropCollection>> GetChildCollectionsAsync(string accessToken, CancellationToken ct) =>
        (await SendAsync<CollectionsResponse>(HttpMethod.Get, "collections/childrens", accessToken, null, ct)).Body.Items
        ?? throw new InvalidDataException("Raindrop returned no collection list.");

    public async Task<RaindropCollection> CreateCollectionAsync(string accessToken, string title, CancellationToken ct) =>
        (await SendAsync<CollectionResponse>(HttpMethod.Post, "collection", accessToken, new { title }, ct)).Body.Item
        ?? throw new InvalidDataException("Raindrop returned no collection.");

    private async Task<RaindropPage> GetPageAsync(string accessToken, string path, CancellationToken ct)
    {
        var (body, headers) = await SendAsync<ItemsResponse>(HttpMethod.Get, path, accessToken, null, ct);
        var pauseUntil = ReadRemaining(headers) <= RateLimitReserve ? ReadReset(headers) : null;

        // A missing list must not pass for an empty one: that would look like the end of the library.
        return new(body.Items ?? throw new InvalidDataException("Raindrop returned no item list."), pauseUntil);
    }

    private async Task<(T Body, HttpResponseHeaders Headers)> SendAsync<T>(
        HttpMethod method, string path, string accessToken, object? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (content is not null) request.Content = JsonContent.Create(content);

        using var response = await http.SendAsync(request, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw new RaindropUnauthorizedException("Raindrop rejected the access token.");
            case HttpStatusCode.TooManyRequests:
                throw new RaindropRateLimitedException(ReadReset(response.Headers) ?? clock.GetUtcNow().AddMinutes(1));
        }

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidDataException("Raindrop returned an empty body.");
        return (body, response.Headers);
    }

    // The documentation uses both names for this header.
    private static long? ReadRemaining(HttpResponseHeaders headers) =>
        ReadNumber(headers, "X-RateLimit-Remaining") ?? ReadNumber(headers, "RateLimit-Remaining");

    private DateTimeOffset? ReadReset(HttpResponseHeaders headers)
    {
        if (ReadNumber(headers, "X-RateLimit-Reset") is not { } seconds) return null;

        // The window is one minute. Clamping keeps a malformed value or a skewed clock from stalling or hammering.
        var now = clock.GetUtcNow();
        var wait = Math.Clamp(seconds - now.ToUnixTimeSeconds(), 1, 120);
        return now.AddSeconds(wait);
    }

    private static long? ReadNumber(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values)
        && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private record UserResponse(RaindropUser? User);
    private record ItemResponse(RaindropItem? Item);
    private record ItemsResponse(List<RaindropItem>? Items);
    private record CollectionResponse(RaindropCollection? Item);
    private record CollectionsResponse(List<RaindropCollection>? Items);
    private record StatsResponse(List<StatsItem>? Items, StatsMeta? Meta);
    private record StatsItem([property: JsonPropertyName("_id")] long Id, int Count);
    private record StatsMeta(string? ChangedBookmarksDate);
}
