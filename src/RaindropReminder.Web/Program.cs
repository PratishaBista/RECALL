using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Push;
using RaindropReminder.Web;
using RaindropReminder.Web.Api;

if (args is ["generate-vapid-keys"])
{
    var (publicKey, privateKey) = VapidSigner.GenerateKeys();
    Console.WriteLine($"VAPID_PUBLIC_KEY={publicKey}\nVAPID_PRIVATE_KEY={privateKey}");
    return;
}

var builder = WebApplication.CreateBuilder(args);

if (args is ["migrate"])
{
    // A separate one-off step, so that web and worker never race to change the schema.
    builder.Services.AddDatabase(builder.Configuration);
    await using var host = builder.Build();
    await using var scope = host.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    return;
}

builder.Services.AddCore(builder.Configuration);
builder.Services.AddScoped<SignInService>();
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
builder.Services.AddProblemDetails();

var usesHttps = builder.Configuration["App:PublicUrl"]?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ?? false;
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "raindrop-reminder";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = usesHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromDays(60);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnValidatePrincipal = async context =>
    {
        // Sessions end with the account.
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        var userId = context.Principal!.UserId();
        if (!await db.Users.AnyAsync(u => u.Id == userId, context.HttpContext.RequestAborted)) context.RejectPrincipal();
    };
});
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseExceptionHandler();
app.UseMiddleware<SecurityMiddleware>();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Revalidate with the ETag on every load: an outdated service worker is far more expensive than a 304.
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/healthz");
var api = app.MapGroup("/api");
api.MapAuthEndpoints();
api.MapAppEndpoints();
api.MapPushEndpoints();

app.Run();

internal static class ClaimsPrincipalExtensions
{
    public static Guid UserId(this ClaimsPrincipal principal) =>
        Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
