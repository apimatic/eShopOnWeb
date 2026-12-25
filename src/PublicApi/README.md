# Public API

## Subscription billing

The subscription endpoints are separate from basket checkout. They use Maxio Advanced Billing as the source of plan and subscription data. All three require a PublicApi JWT:

- `GET /api/subscription-plans` lists active products in the configured family, with price in cents and billing interval.
- `POST /api/subscriptions` accepts `{ "productHandle": "..." }`. The handle must be in that family. The server determines the customer from the authenticated Identity account; callers cannot choose a customer or a price.
- `GET /api/my-subscriptions` lists the authenticated customer's subscriptions directly from Maxio. Responses include the plan, price in cents, currency, state and next billing date where Maxio provides them.

This flow collects no card. It creates subscriptions with Maxio's `remittance` collection method, meaning invoice/manual payment rather than automatic card charging. The selected collection method is returned by the API. The configured Maxio site must support that collection method. A product or site may impose additional requirements even if a product does not require a card. Do not enable this flow for a production catalog unless invoice-based collection is the intended commercial arrangement.

### Configuration

The `Maxio` configuration section contains `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optional `BaseUrl`. `BaseUrl`, when supplied, replaces the subdomain-derived US API address and may include a path prefix. HTTPS is required, except for loopback HTTP test servers. Do not put the API key in source control. In Development, load the sandbox credentials into PublicApi user-secrets from environment variables:

```sh
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# Only if an override is needed:
# dotnet user-secrets set 'Maxio:BaseUrl' "$MAXIO_BASE_URL" --project src/PublicApi
```

The server also accepts .NET configuration environment variables such as `Maxio__ApiKey` and `Maxio__BaseUrl`. The application does not select an environment from `MAXIO_ENVIRONMENT`; use the site subdomain or explicit base URL appropriate to the target environment.

The existing JWT signing key is now configured as `Jwt:SigningKey` (`Jwt__SigningKey` in the environment), at least 32 UTF-8 bytes of high-entropy secret material. In Development/Test, a random process-local key is used when no key is configured. Tokens from one process will not validate in another unless both hosts share a configured key; restarts invalidate tokens signed with the fallback. Non-development hosts require an explicitly configured key. Configure the same secret in Web and PublicApi if Web-issued JWTs are used with PublicApi.

### Local sandbox verification

1. Load the sandbox settings above. With no local SQL Server, start PublicApi with the in-memory databases and the assigned HTTPS port:

   ```sh
   export ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. Authenticate at the PublicApi port, not the Web port. The seeded development user is `demouser@microsoft.com` with password `Pass@word1`:

   ```sh
   API="https://localhost:$((APP_PORT_BLOCK_BASE + 3))"
   TOKEN=$(curl -sS "$API/api/authenticate" -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
   curl -sS "$API/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
   curl -sS "$API/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
   curl -sS "$API/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
     -H 'Content-Type: application/json' -d '{"productHandle":"eshop-pro"}'
   curl -sS "$API/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
   ```

3. Repeat the POST: it returns the same completed subscription. An overlapping request may return `202` and an operation ID while the first request is in progress. Pick a handle returned by the plans endpoint if testing a different catalog. These commands create a real subscription in the configured Maxio site; verify it is the sandbox before running them.

The in-memory databases lose users and operation claims on restart. Each restart generates new Identity user IDs, so it cannot demonstrate duplicate prevention across restarts and may create another Maxio customer/subscription. Use a persistent Identity database and catalog database for deployments.

### Reliability and operations

A unique, site/user/product operation record is committed before Maxio subscription creation. Concurrent requests sharing the database cannot both claim that operation. The customer reference is stable per Identity user and Maxio documents customer reference uniqueness. Existing pending or uncertain subscription operations are **not** automatically replayed: the supplied Maxio contract does not guarantee idempotent subscription POSTs or unique subscription references. `202 pending_review` means an attempt is still running or needs operator reconciliation, not that enrollment succeeded.

For an uncertain operation, an authorized operator can look up the Maxio subscription reference `eshop-sub-` followed by the operation GUID without dashes, and verify its customer, product and details against the operation before recording a confirmed remote ID. A missing lookup result alone does not prove the POST did not commit. Escalate unresolved outcomes to Maxio/support; do not blindly resend the POST. The current policy permits only one operation per site/user/product, including after cancellation; resubscription and operator reconciliation tooling require a separate workflow.

Production instances must share the same durable SQL Server catalog database, apply its migrations, and share a persistent Identity database. The EF InMemory provider only serializes within one process. The stock sample's seeded accounts and passwords are public; disable or replace them and review the app's existing authentication, TLS, operational and dependency settings before deploying. SQL Server cross-process behavior requires validation in the target environment.
