using Microsoft.Extensions.Options;
using RaindropReminder.Core;

namespace RaindropReminder.Web;

/// <summary>Response headers and protection against cross-site request forgery.</summary>
public class SecurityMiddleware(RequestDelegate next, IOptions<AppOptions> options)
{
    private readonly string publicOrigin = new Uri(options.Value.PublicUrl).GetLeftPart(UriPartial.Authority);

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";

        var request = context.Request;
        var changesState = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method);
        if (changesState && !IsSameOrigin(request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        return next(context);
    }

    /// <summary>Browsers set these headers themselves and scripts cannot forge them, which makes tokens unnecessary.</summary>
    private bool IsSameOrigin(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        return site.Length > 0 ? site == "same-origin" : request.Headers.Origin == publicOrigin;
    }
}
