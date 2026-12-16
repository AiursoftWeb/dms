# SSH signature authentication

[Back to README](../README.md)

SSH signature authentication is disabled by default. It adds short-lived API sessions alongside existing Local/OIDC authentication and personal API keys. It does not replace CLI login or require existing CLI, Web or Android clients to upgrade. It does not sign individual commands or require a YubiKey for every approval.

## Controller configuration

Back up the database and deploy the Controller with the SQLite or MySQL authentication migrations before enabling this feature:

```json
{
  "Dms": {
    "SshAuthentication": {
      "Enabled": true,
      "Audience": "https://dms.example.com/",
      "ChallengeSeconds": 60,
      "SessionMinutes": 10
    }
  }
}
```

`Audience` is an explicitly configured HTTPS address, not a value inferred from the request Host header. Controllers sharing a database should use consistent settings. Challenges support 30–120 seconds and sessions support 1–30 minutes. Sessions do not renew automatically. Configuration reload depends on the configuration provider; environment variable changes require a restart.

Register and verify an OpenSSH public key under **Settings → Personal → SSH public keys**, then copy its Key ID. Do not upload the private key. Ordinary SSH keys prove possession of the private key but do not prove user presence. Authentication with `sk-*` keys requires the signed user-presence (UP) flag and records user verification (UV) and the counter. These fields do not establish the hardware manufacturer.

## Manual authentication

For automated CLI login, see [SSH-signature login](cli-and-agent.md#ssh-signature-login). The SDK exposes `SshAuthenticationClient` for challenge and session exchange; applications supply their own signing interaction. For manual troubleshooting, the following Bash example uses `curl`, `jq` and OpenSSH. It stores the challenge, signature and session response in a private temporary directory and removes them on exit. It does not place a private key or token in command arguments or overwrite `~/.DMS/auth.json`.

```bash
(
  set -euo pipefail
  umask 077
  SERVER=https://dms.example.com
  KEY_ID=replace-with-your-verified-key-id
  IDENTITY="$HOME/.ssh/id_ed25519"
  WORK=$(mktemp -d)
  trap 'rm -rf -- "$WORK"; unset SSH_SESSION' EXIT

  jq -n --arg key "$KEY_ID" '{KeyId:$key}' |
    curl --fail-with-body -sS -H 'Content-Type: application/json' \
      --data-binary @- "$SERVER/api/v1/dms/auth/ssh/challenge" > "$WORK/challenge.json"

  # Sign the exact UTF-8 message without adding a newline.
  jq -j '.Data.Message' "$WORK/challenge.json" > "$WORK/message"
  NAMESPACE=$(jq -r '.Data.Namespace' "$WORK/challenge.json")
  ssh-keygen -Y sign -n "$NAMESPACE" -f "$IDENTITY" "$WORK/message"

  jq -n --arg id "$(jq -r '.Data.ChallengeId' "$WORK/challenge.json")" \
    --rawfile signature "$WORK/message.sig" '{ChallengeId:$id,Signature:$signature}' |
    curl --fail-with-body -sS -H 'Content-Type: application/json' \
      --data-binary @- "$SERVER/api/v1/dms/auth/ssh/session" > "$WORK/session.json"

  SSH_SESSION=$(jq -er '.Data.AccessToken' "$WORK/session.json")
  printf 'Authorization: Bearer %s\n' "$SSH_SESSION" |
    curl --fail-with-body -sS --header @- "$SERVER/api/v1/dms/access/identity"
)
```

For ssh-agent signing, `IDENTITY` can point to the public key file matching the registered Key ID; OpenSSH then requests the signature from the agent. Select the exact key, not merely the first key of a matching algorithm. A raw ssh-agent signature is not a complete SSHSIG envelope.

### API responses and limits

These endpoints use the standard `DmsResponse` envelope with `Code`, `Message` and `Data`. Successful responses place the following fields in `Data`; errors retain the HTTP status and provide `Code` and `Message`.

| Endpoint | Fields in `Data` |
| --- | --- |
| `POST /api/v1/dms/auth/ssh/challenge` | `ChallengeId`, `Message`, `Namespace`, `ExpiresAt` |
| `POST /api/v1/dms/auth/ssh/session` | `AccessToken`, `ExpiresAt`, `TokenType` |

Challenge requests accept either the existing `{ "KeyId": "<registration-id>" }` input or `{ "PublicKey": "<OpenSSH public key>" }`. Public-key lookup requires exactly one verified, unrevoked registration; no match returns 401, and multiple matches return 409 without listing accounts or registration IDs. Clients can disambiguate by providing both `KeyId` and `PublicKey`; the selected registration must match that public key. This lookup does not authenticate the caller: session exchange still requires a valid signature. The SDK provides `ChallengeByPublicKeyAsync` alongside the existing ID-based method. Public-key lookup requires an updated Controller; clients do not fall back to API keys on older servers.

Responses are not cached. Anonymous authentication requests are limited to 12 per source IP per minute and four concurrent requests across the Controller process. Each key may have up to five unexpired challenges, with at most three verification attempts per challenge. Review trusted forwarding configuration when deploying behind a proxy; do not trust client-supplied forwarding headers without validating the proxy boundary.

## Sessions and permissions

Session tokens use the `dmss_` prefix. The database stores only token hashes. Sessions are bound to the user, registered key, configured Controller audience, account security stamp and expiry. Authentication rechecks account lockout, key revocation and session revocation. Existing RBAC and Lockbox checks continue to determine authorization.

All human DMS API controllers using `HumanApiSchemes` (`/api/v1/dms`, `/api/v1/dms/artifacts`, `/api/v1/dms/box-secrets` and `/api/v1/dms/database-secrets`) accept these sessions. Secret endpoints continue to require HTTPS, existing RBAC permissions and independent approval where applicable. Agent-only endpoints remain restricted to `DmsKey`. Approval-update long polling revalidates the session before querying and when returning after a timeout.

A session token remains a Bearer credential: anyone who obtains it may be able to use it until it expires or is invalidated. Use HTTPS and keep tokens out of logs, tickets and chat. Non-development environments reject HTTP requests to the signature authentication endpoints.

## Audit records

`ssh-auth.succeeded` links the challenge, Key ID, fingerprint, session and verified UP/UV/counter evidence. Signature or account validation failures for a recognized challenge produce `ssh-auth.failed`. Missing, expired or replayed challenges and rate-limit rejections return errors without creating an unbounded failure audit trail.

Operations audited through `AccessService` attach the session, Key ID and authentication event when using an SSH session. Existing authentication audit formats remain unchanged. Authentication events are stored in the relational `AuditEvents` table; they are not automatically copied into the workflow ClickHouse archive. A signature login is not evidence that the user signed an individual approval's contents.

## Test environment

Signature tests invoke `/usr/bin/ssh-keygen` for both signing and verification, matching the Controller runtime. Provision `openssh-client` in the environment that runs `dotnet test` before starting CI. For a shell executor, provision the Runner host; for a container executor, provision its test image. Installing it only in the application's Docker image does not make it available to the separate CI test job.

On Debian or Ubuntu, the Runner administrator can provision the dependency with:

```sh
apt-get update
apt-get install -y --no-install-recommends openssh-client
test -x /usr/bin/ssh-keygen
```

The Runner environment supplies this dependency. CI does not install or update external tools, and missing OpenSSH must not cause signature tests to be silently skipped. HTTP-based authentication integration tests explicitly select Development; a separate Production test verifies that plain HTTP remains forbidden.

## Retiring static personal API keys

Once users have migrated to SSH-signature sessions (CLI) and OIDC (Web and Android), administrators can retire human static personal API keys (`dmsu_`) gradually by role or globally without affecting Agent (`dmsa_`), join (`dmsj_`) or enrollment (`dmsr_`) credentials:

```json
{
  "Dms": {
    "PersonalApiKeys": {
      "Disabled": false,
      "DisabledRoles": ["Administrators"]
    }
  }
}
```

Set `Disabled` to `true` (or `Dms__PersonalApiKeys__Disabled=true`) to reject all `dmsu_` authentication across human APIs (including in-flight approval-update long polls) and advertise `SupportsPersonalApiKey: false` on `/api/v1/config`. Affected users cannot create or edit personal API keys, but can still view `/DmsAccess/Keys` to revoke remaining legacy keys.

## Disable and invalidate

Set `Enabled` to `false` to reject new challenges, session exchanges and authentication using SSH sessions. Existing authentication methods remain available. Keep the additive database migrations in place; do not drop the new tables as part of disabling this feature. Disabling authentication does not roll back workflows that have already started.

Re-enabling the feature may restore sessions that have not expired or been revoked. To invalidate them permanently, set their `RevokedAt` value to the current UTC time or wait for all sessions to expire before re-enabling.

The existing background cleanup job removes challenges and sessions one day after expiry. Audit records are retained separately. Validate real YubiKey touch/PIN behavior, both supported security-key algorithms, MySQL concurrency and reverse-proxy HTTPS behavior in the deployment environment; software signature tests do not replace hardware validation.
