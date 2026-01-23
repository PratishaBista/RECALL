using System.Collections.Concurrent;
using RaindropReminder.Core.Push;

namespace RaindropReminder.Tests.Support;

public class FakePushSender : IPushSender
{
    public ConcurrentQueue<(PushTarget Target, string Topic)> Sent { get; } = new();
    public Func<PushResult> Respond { get; set; } = () => new(PushOutcome.Accepted);

    public Task<PushResult> SendAsync(PushTarget target, byte[] payload, TimeSpan timeToLive, string topic, CancellationToken ct)
    {
        Sent.Enqueue((target, topic));
        return Task.FromResult(Respond());
    }
}
