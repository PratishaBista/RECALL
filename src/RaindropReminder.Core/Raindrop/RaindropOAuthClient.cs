using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace RaindropReminder.Core.Raindrop;

public class RaindropOAuthClient(HttpClient http, IOptions<RaindropOptions> raindrop, IOptions<AppOptions> app)
{
    public const string CallbackPath = "/api/auth/callback";

    private string RedirectUri => app.Value.PublicUrl.TrimEnd('/') + CallbackPath;

    public string BuildAuthorizeUrl(string state) =>
        $"{raindrop.Value.OAuthBaseUrl}authorize?response_type=code" +
        $"&client_id={Uri.EscapeDataString(raindrop.Value.ClientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
        $"&state={Uri.EscapeDataString(state)}";

    public Task<RaindropTokens> ExchangeCodeAsync(string code, CancellationToken ct) => RequestAsync(new
    {
        grant_type = "authorization_code",
        code,
        client_id = raindrop.Value.ClientId,
        client_secret = raindrop.Value.ClientSecret,
        redirect_uri = RedirectUri,
    }, ct);

    public Task<RaindropTokens> RefreshAsync(string refreshToken, CancellationToken ct) => RequestAsync(new
    {
        grant_type = "refresh_token",
        refresh_token = refreshToken,
        client_id = raindrop.Value.ClientId,
        client_secret = raindrop.Value.ClientSecret,
    }, ct);

    private async Task<RaindropTokens> RequestAsync(object body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("access_token", body, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            throw new RaindropUnauthorizedException("Raindrop rejected the authorization grant.");

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<RaindropTokens>(ct);
        if (string.IsNullOrEmpty(tokens?.AccessToken) || string.IsNullOrEmpty(tokens.RefreshToken) || tokens.ExpiresIn <= 0)
            throw new RaindropUnauthorizedException("Raindrop returned no usable tokens.");
        return tokens;
    }
}
