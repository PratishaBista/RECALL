using System.ComponentModel.DataAnnotations;

namespace Recall.Core.Services.Raindrop;

public class RaindropOptions
{
    [Required] public string ClientId { get; set; } = "";
    [Required] public string ClientSecret { get; set; } = "";
    [Required, Url] public string ApiBaseUrl { get; set; } = "https://api.raindrop.io/rest/v1/";
    [Required, Url] public string OAuthBaseUrl { get; set; } = "https://raindrop.io/oauth/";

    [Range(1, 168)] public int FullSyncIntervalHours { get; set; } = 24;

    /// <summary>
    /// Raindrop does not document the OAuth <c>state</c> parameter. It is always sent and a wrong value is always
    /// rejected; enable this to also reject callbacks that omit it.
    /// </summary>
    public bool RequireOAuthState { get; set; }
}
