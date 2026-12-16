# Recall

<img src="src/Recall.Web/wwwroot/icons/icon.svg" alt="" width="72" align="right">

A small, installable web app that reminds you to go back to the things you saved. It works with [Raindrop.io](https://raindrop.io) bookmarks, and is built so that other services can follow. I didn't want to pay for Raindrop Pro's reminder feature, so I built a self-hosted version myself.

- Connects to your Raindrop.io account and keeps itself in sync. There is nothing to import or refresh.
- Sends push notifications on the days and at the times you choose, with one or a few bookmarks each time. Weekdays and weekends can differ.
- You decide what is worth it: leave out whole collections, or stop reminders for a single bookmark.
- Open a bookmark, mark it as revisited, or postpone it, in the app or (where supported) right on the notification.
- Revisited bookmarks move to a `Revisited` collection in Raindrop.io and can keep coming back at their own interval.

Built with ASP.NET Core 10, PostgreSQL, EF Core, a .NET background worker and Web Push. The front end is plain HTML, CSS and JavaScript without a build step.

[docs/architecture.md](docs/architecture.md) explains how it works and why.

## Running it

You need Docker and a Raindrop.io account.

1. **Register an app** at <https://app.raindrop.io/settings/integrations>. Set the redirect URI to `http://localhost:8080/api/auth/callback`.

2. **Create the configuration.**

   ```sh
   cp .env.example .env
   docker build --target web -t raindrop-reminder-web .
   docker run --rm raindrop-reminder-web generate-vapid-keys
   ```

   Put the two generated keys, the client ID and secret, and a database password into `.env`.

3. **Start it** and open <http://localhost:8080>.

   ```sh
   docker compose up -d --build
   ```

After connecting, choose **Turn on**, then **Send a test** to check that notifications reach you.

### Configuration

| Variable | Meaning |
| --- | --- |
| `PUBLIC_URL` | Address used in the browser, without a trailing slash |
| `POSTGRES_PASSWORD` | Database password, letters and digits only |
| `RAINDROP_CLIENT_ID`, `RAINDROP_CLIENT_SECRET` | From the Raindrop.io app settings |
| `RAINDROP_REQUIRE_OAUTH_STATE` | Stricter sign-in check, see [OAuth state](docs/architecture.md#oauth-state) |
| `SYNC_INTERVAL_MINUTES` | How often to look for changes, default 10 |
| `VAPID_PUBLIC_KEY`, `VAPID_PRIVATE_KEY` | Identify this server to push services |
| `VAPID_SUBJECT` | Contact for push services, `mailto:` or `https:` |

Reminder times, intervals and the time zone are set per user in the app.

## Deploying

Browsers only allow push on HTTPS pages. On a server with a domain name pointing to it:

1. Set `PUBLIC_URL=https://reminders.example.com` and register `https://reminders.example.com/api/auth/callback` as the redirect URI.
2. Run `docker compose --profile https up -d --build`. This adds Caddy, which obtains certificates by itself. If you already run a reverse proxy, leave the profile out and point the proxy at `127.0.0.1:8080`.

Anyone who can reach the address can connect their own Raindrop.io account. Everyone only sees their own data.

**Updating:** `git pull && docker compose up -d --build`. The `migrate` service applies database migrations before the app starts.

**Backups:** back up both the database and the `keys` volume.

```sh
docker compose exec db pg_dump -U raindrop_reminder raindrop_reminder > backup.sql
```

The `keys` volume holds the keys that encrypt tokens and push subscriptions, so store the two backups separately. Without the keys a restored database still works, but users have to sign in and turn on notifications again.

**Brave:** notifications are off by default. Turn on *Use Google services for push messaging* in `brave://settings/privacy` and quit Brave completely before trying again.

**A test notification does not appear:** check that the system allows notifications from your browser and that *Do not disturb* is off.

**iPhone and iPad:** open the site in Safari and add it to the Home Screen first. iOS 16.4 and later only offers push to installed web apps.

## Development

Requires the .NET 10 SDK and Docker.

```sh
dotnet tool restore
docker run -d --name reminder-db -p 5432:5432 -e POSTGRES_PASSWORD=dev postgres:17-alpine
```

Both processes read the same settings from environment variables:

```sh
export ConnectionStrings__Default="Host=localhost;Username=postgres;Password=dev"
export App__PublicUrl=http://localhost:8080 App__KeyRingPath="$PWD/keys"
export Raindrop__ClientId=... Raindrop__ClientSecret=...
export Vapid__Subject=mailto:you@example.com Vapid__PublicKey=... Vapid__PrivateKey=...
export ASPNETCORE_URLS=http://localhost:8080

dotnet run --project src/Recall.Web -- migrate
dotnet run --project src/Recall.Web
dotnet run --project src/Recall.Worker   # in a second terminal
```

Changing the database schema:

```sh
dotnet ef migrations add <Name> -p src/Recall.Core -o Data/Migrations
```

### Tests

```sh
dotnet test
```

Docker has to be running: the tests start a real PostgreSQL, because locking, constraints and `SKIP LOCKED` are a large part of what they check. Raindrop.io and the push services are replaced by fakes.

### Layout

| Path | Contents |
| --- | --- |
| `src/Recall.Core` | Domain, database, sync, reminders, push, and the Raindrop adapter under `Services` |
| `src/Recall.Web` | Sign-in, JSON API and the PWA in `wwwroot` |
| `src/Recall.Worker` | Polling loops that call into Core |
| `tests/Recall.Tests` | Unit and integration tests |
