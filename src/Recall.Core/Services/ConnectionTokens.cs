using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Services;

/// <summary>Supplies valid access tokens for a connection and owns their refresh.</summary>
public class ConnectionTokens(
    AppDbContext db, IEnumerable<IOAuthProvider> providers, SecretProtector protector, TimeProvider clock, ILogger<ConnectionTokens> logger)
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromDays(1);

    public void Store(Connection connection, OAuthTokens tokens)
    {
        connection.ProtectedAccessToken = protector.Tokens.Protect(tokens.AccessToken);
        connection.ProtectedRefreshToken = protector.Tokens.Protect(tokens.RefreshToken);
        connection.AccessTokenExpiresAt = clock.GetUtcNow() + tokens.Lifetime;
        connection.Status = ConnectionStatus.Active;
    }

    /// <summary>Runs a call to the service, refreshing the token and retrying once if it is rejected.</summary>
    public async Task<T> CallAsync<T>(Guid connectionId, Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetAccessTokenAsync(connectionId, rejectedToken: null, ct);
        try
        {
            return await call(token);
        }
        catch (ServiceUnauthorizedException)
        {
            token = await GetAccessTokenAsync(connectionId, rejectedToken: token, ct);
        }

        try
        {
            return await call(token);
        }
        catch (ServiceUnauthorizedException)
        {
            // A brand-new token was refused as well: access has been revoked.
            await db.Connections.Where(c => c.Id == connectionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ConnectionStatus.NeedsReconnect), ct);
            throw;
        }
    }

    private async Task<string> GetAccessTokenAsync(Guid connectionId, string? rejectedToken, CancellationToken ct)
    {
        var current = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == connectionId, ct);
        if (TryUse(current, rejectedToken) is { } usable) return usable;

        // A refresh may invalidate the previous refresh token, so two at once could lock us out. The row lock serialises
        // them, and whoever waited finds the fresh token on the re-read. The HTTP call inside the transaction is
        // deliberate; it is bounded by the client timeout and only blocks this connection.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Connections
            .FromSql($"SELECT * FROM connections WHERE id = {connectionId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        if (TryUse(locked, rejectedToken) is { } refreshedElsewhere) return refreshedElsewhere;

        OAuthTokens? tokens = null;
        if (locked.Status == ConnectionStatus.Active && Unprotect(locked.ProtectedRefreshToken) is { } refreshToken)
        {
            try
            {
                tokens = await providers.Single(p => p.Service == locked.Service).RefreshAsync(refreshToken, ct);
            }
            catch (ServiceUnauthorizedException)
            {
                logger.LogWarning("{Service} refused to refresh the token of connection {ConnectionId}; reconnect required", locked.Service, connectionId);
            }
        }

        if (tokens is not null) Store(locked, tokens);
        else locked.Status = ConnectionStatus.NeedsReconnect;

        // The old refresh token may already be spent: a shutdown must not discard the new one.
        await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, locked.Status)
            .SetProperty(c => c.ProtectedAccessToken, locked.ProtectedAccessToken)
            .SetProperty(c => c.ProtectedRefreshToken, locked.ProtectedRefreshToken)
            .SetProperty(c => c.AccessTokenExpiresAt, locked.AccessTokenExpiresAt), CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);

        return tokens?.AccessToken ?? throw new ServiceUnauthorizedException("The connection has to be renewed by the user.");
    }

    private string? TryUse(Connection connection, string? rejectedToken)
    {
        if (connection.Status != ConnectionStatus.Active) return null;
        if (connection.AccessTokenExpiresAt - RefreshBefore <= clock.GetUtcNow()) return null;
        var token = Unprotect(connection.ProtectedAccessToken);
        return token == rejectedToken ? null : token;
    }

    /// <summary>Null when the key ring that encrypted the value is gone.</summary>
    private string? Unprotect(string value)
    {
        try
        {
            return protector.Tokens.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
