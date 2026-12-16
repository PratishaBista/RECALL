using Recall.Core.Domain;

namespace Recall.Core.Services;

// What a service has to provide. The core decides when to call it, stores the results and handles retries; the adapter
// knows how to talk to the service. Shaped by a single service so far: adjust it when the second one arrives.

/// <summary>Brings the local items of a connection up to date.</summary>
public interface IServiceSync
{
    string Service { get; }

    /// <summary>
    /// Returns null when done, or the moment to continue if the service asked for a pause. Progress must be saved along
    /// the way, because the process can stop at any point.
    /// </summary>
    Task<DateTimeOffset?> SyncAsync(Connection connection, CancellationToken ct);
}

/// <summary>Optional: tells the service that an item was revisited. Has to be safe to repeat.</summary>
public interface IRevisitedMirror
{
    string Service { get; }
    Task<MirrorOutcome> MarkRevisitedAsync(Connection connection, string externalId, CancellationToken ct);
}

public enum MirrorOutcome
{
    Done,
    /// <summary>The item no longer exists at the service.</summary>
    Gone,
    /// <summary>The connection has to finish a sync first.</summary>
    NotReady,
}

/// <summary>Optional: connects accounts through OAuth.</summary>
public interface IOAuthProvider
{
    string Service { get; }

    /// <summary>Whether a callback without the <c>state</c> we sent must be refused. A wrong one always is.</summary>
    bool RequiresState { get; }
    string BuildAuthorizeUrl(string state);
    Task<ExternalAccount> CompleteAsync(string code, CancellationToken ct);
    Task<OAuthTokens> RefreshAsync(string refreshToken, CancellationToken ct);
}

public record OAuthTokens(string AccessToken, string RefreshToken, TimeSpan Lifetime);

public record ExternalAccount(string Id, string DisplayName, OAuthTokens Tokens);

/// <param name="CreatedAt">When the user saved it, if known.</param>
/// <param name="IsRevisited">Null if the service has no such notion, in which case Recall keeps its own.</param>
public record RemoteItem(
    string ExternalId, ItemKind Kind, string? Title, string? Link, string? Domain,
    DateTimeOffset? CreatedAt, string? CollectionRef, bool? IsRevisited);

/// <param name="ParentRef">The collection this one is in, if any.</param>
public record RemoteCollection(string Ref, string? ParentRef, string? Title);

/// <summary>The service asked us to slow down.</summary>
public class ServiceRateLimitedException(DateTimeOffset retryAt) : Exception($"Rate limit reached until {retryAt:O}.")
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}

/// <summary>The access token was rejected, or the connection can no longer be refreshed.</summary>
public class ServiceUnauthorizedException(string message) : Exception(message);

/// <summary>The service refused a change. Our picture of it may be outdated, so a sync should look again.</summary>
public class ServiceRefusedException(string message, Exception inner) : Exception(message, inner);
