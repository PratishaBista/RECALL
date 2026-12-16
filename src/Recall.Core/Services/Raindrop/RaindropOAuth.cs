using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Recall.Core.Services.Raindrop;

public class RaindropOAuth(
    HttpClient http, RaindropClient raindrop, IOptions<RaindropOptions> options, IOptions<AppOptions> app) : IOAuthProvider
{
    public const string ServiceName = "raindrop";

    /// <summary>Registered with Raindrop by everyone who runs Recall, so it cannot change.</summary>
    private const string CallbackPath = "/api/auth/callback";

    public string Service => ServiceName;
    public bool RequiresState => options.Value.RequireOAuthState;

    private string RedirectUri => app.Value.PublicUrl.TrimEnd('/') + CallbackPath;

    public string BuildAuthorizeUrl(string state) =>
        $"{options.Value.OAuthBaseUrl}authorize?response_type=code" +
        $"&client_id={Uri.EscapeDataString(options.Value.ClientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
        $"&state={Uri.EscapeDataString(state)}";

    public async Task<ExternalAccount> CompleteAsync(string code, CancellationToken ct)
    {
        var tokens = await RequestAsync(new
        {
            grant_type = "authorization_code",
            code,
            client_id = options.Value.ClientId,
            client_secret = options.Value.ClientSecret,
            redirect_uri = RedirectUri,
        }, ct);
        var user = await raindrop.GetUserAsync(tokens.AccessToken, ct);
        return new(user.Id.ToString(), user.FullName ?? "", tokens);
    }

    public Task<OAuthTokens> RefreshAsync(string refreshToken, CancellationToken ct) => RequestAsync(new
    {
        grant_type = "refresh_token",
        refresh_token = refreshToken,
        client_id = options.Value.ClientId,
        client_secret = options.Value.ClientSecret,
    }, ct);

    private async Task<OAuthTokens> RequestAsync(object body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("access_token", body, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            throw new ServiceUnauthorizedException("Raindrop rejected the authorization grant.");

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
        if (string.IsNullOrEmpty(tokens?.AccessToken) || string.IsNullOrEmpty(tokens.RefreshToken) || tokens.ExpiresIn <= 0)
            throw new ServiceUnauthorizedException("Raindrop returned no usable tokens.");
        return new(tokens.AccessToken, tokens.RefreshToken, TimeSpan.FromSeconds(tokens.ExpiresIn));
    }

    private record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] long ExpiresIn);
}
