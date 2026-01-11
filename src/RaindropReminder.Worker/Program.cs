using RaindropReminder.Core;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Push;
using RaindropReminder.Core.Reminders;
using RaindropReminder.Core.Sync;
using RaindropReminder.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCore(builder.Configuration);

// Independent loops, so that a long library scan never delays a reminder. All state lives in PostgreSQL: the process
// can be stopped at any point, and running more than one copy is safe.
builder.Services.AddPollingLoop<SyncService>("sync", TimeSpan.FromSeconds(5), (s, ct) => s.ProcessNextAsync(ct));
builder.Services.AddPollingLoop<RevisitedMover>("revisited-moves", TimeSpan.FromSeconds(3), (s, ct) => s.ProcessNextAsync(ct));
builder.Services.AddPollingLoop<ReminderScheduler>("reminders", TimeSpan.FromSeconds(10), (s, ct) => s.ProcessNextAsync(ct));
builder.Services.AddPollingLoop<DeliveryDispatcher>("deliveries", TimeSpan.FromSeconds(3), (s, ct) => s.ProcessBatchAsync(ct));
builder.Services.AddPollingLoop<Retention>("retention", TimeSpan.FromHours(12), async (s, ct) =>
{
    await s.PurgeAsync(ct);
    return false;
});

builder.Build().Run();
