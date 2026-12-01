# 0015. Token rotation revokes the old token at once and re-publishes discovery

- Status: Accepted
- Date: 2026-12-01

## Context

[ADR 0012](0012-api-token-hashed-and-encrypted.md) stores one API token per client, as a hash and an encrypted copy, and left rotation as a follow-up. That follow-up also has to recover a token whose encrypted copy can't be decrypted. Rotation is an admin action on the Integration page (spec §8.3 "Rotation", AC75). Two things had to be decided:

- What happens to the old token. While the integration hasn't got the new one yet, its requests with the old one fail.
- How the new token reaches the integration with no manual step.

The Supervisor and HA source (checked 2026-12-01) shows how discovery behaves:

- **Supervisor, `supervisor/discovery/__init__.py`, `Discovery.send`.** It matches a message by app and service only (`config` and `uuid` are `compare=False`). A POST with a changed config reuses the existing message and its uuid, replaces the config, saves it and pushes it to HA. An identical config that HA already got is not pushed again.
- **Supervisor, `Discovery.remove`.** A DELETE sends HA a removal push. The next POST then gets a new uuid.
- **HA Core, `homeassistant/components/hassio/discovery.py`.** HA fetches the message on each push and calls `discovery_flow.async_create_flow` with source `hassio`. Its de-duplication only skips a flow when one with identical data is already in progress, so a changed token always starts a new flow. On a removal push, HA deletes the config entries whose unique id is the message's uuid.
- **The integration's `async_step_hassio`.** It finds its entry by a fixed unique id, updates the token and reloads.
- **HA Core, `config_entries.py`, `async_reload`.** It aborts a reauth flow that is in progress for the entry.

## Decision

- **One token, no grace period.** Rotation replaces both columns on the same `ApiClient` row in one commit, and from that commit the old token gets `401`. A token is rotated because it may have leaked, and a grace period would keep the leaked token working. It would also need a second hash column with an expiry, and verification against both.
- **Re-publish, don't delete.** After the commit, the add-on POSTs discovery once for the same service with the new token. It doesn't DELETE the old message first. The Supervisor keeps the uuid and pushes the changed config, and the integration updates itself. A DELETE would add a removal push and change the uuid, and it would remove the entry of an integration that used the uuid as its unique id.
- **The fallback is reauth.** If that POST fails, or there is no Supervisor, the rotation still holds. The integration gets `401` and HA asks the user to re-authenticate, with the token from **Reveal**. The page says so.
- **A rotation supersedes a start-up publication that is still retrying.** Publications are numbered, and only the latest may make an attempt or record a status. Attempts are serialised, so a retry with the old token can't overwrite the new one at the Supervisor.

## Alternatives considered

- **Grace period (old and new token both valid for N minutes).** It removes the short window of `401`s while the integration reloads, but it keeps a possibly leaked token alive, and it needs a schema change. It isn't worth it for a rare action that the integration recovers from within seconds.
- **Retry the publish in the background, as at start-up.** The admin would get no definite answer on the page. The next add-on start re-publishes anyway, and reauth covers the gap.
- **Show the new token straight after rotating.** Showing it is kept to **Reveal**, which is audited on its own (AC82), so a token is never shown without a reveal entry.

## Consequences

- Between the commit and the integration's reload (normally a few seconds), HA's requests with the old token fail with `401`. A `notify` call in that window fails, and the add-on doesn't retry it. The integration's reauth flow may start, and the reload aborts it.
- The integration must keep its fixed unique id and must not set `single_config_entry`. Otherwise HA aborts the discovery flow before `async_step_hassio` runs, and rotation always falls back to reauth.
- The Supervisor's push is asynchronous. "Re-published" on the page means the Supervisor accepted the message, not that HA has processed it. If HA isn't running, it gets the message when it starts.
