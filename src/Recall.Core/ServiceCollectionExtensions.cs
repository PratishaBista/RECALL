using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Recall.Core.Data;
using Recall.Core.Push;
using Recall.Core.Reminders;
using Recall.Core.Services;
using Recall.Core.Services.Raindrop;
using Recall.Core.Sync;

namespace Recall.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Everything the web application and the worker have in common.</summary>
    public static IServiceCollection AddCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AppOptions>().Bind(configuration.GetSection("App")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<VapidOptions>().Bind(configuration.GetSection("Vapid")).ValidateDataAnnotations().ValidateOnStart();

        services.AddSingleton(TimeProvider.System);
        services.AddDatabase(configuration);

        // Both processes must be able to read what the other encrypted: same application name, same key directory.
        services.AddDataProtection()
            // Keep the original name: it is part of the encryption keys, so changing it makes stored secrets unreadable.
            .SetApplicationName("RaindropReminder")
            .PersistKeysToFileSystem(new DirectoryInfo(configuration["App:KeyRingPath"] ?? "keys"));
        services.AddSingleton<SecretProtector>();

        // Retries are persistent, see DeliveryDispatcher. Redirects could lead past the endpoint allowlist.
        services.AddSingleton<VapidSigner>();
        services.AddHttpClient<IPushSender, PushSender>(http => http.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddRaindrop(configuration);
        services.AddScoped<ConnectionTokens>();
        services.AddScoped<ItemStore>();
        services.AddScoped<SyncRunner>();
        services.AddScoped<ReminderQueue>();
        services.AddScoped<CollectionChoices>();
        services.AddScoped<ReminderScheduler>();
        services.AddScoped<ItemActions>();
        services.AddScoped<RevisitedOutbox>();
        services.AddScoped<SettingsService>();
        services.AddScoped<UpcomingReminders>();
        services.AddScoped<PushSubscriptions>();
        services.AddScoped<DeliveryDispatcher>();
        services.AddScoped<Retention>();
        return services;
    }

    /// <summary>A service consists of its adapter classes and nothing else; the core finds them through the interfaces.</summary>
    private static void AddRaindrop(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RaindropOptions>().Bind(configuration.GetSection("Raindrop")).ValidateDataAnnotations().ValidateOnStart();

        services.AddHttpClient<RaindropClient>((sp, http) => http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<RaindropOptions>>().Value.ApiBaseUrl))
            .AddStandardResilienceHandler(options =>
            {
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);

                // Creating a collection is not idempotent. A 429 is handled by rescheduling, not by waiting in line.
                options.Retry.DisableFor(HttpMethod.Post);
                var isRetryable = options.Retry.ShouldHandle;
                options.Retry.ShouldHandle = args => IsRateLimited(args.Outcome) ? ValueTask.FromResult(false) : isRetryable(args);

                // One user's exhausted quota says nothing about the availability of the API for the others.
                var isOutage = options.CircuitBreaker.ShouldHandle;
                options.CircuitBreaker.ShouldHandle = args => IsRateLimited(args.Outcome) ? ValueTask.FromResult(false) : isOutage(args);
            });

        // No automatic retries: an authorization code and a refresh token may both be single-use.
        services.AddHttpClient<RaindropOAuth>((sp, http) =>
        {
            http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<RaindropOptions>>().Value.OAuthBaseUrl);
            http.Timeout = TimeSpan.FromSeconds(20);
        });

        services.AddTransient<IOAuthProvider>(sp => sp.GetRequiredService<RaindropOAuth>());
        services.AddScoped<IServiceSync, RaindropSync>();
        services.AddScoped<IRevisitedMirror, RaindropMirror>();
    }

    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration) =>
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(
            configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.")));

    private static bool IsRateLimited(Outcome<HttpResponseMessage> outcome) =>
        outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests;
}
