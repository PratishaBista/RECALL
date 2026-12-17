Raindrop is such a cool app. I honestly don't know what I'd do without it. The only problem is I never actually open the bookmarks I dump in there, like ever, and I definitely don't have the energy to dig through all of them. Luckily, Raindrop has a built-in reminder feature.. except you have to pay for it. And now you know why RECALL is here.

Right now it reminds me of the bookmarks I saved in [Raindrop.io](https://raindrop.io) and promptly forgot about. Over time, it might turn into a recall system for all the digital clutter I have.

<p align="center">
  <img src="src/Recall.Web/wwwroot/icons/icon.svg" alt="Recall logo" width="110">
</p>

## What it does

- Syncs your Raindrop bookmarks on its own
- Sends push notifications on the days and at the times you pick
- Lets you mark a bookmark as revisited, postpone it, or stop reminders for it
- Lets you leave out collections you don't care about
- Moves revisited bookmarks to a `Revisited` collection in Raindrop
- Can be installed as an app on desktop and phone

Built with ASP .NET Core 10, EF Core, PostgreSQL and plain JavaScript.

| Home | Connecting to Raindrop |
| :---: | :---: |
| <img src="docs/image-1.png" width="420"> | <img src="docs/image-2.png" width="420"> |

| Bookmark sync | Settings |
| :---: | :---: |
| <img src="docs/image-4.png" width="420"> | <img src="docs/image-3.png" width="420"> |

## Running it

You need Docker and a [Raindrop.io](https://raindrop.io) account.

1. Create an app at <https://app.raindrop.io/settings/integrations> and set the redirect URI to `http://localhost:8080/api/auth/callback`.

2. Create the config file and generate the keys for push notifications:

   ```sh
   cp .env.example .env
   docker build --target web -t raindrop-reminder-web .
   docker run --rm raindrop-reminder-web generate-vapid-keys
   ```

3. Open `.env` and fill in the two generated keys, your Raindrop client ID and secret, and a database password. The other settings are explained in the file.

4. Start it and open <http://localhost:8080>:

   ```sh
   docker compose up -d --build
   ```

Connect your account, click **Turn on**, then go to **Settings** and click **Send a test** to check that notifications work.

To update later, run `git pull` and then the command from step 4 again.

## If notifications don't work

- **Brave:** turn on "Use Google services for push messaging" in `brave://settings/privacy`, then quit Brave completely and open it again.
- **Windows:** check that notifications are allowed for your browser and that "Do not disturb" is off.
- **iPhone and iPad:** add the site to your Home Screen first. This needs iOS 16.4 or later.

## Running it on a server

Push notifications only work over HTTPS, except on localhost. Set `PUBLIC_URL` to `https://your-domain`, add `https://your-domain/api/auth/callback` as the redirect URI in Raindrop.io, then run:

```sh
docker compose --profile https up -d --build
```

This also starts Caddy, which takes care of the certificate. If you already have a reverse proxy, leave out `--profile https` and point it to `127.0.0.1:8080`.

Anyone who can open the site can connect their own Raindrop.io account. They only see their own data.

## Backups

```sh
docker compose exec db pg_dump -U raindrop_reminder raindrop_reminder > backup.sql
```

Back up the `keys` volume too, but keep it separate from the database backup. It holds the keys for the stored tokens. Without it you have to sign in and turn on notifications again.

## Development

You need the .NET 10 SDK and Docker.

```sh
dotnet test
```

The tests start their own PostgreSQL in Docker. Raindrop.io and the push services are faked.

To add a database migration:

```sh
dotnet tool restore
dotnet ef migrations add <Name> -p src/Recall.Core -o Data/Migrations
```


