using System.ComponentModel.DataAnnotations;

namespace Recall.Core;

public class AppOptions
{
    /// <summary>Origin users see in the browser. Used for the OAuth redirect URI and cross-site request checks.</summary>
    [Required, Url] public string PublicUrl { get; set; } = "";

    /// <summary>Directory holding the Data Protection key ring. Shared by web and worker, kept apart from the database.</summary>
    [Required] public string KeyRingPath { get; set; } = "";

    [Range(1, 1440)] public int SyncIntervalMinutes { get; set; } = 10;
}

public class VapidOptions
{
    /// <summary>Contact for push services: a <c>mailto:</c> or <c>https:</c> URI.</summary>
    [Required, RegularExpression("^(mailto:|https://).+")] public string Subject { get; set; } = "";
    [Required] public string PublicKey { get; set; } = "";
    [Required] public string PrivateKey { get; set; } = "";
}
