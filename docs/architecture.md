# Architecture

```
Browser (PWA) ──── web ────┐
     ▲                     ├── PostgreSQL
     │                     │
push service ◄── worker ───┘
                   │
                   └──► Raindrop.io API
```

Two processes share one library and one database. `web` answers requests. `worker` does everything that takes time or has to happen without a user present. They never call each other: the database is the only meeting point, which also makes it the only thing that must survive a restart.

There is no message broker, cache or scheduler library. PostgreSQL row locks provide the queues this needs, and work and its result can commit in one transaction.

## Services

Recall reminds people of things they saved elsewhere. Raindrop.io is the first service, and the rest of the application does not know how it works.

- A **connection** is a user's account at a service, with its own tokens and sync state. A user can have several, one per service.
- An **item** is something saved there. It belongs to a connection and is identified by the service's own ID.

The core decides when something happens and makes sure that it does: claiming due connections, leases, retries, saving items, reminders and push. An adapter knows how to talk to its service. It implements up to three interfaces from `Services/Contracts.cs`:

| Interface | Purpose |
| --- | --- |
| `IServiceSync` | Bring the local items up to date |
| `IRevisitedMirror` (optional) | Tell the service that an item was revisited |
| `IOAuthProvider` (optional) | Connect accounts and refresh tokens |

"Revisited" is something Recall records itself. A service that cannot be told, or has no such idea, works without `IRevisitedMirror`.

Items can be grouped into **collections**. An adapter passes the list to the core, which keeps the user's choice of which ones take part. A collection that still holds items is never forgotten, so an incomplete answer from a service cannot undo a choice.

To add a service: create a folder under `Services`, implement the interfaces, and register them in `ServiceCollectionExtensions`. If it has to remember something of its own, it gets its own table, as `raindrop_state` does. `SecondServiceTests` contains a minimal example.

There is no plugin system and no generic metadata column. The interfaces are modelled on one service and will probably need adjusting for the second.

Signing in currently means connecting Raindrop. The user is found through the connection, so other ways to sign in can be added without changing accounts.

## Synchronising Raindrop

What the [Raindrop API](https://developer.raindrop.io) does and does not offer shapes this part. It has no webhooks, no change feed and no documented way to sort by last update. Pages hold at most 50 bookmarks and each user gets 120 requests per minute. So each run does as little as it can get away with:

1. **Probe.** One request to `/user/stats`. If `changedBookmarksDate` and the bookmark count are what they were, the run ends here. This is the normal case.
2. **Incremental.** The documented search operator `lastUpdate:YYYY-MM-DD` finds bookmarks updated on a given day. The run covers every day since the last success, plus one day either side because the time zone of the operator is not documented.
3. **Full scan.** Needed when the local count still differs afterwards, since a deletion leaves nothing to search for. Also runs once a day as a safety net, so correctness never depends on the first two steps. At most once an hour when caused by a count mismatch.

**Resuming.** A full scan commits each page together with its page number. After a restart or a rate limit it continues with the next page.

**Order.** The scan reads oldest first, so bookmarks added meanwhile land at the end instead of shifting the remaining pages. A deletion during the scan can still shift them and hide one bookmark. That is why missing bookmarks are only marked as removed. The next scan brings a wrongly removed one back with its history. Removed rows are deleted after 90 days.

**Rate limits.** A 429 is not retried on the spot. The core stores when the window resets and gives the worker back. Scans also stop voluntarily when ten requests are left, to keep room for marking bookmarks as revisited.

**Other errors.** The HTTP client retries short outages. Longer ones move the next run back exponentially, up to an hour.

## Reminders

A **schedule** is a set of days, times and a number of items. Users have one or more default schedules. A service can have its own, and then the defaults no longer apply to it.

Each schedule has a `next_slot_at`: its next time, already converted to UTC. The scheduler handles everything that is due for one user in one transaction:

1. Lock the user's settings row (`FOR UPDATE SKIP LOCKED`).
2. For each due schedule, pick items from the services it covers.
3. Insert a reminder per item and a delivery per device.
4. Start the next interval of those items and set the next slot.

Claiming the user instead of a single schedule keeps the lock order simple, and schedules that are due together cannot pick the same item.

Either all of it happens or none of it, so a slot is neither lost nor handled twice, with any number of workers.

**What can come up.** Everything except items the user silenced, items in collections that are left out, and services that are paused. Revisited items follow the "revisited" setting instead of their collection, because marking one moves it to another collection in Raindrop. These rules are evaluated when choosing, so a change applies at once and touches no items.

**Order.** Postponed items come first on their date. Then the services take turns, the one reminded of least recently first, each with what has been due the longest. Without turns a library of thousands would bury a service with ten items.

`ReminderQueue` contains these rules. The scheduler and the "Coming up" list both use it, and tests compare the two.

**Pace.** The interval is therefore a minimum: with 500 bookmarks and one reminder a day, each comes round after 500 days, and all get their turn before one repeats.

**Postponing** counts in calendar days in the user's time zone. "Tomorrow" means from midnight, so it includes tomorrow's reminder at the same time.

**Downtime.** When several slots were missed, also by several schedules, only the latest counts, and only if it is less than three hours old. Nobody wants five notifications at once or a morning reminder at night.

**Time zones.** Times are stored as local time plus an IANA zone, and only the next slot is converted. "09:00" stays 09:00 across clock changes. A time skipped by a clock change moves past the gap. A repeated one fires once.

### Duplicate notifications

| Cause | Protection |
| --- | --- |
| Two workers see the same slot | Row lock, plus a unique index on user, slot and item |
| Two workers send the same delivery | Deliveries are leased before sending |
| A slow worker returns after its lease ran out | Its result only counts if the attempt number still matches |
| A worker dies after sending but before recording it | The message is sent again. The same `Topic` and notification `tag` make it replace the first one |

Exactly-once delivery over HTTP is impossible, so the last case cannot be ruled out, only made harmless. If the first notification was already dismissed, it can reappear.

Failed deliveries are retried with exponential backoff, respecting `Retry-After`, for up to 12 hours. A 404 or 410 from the push service deletes the subscription.

## Marking as revisited

The web request only writes to the database, so it is instant and works while Raindrop is down. The pending update is a set of columns on the item, which the worker picks up within seconds and passes to the service's adapter until it succeeds. Moving a bookmark to where it already is changes nothing, so repeating it is safe.

While it is pending, synchronisation does not touch the item's revisited state. Otherwise the old state read from Raindrop would undo what the user just did. After twelve failed attempts it is dropped, and the next full scan restores Raindrop's state.

The `Revisited` collection is found by ID, then by name, and created only if both fail. Renaming it in Raindrop is fine.

## Locking rules

- The settings row is the lock for everything that decides what comes up when: shared for user actions and sync, exclusive for the scheduler and for changing settings. Lock order is always settings, then schedules, then items. This rules out deadlocks between settings changes, user actions, sync and the scheduler.
- No HTTP calls while holding a lock, with one exception: refreshing an access token. Raindrop returns a new refresh token each time, so two simultaneous refreshes could invalidate each other. The connection row stays locked for that one call, which has a 20 second limit.

## Security

- **Tokens and push subscriptions** are encrypted with ASP.NET Data Protection. The keys live in a volume, not in the database, so a leaked database dump is not enough to use them. The key files themselves are not encrypted: protect the volume and its backups.
- **Sessions** use an HttpOnly, SameSite cookie. State-changing requests must be same-origin according to `Sec-Fetch-Site` or `Origin`, which browsers set and scripts cannot forge.
- **Push endpoints** come from the browser, and the server sends requests to them. Only the push services of the major browsers are accepted and redirects are not followed. Otherwise a user could make the server call internal addresses.
- **Deleting the account** removes every row belonging to the user. Raindrop does not document a way to revoke tokens, so access can additionally be withdrawn in the Raindrop.io settings.

### OAuth state

`state` protects the OAuth callback from being triggered by someone else. Raindrop's documentation does not mention it. The app always sends it and rejects a wrong value, but by default accepts a callback without one, as long as the same browser started signing in within the last ten minutes. If sign-in works with `RAINDROP_REQUIRE_OAUTH_STATE=true`, Raindrop returns the value and the setting should stay on.

### Web Push encryption

The common NuGet packages for Web Push depend on Portable.BouncyCastle, which is no longer maintained. What is needed on top of .NET's own ECDH, HKDF and AES-GCM is about 50 lines, so it lives in `WebPushEncryption.cs` and is tested against the example in RFC 8291.

## Limits

- Changes made in Raindrop appear after up to one sync interval. Deletions can take up to an hour.
- Whether `changedBookmarksDate` covers every kind of change is not documented. The daily full scan catches what it misses.
- Marking a bookmark as revisited moves it out of its collection, so from then on the collection choice no longer applies to it.
- A collection renamed or added in Raindrop without any change to a bookmark may only show up with the daily full scan.
- Notification buttons do not exist on every platform, iOS in particular. The app offers the same actions.
- The worker syncs one connection at a time. For many users, run more workers: `docker compose up -d --scale worker=3`.
