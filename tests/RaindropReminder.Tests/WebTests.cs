using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RaindropReminder.Core.Data;
using RaindropReminder.Tests.Support;

namespace RaindropReminder.Tests;

[Collection(PostgresCollection.Name)]
public class WebTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeRaindrop raindrop = new(TimeProvider.System);
    private WebApplicationFactory<Program> factory = null!;

    public async Task InitializeAsync()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            foreach (var (key, value) in TestApp.Configuration(postgres.ConnectionString)) host.UseSetting(key, value);
            host.ConfigureServices(services => TestApp.ReplaceExternals(services, raindrop, new FakePushSender()));
        });
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.ExecuteDeleteAsync();
    }

    public async Task DisposeAsync() => await factory.DisposeAsync();

    private HttpClient Browser(string fetchSite = "same-origin")
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", fetchSite);
        return client;
    }

    private static async Task<string> StartAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/start", new { timeZone = "Asia/Kathmandu" });
        var url = (string)(await response.Content.ReadFromJsonAsync<JsonObject>())!["url"]!;
        return HttpUtility.ParseQueryString(new Uri(url).Query)["state"]!;
    }

    private static async Task<string> FinishAsync(HttpClient client, string query) =>
        (await client.GetAsync("/api/auth/callback?" + query)).Headers.Location!.ToString();

    [Fact]
    public async Task Signing_in_creates_an_account_with_the_browsers_time_zone()
    {
        var client = Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/overview")).StatusCode);

        var state = await StartAsync(client);
        Assert.Equal("/", await FinishAsync(client, $"code=good-code&state={state}"));

        var overview = (await client.GetFromJsonAsync<JsonObject>("/api/overview"))!;
        Assert.Equal("Test User", (string?)overview["name"]);
        Assert.Equal("Asia/Kathmandu", (string?)overview["settings"]!["timeZone"]);

        // Signing in again finds the same account.
        Assert.Equal("/", await FinishAsync(client, $"code=good-code&state={await StartAsync(client)}"));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.CountAsync());
    }

    [Fact]
    public async Task A_callback_is_refused_unless_this_browser_started_the_flow()
    {
        Assert.Equal("/?signin=expired", await FinishAsync(Browser(), "code=good-code"));

        var client = Browser();
        await StartAsync(client);
        Assert.Equal("/?signin=expired", await FinishAsync(client, "code=good-code&state=forged"));
    }

    [Fact]
    public async Task A_rejected_code_and_a_denied_request_are_reported()
    {
        var client = Browser();
        Assert.Equal("/?signin=failed", await FinishAsync(client, $"code=bad&state={await StartAsync(client)}"));
        Assert.Equal("/?signin=denied", await FinishAsync(client, "error=access_denied"));
    }

    [Fact]
    public async Task Requests_from_other_sites_cannot_change_anything() =>
        Assert.Equal(HttpStatusCode.Forbidden, (await Browser("cross-site").PostAsJsonAsync("/api/auth/start", new { })).StatusCode);

    [Fact]
    public async Task Invalid_input_is_rejected_with_a_message_per_field()
    {
        var client = Browser();
        await FinishAsync(client, $"code=good-code&state={await StartAsync(client)}");

        var settings = await client.PutAsJsonAsync("/api/settings", new
        {
            enabled = true, timeZone = "Nowhere", notificationTimes = Array.Empty<string>(), intervalDays = 0,
            remindRevisited = true, revisitedIntervalDays = 30, bookmarksPerReminder = 1,
        });
        Assert.Equal(HttpStatusCode.BadRequest, settings.StatusCode);
        var errors = (JsonObject)(await settings.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!;
        Assert.Equal(["intervalDays", "notificationTimes", "timeZone"], errors.Select(e => e.Key).Order());

        var push = await client.PutAsJsonAsync("/api/push-subscriptions", new { endpoint = "https://10.0.0.1/", p256dh = "x", auth = "y" });
        Assert.Equal(HttpStatusCode.BadRequest, push.StatusCode);
    }

    [Fact]
    public async Task Deleting_the_account_removes_all_data_and_ends_other_sessions()
    {
        var (first, second) = (Browser(), Browser());
        await FinishAsync(first, $"code=good-code&state={await StartAsync(first)}");
        await FinishAsync(second, $"code=good-code&state={await StartAsync(second)}");

        Assert.Equal(HttpStatusCode.NoContent, (await first.DeleteAsync("/api/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/overview")).StatusCode);
    }
}
