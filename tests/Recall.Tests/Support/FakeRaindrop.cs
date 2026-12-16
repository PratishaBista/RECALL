using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace Recall.Tests.Support;

/// <summary>An in-memory Raindrop.io that behaves as documented at developer.raindrop.io.</summary>
public class FakeRaindrop(TimeProvider clock) : HttpMessageHandler
{
    public record Item(long Id, string Title, DateTimeOffset Created, long CollectionId, DateTimeOffset LastUpdate);

    public Dictionary<long, Item> Items { get; } = [];
    public Dictionary<long, string> Collections { get; } = [];
    public Dictionary<long, long> Parents { get; } = [];
    public List<string> Requests { get; } = [];
    public string AccessToken { get; set; } = "access-1";
    public string RefreshToken { get; set; } = "refresh-1";
    public int Refreshes { get; private set; }
    public long UserId { get; set; } = 42;

    /// <summary>Return a response to override the default behaviour.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    private int changes;

    public void Add(long id, DateTimeOffset? created = null, long collection = -1, string? title = null) =>
        Put(new(id, title ?? $"Bookmark {id}", created ?? clock.GetUtcNow(), collection, clock.GetUtcNow()));

    public void Put(Item item)
    {
        Items[item.Id] = item with { LastUpdate = clock.GetUtcNow() };
        changes++;
    }

    public void Remove(long id)
    {
        Items.Remove(id);
        changes++;
    }

    public int CountRequests(string fragment) => Requests.Count(r => r.Contains(fragment));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Requests) Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
        if (Intercept?.Invoke(request) is { } custom) return custom;

        var body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonObject>(ct);
        if (path.EndsWith("/access_token")) return IssueTokens(body!);
        if (request.Headers.Authorization?.Parameter != AccessToken) return new(HttpStatusCode.Unauthorized);

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var resource = path.Split("/rest/v1/")[1];
        return (request.Method.Method, resource) switch
        {
            ("GET", "user") => Ok(new JsonObject { ["user"] = new JsonObject { ["_id"] = UserId, ["fullName"] = "Test User" } }),
            ("GET", "user/stats") => Ok(new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["_id"] = 0, ["count"] = Items.Count }),
                ["meta"] = new JsonObject { ["changedBookmarksDate"] = $"change-{changes}" },
            }),
            ("GET", "raindrops/0") => ListItems(query["search"], int.Parse(query["page"]!), int.Parse(query["perpage"]!)),
            ("GET", "collections") => Ok(new JsonObject { ["items"] = new JsonArray([.. Collections.Where(c => !Parents.ContainsKey(c.Key)).Select(c => Collection(c.Key, c.Value))]) }),
            ("GET", "collections/childrens") => Ok(new JsonObject { ["items"] = new JsonArray([.. Parents.Select(p => Collection(p.Key, Collections[p.Key], p.Value))]) }),
            ("POST", "collection") => CreateCollection((string)body!["title"]!),
            ("GET", _) => Items.TryGetValue(IdOf(resource), out var item) ? Ok(new JsonObject { ["item"] = Json(item) }) : new(HttpStatusCode.NotFound),
            ("PUT", _) => Move(IdOf(resource), (long)body!["collection"]!["$id"]!),
            _ => new(HttpStatusCode.NotFound),
        };
    }

    private HttpResponseMessage IssueTokens(JsonObject body)
    {
        if ((string?)body["grant_type"] == "refresh_token")
        {
            if ((string?)body["refresh_token"] != RefreshToken) return new(HttpStatusCode.BadRequest);
            Refreshes++;
            AccessToken = $"access-r{Refreshes}";
            RefreshToken = $"refresh-r{Refreshes}";
        }
        else if ((string?)body["code"] != "good-code")
        {
            return new(HttpStatusCode.BadRequest);
        }

        return Ok(new JsonObject
        {
            ["access_token"] = AccessToken, ["refresh_token"] = RefreshToken, ["expires_in"] = 1209599, ["token_type"] = "Bearer",
        });
    }

    private HttpResponseMessage ListItems(string? search, int page, int perPage)
    {
        var items = Items.Values.AsEnumerable();
        if (search is not null)
        {
            var day = DateOnly.Parse(search.Split(':')[1]);
            items = items.Where(i => DateOnly.FromDateTime(i.LastUpdate.UtcDateTime) == day);
        }

        var slice = items.OrderBy(i => i.Created).ThenBy(i => i.Id).Skip(page * perPage).Take(perPage);
        return Ok(new JsonObject { ["items"] = new JsonArray([.. slice.Select(Json)]) });
    }

    private HttpResponseMessage CreateCollection(string title)
    {
        var id = 1000 + Collections.Count;
        Collections[id] = title;
        return Ok(new JsonObject { ["item"] = Collection(id, title) });
    }

    private HttpResponseMessage Move(long id, long collectionId)
    {
        if (!Items.TryGetValue(id, out var item) || !Collections.ContainsKey(collectionId)) return new(HttpStatusCode.NotFound);
        Put(item with { CollectionId = collectionId });
        return Ok(new JsonObject { ["item"] = Json(Items[id]) });
    }

    private static long IdOf(string resource) => long.Parse(resource.Split('/')[1]);
    private static JsonNode Collection(long id, string title, long? parent = null) => new JsonObject
    {
        ["_id"] = id, ["title"] = title, ["parent"] = parent is null ? null : new JsonObject { ["$id"] = parent },
    };

    private static JsonNode Json(Item item) => new JsonObject
    {
        ["_id"] = item.Id, ["title"] = item.Title, ["link"] = $"https://example.com/{item.Id}", ["domain"] = "example.com",
        ["created"] = item.Created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        ["collection"] = new JsonObject { ["$id"] = item.CollectionId },
    };

    private static HttpResponseMessage Ok(JsonObject body)
    {
        body["result"] = true;
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
