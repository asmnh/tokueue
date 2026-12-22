# Connect the Tokueue dashboard to Zitadel

## Choose the access mode before startup

With `Oidc__Authority`, `Oidc__ClientId` and `Oidc__Audience` all absent or empty, everyone who can reach the dashboard API shares full global administrator access. This includes changing validators, revoking keys and reading recoverable credentials. Protect both `/status` and `/api/status` and their subpaths. Only use shared mode on a trusted network. Inference still requires a bearer API key.

Shared access creates no accounts. Removing all three settings on a previously secured instance reopens administration to everyone. Stored accounts and permissions remain in PostgreSQL. Any nonempty value, including whitespace, disables shared mode. Partial or invalid settings leave sign-in unavailable and status data protected. Restart after configuration changes.

**The first OIDC account created becomes global administrator.** Restrict the identity provider application to the intended owner before enabling sign-in. Have that person open the dashboard and verify the subject and role before allowing others in. Health probes alone do not create accounts. Changing issuer or temporarily switching to shared mode does not reset first-admin provisioning.

With OIDC enabled, the dashboard uses a browser authorization code flow with PKCE. Tokueue validates the Zitadel JWT access token directly. It issues no session cookie or replacement token. The inference endpoints still require a Tokueue API key.

The dashboard sends `X-Tokueue-Dashboard: 1` on writes. Include this header on POST and PUT requests from API clients in either mode. Keep the status API same-origin and preserve the header at the proxy.

## Use shared administration

Open `/status` and choose **API keys**. All visitors see the same keys, history and fleet. There is no sign-out or per-user assignment in this mode. Configure the [encryption key](#supply-runtime-settings) to generate or rotate credentials. A bootstrap key remains usable for inference without this setting.

## Register the application

1. Choose a dedicated project in Zitadel. Record its **project ID**. Limit access to the intended first administrator until that person has signed in to Tokueue. **The first account created gets access to all keys**, including keys created later.
2. Create a **User Agent** application for the dashboard. Select [authorization code with PKCE](https://zitadel.com/docs/guides/integrate/login/oidc/oauth-recommended-flows), no client secret and **JWT** access tokens. Record the **client ID**. Opaque access tokens are unsupported.
3. For an example deployment at `https://router.example`, register `https://router.example/status` as both the redirect URI and the post-logout URI. Use the exact path without a trailing slash. Allow the origin `https://router.example` for browser access to the issuer. Replace the example origin throughout.
4. Allow the [project audience scope](https://zitadel.com/docs/apis/openidoauth/scopes) requested by the dashboard, `urn:zitadel:iam:org:project:id:<project-id>:aud`, alongside `openid profile`. The [access token claims](https://zitadel.com/docs/apis/openidoauth/claims) must include the project in `aud`, the application in `azp` or `client_id`, and the user ID in `sub`.

## Supply runtime settings

Set the three OIDC variables together to enable sign-in. In either mode, set the encryption key before generating, rotating or revealing keys. Keep the existing database, bootstrap and routing settings. A new database still requires `Bootstrap__ApiKey` or `Bootstrap__ApiKeyFile`.

| Variable | Value |
| --- | --- |
| `Oidc__Authority` | Exact HTTPS issuer from the discovery document, e.g. `https://identity.example` |
| `Oidc__ClientId` | User Agent application's client ID |
| `Oidc__Audience` | Dedicated project ID, distinct from the client ID |
| `ApiKeys__EncryptionKey` | A persistent, secret, base64-encoded random 32-byte value |
| `ApiKeys__ValidatorTimeoutMs` | Optional timeout per validator POST, default 10000 ms |

Generate the encryption key once with `openssl rand -base64 32`. Put it in the deployment secret store and back it up separately from PostgreSQL. Reuse it across restarts. Losing or replacing it prevents reading previously generated credentials. Their verifiers still accept valid inference requests. Do not put this key in browser configuration, Git or logs.

Serve Tokueue at the HTTPS origin root. Forward `/status`, `/status/*`, `/api/status/*` and the inference paths to the same instance. Preserve Authorization headers and the OIDC callback query. Disable proxy caching for the API and omit callback query strings, tokens and bodies from logs. Both browser and router need to reach and trust Zitadel. The server uses [JWT bearer validation](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-jwt-bearer-authentication) with issuer discovery and signing keys. The static sign-in page and public settings at `/api/status/oidc` contain no account data. The settings endpoint returns 204 in shared mode, 200 with public settings for a configured issuer or 503 for invalid configuration.

## Verify the OIDC handoff

1. Confirm anonymous `GET /api/status/v1/health` returns 401. Supply a valid Zitadel access token as `Authorization: Bearer <access-token>` for status probes. Update any probe that previously assumed anonymous access.
2. Open `/status` as the intended owner. Check **Global admin** beside the expected Zitadel subject ID. The dashboard calls `GET /api/status/v1/me` to register the account. Identity is the issuer and exact subject, independent of email. Keep the issuer stable. Changing it does not grant another first administrator.
3. Under **Keys and accounts**, generate a key, reveal it and copy it into a client. Only dashboard-generated keys have encrypted copies. Existing bootstrap keys show **Verifier only** and can still be assigned and configured.
4. Allow another user to sign in. They begin with no keys. The fleet views return 403 until an assignment or promotion. Refresh the administrator’s account list, match the subject ID, select **Permissions** and assign keys or grant global admin. Admins can update other accounts, including removing grants. An admin cannot demote themselves.
5. Reload the second dashboard. Check that the user can reveal assigned keys and see only their requests, queue, callback counts, history and execution statistics. Fleet health, hardware occupancy, load measurements and scheduling forecasts reflect the shared fleet. Historical rows with no recoverable key attribution remain admin-only. Removing access stops further dashboard reads. It cannot invalidate a credential the user already copied.

The browser stores login state in tab session storage. Sign in again when the access token expires. For validator configuration and delivery semantics, see [the API guide](api.md#per-key-validators).

## Rotate or revoke an API key

Use **Keys and accounts** as a global admin with OIDC, or **API keys** in shared mode. Confirm the key name and ID before proceeding. Both actions immediately reject the old credential on new requests. Work already admitted continues.

- **Rotate** generates a replacement while preserving the key ID, name, user assignments, history and all validator settings. Select **Reveal** and **Copy** to update clients. Assigned users can also reveal the replacement. Rotating a verifier-only bootstrap key makes the replacement readable. The old bootstrap setting cannot restore the old credential on restart.
- **Revoke** permanently disables the key, clears its encrypted secret and removes it from active key lists and permissions. Historical records remain available to global admins. To restore access, generate and assign a new key.

If a former user may have copied a shared credential, remove their assignment before rotating it so they cannot retrieve the replacement.
