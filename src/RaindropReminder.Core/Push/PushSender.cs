using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace RaindropReminder.Core.Push;

public enum PushOutcome
{
    Accepted,
    /// <summary>The subscription has expired or was withdrawn and must be deleted.</summary>
    Gone,
    Retry,
    Rejected,
}

public record PushResult(PushOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null);

public interface IPushSender
{
    /// <param name="topic">Replaces an undelivered message with the same topic. At most 32 base64url characters.</param>
    Task<PushResult> SendAsync(PushTarget target, byte[] payload, TimeSpan timeToLive, string topic, CancellationToken ct);
}

/// <summary>Delivers a message to a push service (RFC 8030).</summary>
public class PushSender(HttpClient http, VapidSigner vapid, TimeProvider clock) : IPushSender
{
    public async Task<PushResult> SendAsync(PushTarget target, byte[] payload, TimeSpan timeToLive, string topic, CancellationToken ct)
    {
        var endpoint = new Uri(target.Endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("Authorization", vapid.CreateAuthorizationHeader(endpoint));
        request.Headers.Add("TTL", ((long)timeToLive.TotalSeconds).ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("Urgency", "normal");
        request.Headers.Add("Topic", topic);
        request.Content = new ByteArrayContent(WebPushEncryption.Encrypt(
            payload, Base64Url.DecodeFromChars(target.P256dh), Base64Url.DecodeFromChars(target.Auth)));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var error = $"Push service answered {(int)response.StatusCode}.";
            return response.StatusCode switch
            {
                _ when response.IsSuccessStatusCode => new(PushOutcome.Accepted),
                HttpStatusCode.NotFound or HttpStatusCode.Gone => new(PushOutcome.Gone, error),
                HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError =>
                    new(PushOutcome.Retry, error, ReadRetryAfter(response)),
                _ => new(PushOutcome.Rejected, error),
            };
        }
        catch (HttpRequestException)
        {
            return new(PushOutcome.Retry, "Push service unreachable.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(PushOutcome.Retry, "Push service timed out.");
        }
    }

    private TimeSpan? ReadRetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter is not { } value ? null : value.Delta ?? value.Date - clock.GetUtcNow();
}
