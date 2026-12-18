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

### Store the AES key as an encrypted systemd credential

For an existing archive, migrate the same Base64 key while the old ROBUST service is still running.
Run this as root on the ROBUST host. Adjust the service name and, if you customized
`KeyEnvironment`, the variable name in the script. The command pipes the existing
key directly to `systemd-creds` and leaves only an encrypted file on disk.

```bash
set -euo pipefail
umask 077
cred=/etc/credstore.encrypted/opensim-im-history-aes-key
install -d -m 0700 /etc/credstore.encrypted
pid=$(systemctl show robust.service -p MainPID --value)
tmp=$(mktemp "${cred}.XXXXXX")
trap 'rm -f -- "$tmp"' EXIT
python3 - "$pid" <<'PYTHON' | systemd-creds encrypt --name=opensim-im-history-aes-key - - >"$tmp"
import base64
import sys
from pathlib import Path

name = b"OPENSIM_IM_HISTORY_AES_KEY="
pid = int(sys.argv[1])
try:
    if pid < 1:
        raise ValueError
    entries = Path(f"/proc/{pid}/environ").read_bytes().split(b"\0")
    value = next(entry[len(name):] for entry in entries if entry.startswith(name))
    if len(base64.b64decode(b"".join(value.split()), validate=True)) != 32:
        raise ValueError
except (OSError, StopIteration, ValueError):
    sys.exit("Could not read a valid IM history AES key from the running ROBUST service.")
sys.stdout.buffer.write(value)
PYTHON
ln -- "$tmp" "$cred"
```

The final link fails if the destination already exists. Keep a separately protected
recovery copy of the existing key. A credential encrypted on one host may require
that host's systemd key, TPM, or both to decrypt.

Deploy the updated ROBUST build. In ROBUST's existing `[IMHistory]` section, set:

```ini
KeyCredential = opensim-im-history-aes-key
```

Add a drop-in for the ROBUST service:

```ini
[Service]
LoadCredentialEncrypted=opensim-im-history-aes-key:/etc/credstore.encrypted/opensim-im-history-aes-key
UnsetEnvironment=OPENSIM_IM_HISTORY_AES_KEY
```

Remove the AES key assignment from the old unit, drop-in or environment file. Leave
the separate region secret configured. Then run `systemctl daemon-reload` and
`systemctl restart robust.service`. Log in again and check that an existing IM can
be retrieved and a new IM can be archived. With `KeyCredential` set, a missing or
invalid credential stops the IM history connector from registering its endpoints.
Leaving `KeyCredential` unset retains support for the original environment setting.

### OpenBao Transit provider

Apply [openbao-migration.sql](openbao-migration.sql) to the existing IM history
database. The ROBUST database account also needs SELECT and INSERT on
`im_history_keys`. Back up this table along with `im_history`. It contains
wrapped keys. Keep the corresponding OpenBao Raft snapshots and unseal shares
available for recovery.

In ROBUST's existing `[IMHistory]` section, add:

```ini
KeyProvider = OpenBao
OpenBaoAddress = "http://10.99.0.71:8200/"
OpenBaoAllowHttp = true
OpenBaoTransitMount = transit
OpenBaoTransitKey = holoneon-im-history
OpenBaoCacheSeconds = 300
```

The HTTP setting is for the WireGuard-only proof of concept. With TLS, set
`OpenBaoAddress` to the certified HTTPS address, trust its issuing CA on ROBUST,
and omit `OpenBaoAllowHttp`. OpenBao requests carry a token and can return a
plaintext data key. With HTTP, WireGuard peers that forward the traffic can see
both.

Supply an OpenBao token scoped to `transit/datakey/plaintext/holoneon-im-history`
and `transit/decrypt/holoneon-im-history`, each with the `update` capability.
Do not use the root token. By default ROBUST reads the token from
`opensim-im-history-openbao-token` under `CREDENTIALS_DIRECTORY`. For a systemd
encrypted credential, add a line to the ROBUST service drop-in:

```ini
[Service]
LoadCredentialEncrypted=opensim-im-history-openbao-token:/etc/credstore.encrypted/opensim-im-history-openbao-token
```

Alternatively, set `OpenBaoTokenFile` to the absolute path of a protected file
readable by ROBUST. Replace it atomically when rotating the token. ROBUST reads
the file on each OpenBao request. This version expects an operator or credential
agent to supply and refresh the scoped token. For an encrypted systemd credential,
refresh the encrypted file and restart ROBUST so systemd loads the new value.

Keep the existing `KeyCredential` or `KeyEnvironment` value as long as you need
to read legacy rows. They have a NULL `key_day`. New messages use the key for the
UTC date of archival. The plaintext daily key is held in ROBUST memory for up to
the cache TTL for reuse. An unavailable OpenBao key causes the archive request
to fail and the live IM can still be delivered. A history page requiring an
unavailable key returns HTTP 503.

To revert new writes, set `KeyProvider = Local` and keep the OpenBao settings,
token and migration in place so existing OpenBao rows remain readable. Move a
Transit key only with its original wrapping material and mount/key name. Keep
wrapped daily keys while backups that reference them can be restored. The normal
message retention job does not remove wrapped key records.

### AWS KMS provider

Apply [aws-kms-migration.sql](aws-kms-migration.sql) to the IM history database.
Give ROBUST SELECT and INSERT on `im_history_aws_keys`. Keep the OpenBao migration
and settings if you have OpenBao rows to read. Back up the AWS wrapped-key table
alongside the IM table and keep the AWS wrapping key available for restores.

```ini
[IMHistory]
KeyProvider = AwsKms
AwsKmsKeyArn = "arn:aws:kms:us-west-2:ACCOUNT_ID:key/KEY_ID"
AwsKmsProfile = holoneon-im-history
AwsKmsProfilesFile = "/etc/opensim/aws-im-history-credentials"
AwsKmsCacheSeconds = 300
```

Use a symmetric KMS key ARN. ROBUST derives the AWS region from the ARN. Give the
workload role `kms:GenerateDataKey` and `kms:Decrypt` on that ARN. The KMS key
policy must authorize that role directly or allow delegation through IAM.
Requests use the non-secret encryption context `purpose=opensim-im-history`
and `utc-day=YYYY-MM-DD`.

For IAM Roles Anywhere, install the AWS signing helper on the ROBUST host and
configure a named profile in the specified AWS shared credentials file. Example
using the shared credentials file section syntax:

```ini
[holoneon-im-history]
credential_process = /usr/local/bin/aws_signing_helper credential-process --certificate /etc/opensim/aws-client.crt --private-key /etc/opensim/aws-client.key --trust-anchor-arn TRUST_ANCHOR_ARN --profile-arn ROLES_ANYWHERE_PROFILE_ARN --role-arn ROLE_ARN
```

Allow the ROBUST service account to read the profile and certificate material.
The helper returns temporary credentials to the AWS SDK. Keep the client
private key out of ordinary backups. The AWS profile file, if supplied, must be
readable by the service. Leaving it unset uses the SDK's default profile lookup.

The first AWS archive write of a UTC day stores one wrapped data key. If there
are already OpenBao records that day, their separate key stays readable.
Keep the original local AES key for local rows and keep each external provider
configured until its rows and any backups you need have aged out. Keep the same
KMS key ARN for existing AWS rows. KMS rotation under the same ARN preserves
access. If an uncached AWS key is unavailable, archive and history requests
using it fail without a fallback. Live IM delivery can continue.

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
