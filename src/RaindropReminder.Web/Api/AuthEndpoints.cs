using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RaindropReminder.Core;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Raindrop;

namespace RaindropReminder.Web.Api;

public static class AuthEndpoints
{
    private const string StateCookie = "raindrop-reminder-oauth";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    private record StartRequest(string? TimeZone);
    private record PendingSignIn(string State, string? TimeZone);

    public static void MapAuthEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/auth/start", Start);
        api.MapGet("/auth/callback", CallbackAsync);
        api.MapPost("/auth/logout", (HttpContext http) => http.SignOutAsync());
        api.MapDelete("/account", DeleteAccountAsync).RequireAuthorization();
    }

    /// <summary>
    /// Begins the OAuth flow. Being a POST that only this origin may send, it cannot be triggered by another site, so
    /// the cookie proves that this browser's user asked to sign in.
    /// </summary>
    private static IResult Start(StartRequest request, HttpContext http, RaindropOAuthClient oauth, IDataProtectionProvider protection)
    {
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var timeZone = request.TimeZone is { Length: <= 64 } ? request.TimeZone : null;
        var pending = Protector(protection).Protect(JsonSerializer.Serialize(new PendingSignIn(state, timeZone)), StateLifetime);
        http.Response.Cookies.Append(StateCookie, pending, StateCookieOptions(http));
        return Results.Ok(new { url = oauth.BuildAuthorizeUrl(state) });
    }

    private static async Task<IResult> CallbackAsync(
        string? code, string? state, string? error, HttpContext http, SignInService signIn, IDataProtectionProvider protection,
        IOptions<RaindropOptions> options, ILogger<SignInService> logger, CancellationToken ct)
    {
        var pending = ReadPending(http.Request.Cookies[StateCookie], protection);
        http.Response.Cookies.Delete(StateCookie, StateCookieOptions(http));

        if (error is not null) return Results.Redirect(error == "access_denied" ? "/?signin=denied" : "/?signin=failed");
        if (string.IsNullOrEmpty(code) || pending is null || !IsExpectedState(state, pending.State, options.Value.RequireOAuthState))
            return Results.Redirect("/?signin=expired");

        Guid userId;
        try
        {
            userId = await signIn.CompleteAsync(code, pending.TimeZone, ct);
        }
        catch (Exception e) when (e is RaindropUnauthorizedException or RaindropRateLimitedException or HttpRequestException
            or InvalidDataException or Polly.ExecutionRejectedException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(e, "Sign-in could not be completed");
            return Results.Redirect("/?signin=failed");
        }

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
        return Results.Redirect("/");
    }

    private static async Task<IResult> DeleteAccountAsync(HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var userId = http.User.UserId();
        await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync(ct); // everything else cascades
        await http.SignOutAsync();
        return Results.NoContent();
    }

    private static bool IsExpectedState(string? actual, string expected, bool required) =>
        actual is null ? !required : CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected));

    private static PendingSignIn? ReadPending(string? cookie, IDataProtectionProvider protection)
    {
        if (cookie is null) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingSignIn>(Protector(protection).Unprotect(cookie));
        }
        catch (CryptographicException)
        {
            return null; // expired or tampered with
        }
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider protection) =>
        protection.CreateProtector("OAuthState.v1").ToTimeLimitedDataProtector();

    private static CookieOptions StateCookieOptions(HttpContext http) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax, // has to survive the redirect back from Raindrop
        Secure = http.RequestServices.GetRequiredService<IOptions<AppOptions>>().Value.PublicUrl
            .StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        MaxAge = StateLifetime,
        Path = "/api/auth",
    };
}
