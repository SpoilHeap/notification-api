# Notification API

Sends notifications from Home Assistant to people and groups over **Telegram** and **SMS** (SMS.to).
Automations name a recipient (`contact:alice`, `group:family`) and a priority. The add-on decides
which channels to use and holds every phone number, chat ID and provider key, so Home Assistant never sees them.

## Installation

1. **Settings → Add-ons → Add-on Store → ⋮ → Repositories**, add
   `https://github.com/SpoilHeap/notification-api`.
2. Install **Notification API** and start it.
3. On the add-on's **Info** tab, switch on **Show in sidebar**, then open **Notifications** from the
   sidebar. It's visible to administrators only. You can also use **Open Web UI** on the same tab.

## Configuration

Everything is configured in the add-on's web UI: contacts, groups, channel credentials and retention.
The add-on has no options in this tab.

## Contacts and groups

Home Assistant never sees phone numbers. Automations name a **handle** instead: `contact:alice` for one
person, `group:family` for a group. You set these up in the add-on's web UI.

### Add a contact

1. Open **Contacts**, enter a **handle** (lower-case letters, digits and `_`, e.g. `alice`) and a
   **name**, then click **Create contact**. The handle can't be changed later, because automations use it.
   A contact and a group may have the same handle (`contact:family` and `group:family`).
2. On the contact's page, enter the **SMS number** in international form: `+`, the country code and
   the number, e.g. `+353 86 123 4567` (spaces, dashes and brackets are fine). It's stored without them
   and shown masked from then on.
3. Under **Routing**, tick the channels to use for each priority (`low`, `normal`, `high`, `critical`).
   Only channels the contact has set up can be ticked, and a priority with nothing ticked sends nothing
   to that contact. Removing the SMS number also removes SMS from the routing.

To reach the contact on Telegram, link their Telegram chat: see [Link a contact's Telegram](#link-a-contacts-telegram).

### Add a group

1. Open **Groups**, enter a handle (e.g. `family`) and a name, and click **Create group**.
2. On the group's page, pick contacts or other groups under **Add a member**. Groups can be nested, and
   someone who is in two of the groups receives the message twice. A group can't contain itself,
   directly or through other groups: the page says which groups would form the loop.

### Rename or delete

Changing a name keeps the handle, so automations keep working. **Delete** shows the groups the contact
or group is in before you confirm, and removes it from them. Deleting a group doesn't delete its
members. Automations that still send to a deleted handle will fail.

Creating, renaming or deleting a contact or group updates the integration's entities within about
30 seconds, without restarting Home Assistant.

### Audit log

**Audit log** lists every change made in the web UI, newest first, with the Home Assistant user who
made it. Phone numbers are masked there too. Entries are kept for the retention period (see
[Retention](#retention)).

### Send a test message

A contact's page has **Send test SMS…** next to their number and **Send test message** under
Telegram. Each sends *"Notification API: Test message from Notification API."* to that contact
straight away, and the page shows whether SMS.to or Telegram accepted it, or the error they gave (for
example `Telegram answered HTTP 403: Forbidden: bot was blocked by the user`). An SMS costs money, so
it asks you to confirm first. A test isn't a notification: it isn't retried, isn't listed by the API
and fires no event in Home Assistant, but it is recorded in the audit log. The buttons are greyed out,
with the reason, until the contact has a number (or is linked to Telegram) and the channel is set up on
**Settings**.

## Telegram

Telegram messages come from **your own bot**, which you create in Telegram in a minute:

1. In Telegram, open [@BotFather](https://t.me/BotFather) and send `/newbot`.
2. Choose a **name** (what people see, e.g. *Home alerts*) and a **username** ending in `bot`
   (e.g. `smith_home_alerts_bot`).
3. BotFather answers with a **token** like `123456789:AAH…`. Treat it like a password: anyone with it
   can send messages as your bot.
4. Open the add-on's **Settings** page, paste the token under **Telegram** and click
   **Save Telegram bot token**.

The add-on checks the token with Telegram before saving it. A token Telegram rejects is refused with
Telegram's answer (for example `Telegram answered HTTP 401: Unauthorized`) and nothing is saved. Once
saved, the page shows the bot as `@<username>` and the token masked; it's stored encrypted, never shown
again and never written to the log. Messages are sent with the title in bold, link previews off, and
cut to Telegram's limit of 4096 characters (ending with `…`) when they're longer.

**Changing the bot.** Pasting a token for a *different* bot shows a warning first, because a bot can
only message people who pressed **Start** on it: contacts linked to the old bot have to link again.
Their Telegram details and routing are kept, and links not used yet stop working (they're for the old
bot). Confirm within 15 minutes, or paste the token again. A new token for the *same* bot (after
`/revoke` in BotFather) is saved without a warning.

**Remove Telegram bot token** stops Telegram sending: Telegram deliveries then fail with "Telegram is
not configured" until a token is saved again. Linked contacts stay linked.

### Link a contact's Telegram

A contact's Telegram chat can only be added by the person themselves, through a one-time link (nobody
types a chat id):

1. Save the bot token first (above). Until then **Link Telegram** on the contact's page is greyed out.
2. On the contact's page, click **Link Telegram**. The page shows a link like
   `https://t.me/<your bot>?start=…`, a **Copy** button and a QR code.
3. Send the link to the person, or let them scan the QR code with their phone. They open it in
   Telegram and press **Start**.
4. Within a few seconds the bot answers *"You're linked as <name>. Notifications from Home Assistant
   will arrive here."* and the page shows **Linked**. Reload it to tick Telegram in the routing.

A link works **once**, for **24 hours**, and only the newest link of a contact works: clicking
**Link Telegram** again replaces the previous one. A used or expired link gets the answer *"This link
has expired or was already used. Ask for a new one."* and changes nothing. The page shows when the
contact was linked, never their chat id.

**Re-link Telegram** makes a new link for an already linked contact, for example when they get a new
phone number or account: their new chat replaces the old one and the routing is kept. **Remove
Telegram** unlinks them, takes Telegram out of their routing and cancels any link of theirs not used
yet; the bot doesn't tell them.

The bot only answers private chats. Anything else people send it gets *"This bot sends notifications
from Home Assistant. To receive them, open the link you were given."*, and messages in groups are
ignored.

The add-on fetches the bot's messages itself (long polling), so nothing needs to be reachable from the
internet. Only one program can do that per bot: if the log shows *409 Conflict*, another program is
using the same bot token, or a webhook is set for the bot. Stop the other program (or delete the
webhook) and linking works again by itself; the add-on never removes a webhook.

## SMS (SMS.to)

SMS messages are sent through [SMS.to](https://sms.to). In your SMS.to account, create an API key, then
open the add-on's **Settings** page and enter it under **SMS.to**, with an optional **sender ID** (what
the phone shows as the sender: up to 11 letters or digits, or a phone number; leave it blank for your
account's default, and note that some countries require a registered sender ID). The key is stored
encrypted and only ever shown masked. To change the sender ID only, leave the key blank. Changes apply
to the next message, with no restart.

Until a key is saved, SMS deliveries fail with "SMS.to is not configured". SMS.to accepting a message
counts as sent: delivery reports from the phone network aren't tracked.

## Sending and retries

Home Assistant sends a notification to handles with a priority. Each contact's routing for that
priority decides the channels (an automation can override them), and only set-up channels are used.
The add-on answers at once and sends in the background. A failed send is tried again 3 more times,
30 seconds apart; after that it counts as failed, and the integration fires
`notification_api_delivery_failed` with the error. Successful sends fire
`notification_api_delivery_sent`. Messages waiting to be sent or retried survive a restart of the
add-on. A message that was being sent at the very moment the add-on crashed is reported as failed
rather than sent again, so nobody gets it twice. A Telegram error such as a bot the person blocked is
retried like any other failure and then reported with Telegram's answer.

The add-on's API also reports each notification's deliveries by its id (status, attempts and the last
error, never the message or addresses), and whether SMS and Telegram are configured. SMS counts as
configured once an API key is saved, whether or not the key works, and Telegram once a bot token is
saved.

## Retention

Sent notifications, their delivery details and the audit log are kept for **30 days** by default.
Change it under **Retention** on the **Settings** page, from 1 to 365 days. Once a day (and a minute
after the add-on starts) older ones are deleted; a notification still being sent or retried is kept
until it's done. Telegram links that expired without being used are deleted at the same time.
Contacts, groups and settings are never deleted by this.

## Home Assistant integration

The companion integration (`notification-api-ha`, installed through HACS) is discovered automatically
once the add-on is running. It provides `notify.*` entities and the `notification_api.send` action.

If Home Assistant doesn't offer the integration under **Settings → Devices & services → Discovered**,
open the add-on's **Integration** page. It shows whether discovery worked and, for manual setup, the
host, port and API token (click **Reveal API token**). Treat the token like a password.

**Rotating the API token.** If the token may have leaked, or the page says the stored token can't be
decrypted, click **Rotate token…** on the **Integration** page and confirm. The old token stops working
at once. The add-on re-publishes discovery with the new token, and Home Assistant normally updates the
integration by itself within a few seconds. Anything Home Assistant sends in those seconds (for
example a notification) fails and isn't retried. The page then says whether discovery was
re-published. If it wasn't, or the add-on isn't running under the Supervisor, Home Assistant asks
you to **re-authenticate** the integration. Click **Reveal API token**
and paste the new token there. Rotating is recorded in the audit log, without the token.

When the integration is set up, it registers a webhook so the add-on can send it delivery and
recipient events. The **Integration** page shows the registered webhook, and **Send test event**
sends a signed `webhook.test` event to it and shows Home Assistant's answer (the HTTP status, or the
error). Events are best-effort: if Home Assistant can't be reached, the event is logged and dropped.

Events need Home Assistant to serve **plain HTTP** on its own port. The webhook is called at
`http://homeassistant:<port>` on the internal Supervisor network. If Home Assistant itself has
`ssl_certificate` set, the certificate won't match that hostname and events fail. That setup isn't
supported yet. Nabu Casa or a reverse proxy in front of Home Assistant is fine.

## Data and backups

Contacts, settings and encrypted credentials are stored in the add-on's `/data`, which is included
in Home Assistant backups. Use encrypted backups.
