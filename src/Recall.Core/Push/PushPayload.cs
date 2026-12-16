using System.Text.Encodings.Web;
using System.Text.Json;
using Recall.Core.Domain;

namespace Recall.Core.Push;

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
        var item = reminder.Item;
        var title = item.Title.Length > 0 ? item.Title : item.Link;
        return new(
            reminder.Id.ToString("N"),
            Truncate(title, MaxTitle),
            $"Time to revisit · {Truncate(item.Domain, 100)}",
            item.Id,
            item.Link.Length <= MaxUrl ? item.Link : null); // otherwise the click opens the app
    }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    private static string Truncate(string value, int length)
    {
        if (value.Length <= length) return value;
        var end = char.IsHighSurrogate(value[length - 2]) ? length - 2 : length - 1;
        return value[..end] + "…";
    }
}
