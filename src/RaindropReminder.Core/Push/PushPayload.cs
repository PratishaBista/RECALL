using System.Text.Encodings.Web;
using System.Text.Json;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Push;

/// <summary>The JSON document handled by <c>sw.js</c>.</summary>
public record PushPayload(string Tag, string Title, string Body, Guid? BookmarkId = null, string? Url = null)
{
    private const int MaxTitle = 200;
    private const int MaxUrl = 1500;

    // Not embedded in HTML, so non-ASCII titles can stay compact.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static PushPayload For(Reminder reminder)
    {
        var bookmark = reminder.Bookmark;
        var title = bookmark.Title.Length > 0 ? bookmark.Title : bookmark.Link;
        return new(
            reminder.Id.ToString("N"),
            Truncate(title, MaxTitle),
            $"Time to revisit · {Truncate(bookmark.Domain, 100)}",
            bookmark.Id,
            bookmark.Link.Length <= MaxUrl ? bookmark.Link : null); // otherwise the click opens the app
    }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    private static string Truncate(string value, int length)
    {
        if (value.Length <= length) return value;
        var end = char.IsHighSurrogate(value[length - 2]) ? length - 2 : length - 1;
        return value[..end] + "…";
    }
}
