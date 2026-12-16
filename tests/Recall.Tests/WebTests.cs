using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recall.Core.Data;
using Recall.Tests.Support;

namespace Recall.Tests;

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
            enabled = true, timeZone = "Nowhere", schedules = new[] { new { days = 0, times = new[] { "09:00:00" }, itemsPerReminder = 1 } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, settings.StatusCode);
        var errors = (JsonObject)(await settings.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!;
        Assert.Equal(["schedules", "timeZone"], errors.Select(e => e.Key).Order());

        var push = await client.PutAsJsonAsync("/api/push-subscriptions", new { endpoint = "https://10.0.0.1/", p256dh = "x", auth = "y" });
        Assert.Equal(HttpStatusCode.BadRequest, push.StatusCode);
    }

    [Fact]
    public async Task Settings_of_a_service_can_be_changed_through_the_api()
    {
        var client = Browser();
        await FinishAsync(client, $"code=good-code&state={await StartAsync(client)}");
        var service = (await client.GetFromJsonAsync<JsonObject>("/api/overview"))!["services"]![0]!;
        var url = $"/api/services/{(string)service["id"]!}";

        var weekend = new { days = 96, times = new[] { "11:00:00" }, itemsPerReminder = 2 };
        var input = new { paused = false, intervalDays = 14, remindRevisited = true, revisitedIntervalDays = 60, schedules = new[] { weekend } };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(url + "/settings", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url + "/settings", input with { intervalDays = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url + "/collections", new { includeNew = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/services/{Guid.NewGuid()}/settings", input)).StatusCode);

        var saved = (await client.GetFromJsonAsync<JsonObject>("/api/overview"))!["services"]![0]!["settings"]!;
        Assert.Equal(14, (int)saved["intervalDays"]!);
        Assert.Equal(96, (int)saved["schedules"]![0]!["days"]!);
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
