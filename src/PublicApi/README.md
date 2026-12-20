# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing (additive capability)

The PublicApi exposes a JWT-authenticated subscription capability alongside the existing one-time catalog/basket/order flow. Maxio Advanced Billing is the system of record.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Active plans in the configured Maxio product family |
| `POST /api/subscriptions` | Body `{"planHandle":"eshop-pro"}`; subscribes the token's user |
| `GET /api/my-subscriptions` | The token's user's subscriptions, with state and next billing date |

### Configuration

All Maxio settings come from the `Maxio` configuration section; no values are committed:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim as the API base address instead of `https://{subdomain}.chargify.com`

For local development, load the environment values into .NET user-secrets (the values stay outside this repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Use the sandbox site for development. The app fails fast at startup if required keys are missing.

### Run and verify

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile --urls https://localhost:51863
```

1. Get a JWT from the API itself (the Web host's cookie does not work here):

   ```bash
   TOKEN=$(curl -sk -X POST https://localhost:51863/api/authenticate \
     -H 'Content-Type: application/json' \
     -d '{"Username":"demouser@microsoft.com","Password":"Pass@word1"}' | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
   ```

2. List plans: `curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51863/api/subscription-plans`
3. Subscribe: `curl -sk -X POST https://localhost:51863/api/subscriptions -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}'` — expect `201` with `planHandle`, `price`, `state`, and `nextBillingAt`.
4. Repeat step 3 — expect `200`, the same `subscriptionId`, and `alreadySubscribed: true` (no second customer or subscription in Maxio).
5. Account state: `curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:51863/api/my-subscriptions`
6. Confirm in the Maxio sandbox UI: the customer's reference is `eshoponweb:user:{userId}` and the subscription reference is `eshoponweb:subscription:{userId}:{planHandle}`.

### Integration notes

- Handles are the stable identifiers; numeric Maxio IDs are never hard-coded and may change on re-seed.
- A Maxio customer is looked up by user-derived reference and created only if absent. A deterministic `uniqueness_token` on every money-moving POST plus a process-wide per-shopper lock makes repeated and concurrent subscribes safe. On a 409/timeout, the app reconciles by looking the subscription up instead of blindly retrying.
- Subscriptions are created without card details. The payment collection method is read from Maxio's `site.json`: `remittance` on Relationship Invoicing sites, `invoice` on legacy statement sites.
- `nextBillingAt` comes from Maxio's `current_period_ends_at`, which is the documented timestamp of the next scheduled charge; Maxio read responses do not include `next_billing_at`.
- Maxio calls are capped at four in flight per site, with bounded backoff for HTTP 429. Upstream failures are surfaced as 502/503/409 without exposing credentials.
