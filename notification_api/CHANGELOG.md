# Changelog

All notable changes to this add-on are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [SemVer](https://semver.org/).

## [0.10.0] - 2026-12-01

### Added
- **Rotate token** on the Integration page. After a confirmation step it replaces the API token, and the old token stops working at once. It then re-publishes discovery so Home Assistant updates the integration with the new token. The page shows whether that worked. If it didn't, or there's no Supervisor, Home Assistant asks you to re-authenticate the integration, using the new token from **Reveal API token**. Rotating also recovers a stored token that can't be decrypted. Each rotation is recorded in the audit log (action `Rotate`), and the token never appears in the log or the audit log.

### Changed
- Discovery errors in the log now point to the Integration page for re-authenticating as well as for manual setup.

## [0.9.0] - 2026-12-01

### Added
- **Retention** on the Settings page: notifications, their delivery details and audit log entries are kept for 30 days by default, changeable from 1 to 365 days. Changing it is recorded in the audit log.
- **Daily clean-up:** once a day, and a minute after the add-on starts, notifications (with their deliveries) and audit entries older than the retention period are deleted, and so are Telegram links that expired unused. A notification with a message still being sent or retried is kept until it's done. `GET /api/v1/notifications/{id}` answers `404` for a deleted one. The counts are written to the log.
- **Send test** on a contact's page: **Send test SMS…** and **Send test message** (Telegram) send a short test message to that contact at once and show whether SMS.to or Telegram accepted it, or their error. A test SMS asks for confirmation first, because SMS.to charges for it. Tests aren't queued or retried, aren't notifications and fire no events; each one is recorded in the audit log (with the number masked). The buttons are greyed out with the reason until the contact has a number or is linked, and the channel is set up.

### Changed
- The database gets a new migration on start (the retention setting, and audit log times stored as numbers so old entries can be found).

## [0.8.0] - 2026-11-29

### Added
- **Telegram bot token** on the Settings page, with instructions for creating a bot with @BotFather. The token is checked with Telegram before it's saved (a rejected token is refused with Telegram's answer), stored encrypted, shown masked with the bot's `@username`, and never logged. Saving a token for a different bot asks for confirmation first (within 15 minutes), because contacts linked to the old bot must link again; confirming it cancels the links not used yet. Saving and removing it are recorded in the audit log.
- **Sending through Telegram:** Telegram deliveries are sent by the bot, with the title in bold, HTML escaped, link previews off, and messages longer than Telegram's 4096 characters cut with a trailing `…`. Telegram's message id is stored. Telegram errors (for example a bot the person blocked) are retried and then reported with Telegram's answer; with no token saved they fail with "Telegram is not configured".
- `GET /api/v1/channels` reports Telegram as configured while a bot token is saved.
- **Linking Telegram:** **Link Telegram** on a contact's page shows a one-time `t.me` link with a Copy button and a QR code. When the person opens it and presses **Start**, the bot confirms and the page switches to **Linked** within a few seconds. A link works once, for 24 hours, and only the newest one works; used or expired links get a polite answer. **Re-link Telegram** replaces the chat, and **Remove Telegram** unlinks it, takes it out of the routing and cancels the contact's unused links. The page shows the linked date, never the chat id. Creating a link and linking are recorded in the audit log, without the link's token.
- The add-on fetches the bot's messages by long polling while a bot token is saved, and restarts that within seconds when the token changes. Errors are retried with a growing pause (5 s up to 60 s) and logged once per run of failures; a `409 Conflict` (another program using the bot, or a webhook) is explained in the log.

### Changed
- Telegram shows **Not linked** instead of "coming soon" on the contact page, and routing can use Telegram once the contact is linked.
- The database gets new migrations on start (the Telegram bot settings, and Telegram link tokens).

## [0.7.0] - 2026-11-28

### Added
- `GET /api/v1/notifications/{id}` returns a notification's priority, tag, source and creation time, and the current state of each delivery in the order of the `202` answer: status, attempts, the last error, and when it was last tried, is next due and finished. It never returns the message, title or addresses. An unknown id gets `404`.
- `GET /api/v1/channels` reports whether each channel is configured: SMS once an SMS.to API key is saved on the Settings page. Telegram shows as not configured until it arrives.

## [0.6.0] - 2026-11-27

### Added
- **Sending:** `POST /api/v1/notify` accepts a notification for contact and group handles and answers `202` at once with one delivery per contact, path and channel. Nested groups are expanded, duplicates are kept, and each contact's routing (or the request's `channels`) picks the channels, using only set-up endpoints. Unknown handles and invalid requests are refused with field errors (`400`), and a request that would deliver nothing gets `422`. Repeating an `idempotency_key` within 24 hours returns the first answer and sends nothing new.
- **Delivery in the background:** messages are queued in the database and sent by a background worker, each on its own. A failed send is retried 3 times, 30 seconds apart (`Delivery:MaxRetries`, `Delivery:RetryInterval`). Waiting messages survive restarts; a send cut off by a crash is reported as failed, never repeated.
- **SMS through SMS.to**, with the API key and sender ID on the new **Settings** page. The key is stored encrypted and shown masked, and changes are recorded in the audit log.
- `delivery.sent` and `delivery.failed` events to Home Assistant, with the notification and delivery ids, contact, via, channel, tag, source and (for failures) the error.

### Changed
- The database gets a new migration on start (notifications, deliveries and settings).

## [0.5.0] - 2026-11-27

### Changed
- Redesigned web UI in the style of Home Assistant's default theme: a top bar with tabs, cards, tables, pill buttons, coloured notices and status badges, and clearer validation errors. It follows the light or dark setting of the browser or phone, and works offline (no fonts or scripts are downloaded). On narrow screens, such as the Home Assistant mobile app, lists show one entry per block and nothing scrolls sideways.

## [0.4.0] - 2026-11-27

### Added
- **Contacts** page: create a contact with a permanent handle (`contact:alice`) and a name, then set its SMS number and choose which channels each priority uses. SMS numbers are checked and stored in international (E.164) form, and only ever shown masked (`+3538****567`). Telegram shows "Not linked — coming soon" until Telegram linking arrives.
- **Groups** page: create groups of contacts and other groups. Adding a group that would create a loop (a group inside itself, directly or through other groups) is refused with a message that shows the loop.
- Deleting a contact or group first shows which groups it belongs to, then removes it from them. Deleting a group never deletes its members.
- **Audit log** page: every change in the web UI, newest first, with the Home Assistant user who made it. Phone numbers are masked. Revealing the API token and sending a test event are recorded too.
- `GET /api/v1/recipients` now lists every contact and group (handle, name and type only), contacts first. Its revision and ETag change when a contact or group is created, renamed or deleted.
- A `recipients.changed` event is sent to Home Assistant after each of those changes.

### Changed
- Webhook events are now sent in the background, so saving in the web UI never waits for Home Assistant.
- The database gets a new migration on start (contacts, groups and the audit log).

## [0.3.0] - 2026-11-27

### Added
- `PUT`, `GET` and `DELETE /api/v1/webhook`: the integration registers the webhook that events go to. The shared secret is stored encrypted and is never returned or logged.
- Signed events to the webhook (`X-Notification-Api-Timestamp` and `X-Notification-Api-Signature`, HMAC-SHA256). One attempt with a 5 s timeout and no retry; failures are logged.
- **Send test event** on the **Integration** page: sends a `webhook.test` event and shows Home Assistant's answer. The page also shows the registered webhook.
- `GET /api/v1/recipients`, with a `revision` that is also sent as the `ETag`. `If-None-Match` with the current ETag answers `304 Not Modified`. The list is empty until contacts and groups exist.
- `instance_id` in `GET /api/v1/ping`: a UUID created with the database and never changed, so the integration can tell a reinstalled add-on from a new token.

### Changed
- The database gets a new migration on start (webhook registration time and the instance row).

## [0.2.0] - 2026-11-27

### Added
- Supervisor discovery: on every start the add-on announces itself to Home Assistant as `notification_api`, with its host, port and API token, retrying a few times if the Supervisor isn't reachable.
- API token for the Home Assistant integration, generated on first start. It's stored hashed for verification and encrypted for re-publishing; it never appears in the log.
- `GET /api/v1/ping`, which the integration uses to check its token.
- **Integration** page in the web UI: discovery status, plus the host, port and API token for setting up the integration by hand if discovery fails.
- SQLite database in `/data`, created and migrated automatically on start.

### Changed
- Every endpoint now needs explicit authentication. The web UI and its assets answer only through Home Assistant Ingress (403 otherwise), `/api/v1` needs the bearer token (401 otherwise), and `/health` stays open for the container health check.

## [0.1.0] - 2026-11-27

### Added
- Initial scaffold: .NET 10 web app with Ingress support and a health endpoint.
