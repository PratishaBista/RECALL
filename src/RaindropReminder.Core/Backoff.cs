namespace RaindropReminder.Core;

public static class Backoff
{
    /// <summary>Exponential delay with up to 20% jitter, so that failures do not retry in lockstep.</summary>
    public static TimeSpan Exponential(int attempt, TimeSpan first, TimeSpan max)
    {
        var delay = Math.Min(first.TotalSeconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 30)), max.TotalSeconds);
        return TimeSpan.FromSeconds(delay * (1 + Random.Shared.NextDouble() * 0.2));
    }
}
