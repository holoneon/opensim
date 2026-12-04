# Grid IM history

The ROBUST IM history connector serves the two LLSD capabilities used by Linden Viewer 26.5-compatible clients. It records new avatar-to-avatar text IMs sent from a Holoneon region between local accounts after the IM transfer module reports success. This includes offline delivery when the configured transfer module reports success. It skips typing notifications, group IMs, scripted IMs and Hypergrid participants. Enabling the connector and enabling it on a region turns on recording for eligible messages from that region. The viewer transcript setting controls viewer sync.

## ROBUST

Apply [schema.sql](schema.sql) to the MariaDB database you choose for IM history. Give the ROBUST database user SELECT, INSERT and DELETE on that table. Add the connector to the same ROBUST process that handles local logins. Use an internal, firewalled port.

```ini
[ServiceList]
IMHistoryConnector = "${Const|PrivatePort}/OpenSim.Services.LLLoginService.dll:ImHistoryConnector"

[IMHistory]
Enabled = true
RetentionDays = 30
TokenHours = 8
ConnectionString = "Server=127.0.0.1;Database=opensim;User ID=imhistory;Password=REPLACE"
```

Set `OPENSIM_IM_HISTORY_AES_KEY` and `OPENSIM_IM_HISTORY_REGION_SECRET` in the ROBUST process environment. Generate two independent secrets, each with `openssl rand -base64 32`. Put only the region secret in the region process environments. To use different variable names, set `KeyEnvironment` on ROBUST and `RegionSecretEnvironment` on ROBUST and the regions. The AES key must be retained for as long as any rows or backups encrypted under it need to be recoverable.

## Regions

Add the following to the INI loaded by each participating region process. Use a private HTTPS endpoint or the existing protected WireGuard link for the internal URL.

```ini
[IMHistory]
Enabled = true
InternalBaseUrl = "http://ROBUST-WG-IP:8003/im-history/internal/"
PublicBaseUrl = "https://hg.holoneon.com/im-history/"
```

Expose only the two viewer routes via your HTTPS reverse proxy. Keep the listener and both internal routes private. Substitute your actual ROBUST backend.

```nginx
location ~ "^/im-history/(list|page)/[0-9a-f]{64}$" {
    access_log off;
    error_log /dev/null;
    client_max_body_size 16k;
    proxy_pass http://ROBUST-WG-IP:8003;
}

location /im-history/ {
    return 404;
}
```

The viewer gets the history URLs in the region seed-capability response. Keep that exchange on HTTPS too. Treat seed URLs, history URLs and HTTP body dumps as sensitive. The history URLs are bearer credentials. A region can obtain a token only with its private service secret and an existing authenticated local avatar's circuit credentials.

## Lifetime and validation

- Rows age out of queries once `RetentionDays` has elapsed. ROBUST deletes expired rows in batches every minute. Database backups have their own retention.
- Tokens are scoped to one login and checked against its presence. `TokenHours = 0` removes the time cap and makes tokens valid for as long as ROBUST still recognizes the session. A replacement local login, ended presence, or ROBUST restart invalidates old tokens. Region crossings reuse the original token and expiration. A viewer needs to log in again for a new token after expiry or restart. The fixed 8-hour default bounds bearer-token exposure even if a stale presence survives a disconnect.
- Message bodies and sender names are AES-256-GCM ciphertext in SQL. Participant IDs, message IDs and timestamps remain indexed. ROBUST and the regions can read IMs in transit, and viewer transcripts have their own lifetime.
- Archival is best effort. A history service failure does not interrupt IM delivery. Monitor the `[IM HISTORY]` warnings during rollout.

On a test grid with three local accounts, send an IM from A to B and confirm it appears in a fresh viewer profile. Send 101 messages to exercise the cursor. Verify that C's capability cannot read A and B's conversation even with the conversation ID and cursor. Confirm the old token fails after logout and replacement login, and that crossing a region does not extend expiry. Verify an expired row is excluded from list and history before the purge runs. Foreign accounts should receive no history capabilities.
