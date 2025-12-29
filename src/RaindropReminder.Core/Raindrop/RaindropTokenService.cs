using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Raindrop;

/// <summary>Supplies valid access tokens and owns their refresh.</summary>
public class RaindropTokenService(
    AppDbContext db, RaindropOAuthClient oauth, SecretProtector protector, TimeProvider clock, ILogger<RaindropTokenService> logger)
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromDays(1);

    public void Store(RaindropConnection connection, RaindropTokens tokens)
    {
        connection.ProtectedAccessToken = protector.Tokens.Protect(tokens.AccessToken!);
        connection.ProtectedRefreshToken = protector.Tokens.Protect(tokens.RefreshToken!);
        connection.AccessTokenExpiresAt = clock.GetUtcNow().AddSeconds(tokens.ExpiresIn);
        connection.Status = ConnectionStatus.Active;
    }

    /// <summary>Runs a Raindrop call, refreshing the token and retrying once if it is rejected.</summary>
    public async Task<T> CallAsync<T>(Guid userId, Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetAccessTokenAsync(userId, rejectedToken: null, ct);
        try
        {
            return await call(token);
        }
        catch (RaindropUnauthorizedException)
        {
            token = await GetAccessTokenAsync(userId, rejectedToken: token, ct);
        }

        try
        {
            return await call(token);
        }
        catch (RaindropUnauthorizedException)
        {
            // A brand-new token was refused as well: access has been revoked.
            await db.Connections.Where(c => c.UserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ConnectionStatus.NeedsReconnect), ct);
            throw;
        }
    }

    private async Task<string> GetAccessTokenAsync(Guid userId, string? rejectedToken, CancellationToken ct)
    {
        var current = await db.Connections.AsNoTracking().SingleAsync(c => c.UserId == userId, ct);
        if (TryUse(current, rejectedToken) is { } usable) return usable;

        // Raindrop hands out a new refresh token each time, so two concurrent refreshes could invalidate each other.
        // The row lock serialises them, and whoever waited finds the fresh token on the re-read. The HTTP call inside
        // the transaction is deliberate; it is bounded by the client timeout and only blocks this user's connection.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Connections
            .FromSql($"SELECT * FROM raindrop_connections WHERE user_id = {userId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        if (TryUse(locked, rejectedToken) is { } refreshedElsewhere) return refreshedElsewhere;

        RaindropTokens? tokens = null;
        if (locked.Status == ConnectionStatus.Active && Unprotect(locked.ProtectedRefreshToken) is { } refreshToken)
        {
            try
            {
                tokens = await oauth.RefreshAsync(refreshToken, ct);
            }
            catch (RaindropUnauthorizedException)
            {
                logger.LogWarning("Raindrop refused to refresh the token of user {UserId}; reconnect required", userId);
            }
        }

        if (tokens is not null) Store(locked, tokens);
        else locked.Status = ConnectionStatus.NeedsReconnect;

        // The old refresh token may already be spent: a shutdown must not discard the new one.
        await db.Connections.Where(c => c.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, locked.Status)
            .SetProperty(c => c.ProtectedAccessToken, locked.ProtectedAccessToken)
            .SetProperty(c => c.ProtectedRefreshToken, locked.ProtectedRefreshToken)
            .SetProperty(c => c.AccessTokenExpiresAt, locked.AccessTokenExpiresAt), CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);

        return tokens?.AccessToken ?? throw new RaindropUnauthorizedException("The Raindrop connection has to be renewed by the user.");
    }

    private string? TryUse(RaindropConnection connection, string? rejectedToken)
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
