using System.ComponentModel.DataAnnotations;

namespace RaindropReminder.Core;

public class AppOptions
{
    /// <summary>Origin users see in the browser. Used for the OAuth redirect URI and cross-site request checks.</summary>
    [Required, Url] public string PublicUrl { get; set; } = "";

    /// <summary>Directory holding the Data Protection key ring. Shared by web and worker, kept apart from the database.</summary>
    [Required] public string KeyRingPath { get; set; } = "";
}

public class RaindropOptions
{
    [Required] public string ClientId { get; set; } = "";
    [Required] public string ClientSecret { get; set; } = "";
    [Required, Url] public string ApiBaseUrl { get; set; } = "https://api.raindrop.io/rest/v1/";
    [Required, Url] public string OAuthBaseUrl { get; set; } = "https://raindrop.io/oauth/";

    [Range(1, 1440)] public int SyncIntervalMinutes { get; set; } = 10;
    [Range(1, 168)] public int FullSyncIntervalHours { get; set; } = 24;

    /// <summary>
    /// Raindrop does not document the OAuth <c>state</c> parameter. It is always sent and a wrong value is always
    /// rejected; enable this to also reject callbacks that omit it.
    /// </summary>
    public bool RequireOAuthState { get; set; }
}

public class VapidOptions
{
    /// <summary>Contact for push services: a <c>mailto:</c> or <c>https:</c> URI.</summary>
    [Required, RegularExpression("^(mailto:|https://).+")] public string Subject { get; set; } = "";
    [Required] public string PublicKey { get; set; } = "";
    [Required] public string PrivateKey { get; set; } = "";
}
