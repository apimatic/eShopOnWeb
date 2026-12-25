# Subscription billing

Subscriptions are separate from the basket and order checkout. PublicApi uses Maxio Advanced Billing as the billing system of record. The caller must authenticate with PublicApi's JWT, not the Web site's cookie. Plans come from the configured product family; no numeric catalog IDs are embedded in the application.

## Configuration and prerequisites

The Maxio plugin supplies the generated .NET SDK as a **local source project**. The default project reference expects the plugin at `../../../marketplace/plugins/maxio-advanced-billing/sdk/dotnet` relative to `src/PublicApi`. On other machines and CI, install the same plugin and set the MSBuild property or environment variable `MaxioSdkRoot` to its `sdk/dotnet` directory. The SDK is not vendored or published as a package here.

Set these values through a secret manager, .NET user-secrets, or configuration providers—not checked-in files:

| Configuration key | Local environment source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base URL override; used as supplied. HTTPS is required except for HTTP loopback tests in Development. |
| `Jwt:SigningKey` | A separately generated, private key of at least 32 UTF-8 bytes; the same value must be configured for PublicApi and Web. |

The SDK's environment selects a region, not a sandbox switch. Use credentials and a subdomain belonging to a sandbox when testing. The SDK captures its configuration at client creation, and JWT signing/validation captures its key at host startup; restart the process after rotation. Changing the JWT key invalidates previously issued tokens. HTTPS and protected secret storage are required outside local development.

To load the supplied sandbox environment variables into PublicApi's user-secrets from Git Bash:

```sh
dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# For a fresh local setup, generate a private key; do not replace a key already in use:
export JWT_SIGNING_KEY="$(openssl rand -base64 48)"
# Share the same key between both hosts:
dotnet user-secrets set --project src/PublicApi 'Jwt:SigningKey' "$JWT_SIGNING_KEY"
dotnet user-secrets set --project src/Web 'Jwt:SigningKey' "$JWT_SIGNING_KEY"
```

For SQL Server, configure the existing Identity and Catalog connection strings. Startup applies the Identity migration containing billing claims; startup fails if seeding/migration fails. Demo accounts are seeded only in Development; existing databases should still be audited for previously seeded demo accounts and default passwords before deployment. Use a durable, shared Identity database for production. The local in-memory provider is allowed only in Development; it loses Identity users and billing mappings on restart, cannot coordinate separate processes, and must not be used for real billing. After an in-memory restart the same demo login can represent a new Identity ID and create a new sandbox customer/subscription.

## Local verification

1. Confirm the .NET 10 SDK and trusted HTTPS development certificate (`dotnet dev-certs https --check --trust`). On this machine the SDK also requires `DOTNET_ROLL_FORWARD=LatestMajor` because the generated SDK's dependencies need the .NET 10 runtime even if a .NET 8 runtime is installed.
2. Configure the secrets above. In Git Bash, from the repository root, start PublicApi on a port in your assigned range:

   ```sh
   export ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=LatestMajor
   dotnet build src/PublicApi/PublicApi.csproj
   dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile --urls "https://localhost:$((APP_PORT_BLOCK_BASE+3))"
   ```

3. Use that HTTPS address for the following requests. The seeded local demo credentials are defined in `AppIdentityDbContextSeed` and `AuthorizationConstants`. Authenticate:

   ```sh
   curl -k -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     https://localhost:57423/api/authenticate
   ```

   Copy `token` from the response. `-k` is only for local development if your curl does not trust the development certificate. Replace `57423` with your chosen assigned port and `TOKEN` with the returned token in the commands below.
4. List available family plans:

   ```sh
   curl -k -H 'Authorization: Bearer TOKEN' https://localhost:57423/api/subscription-plans
   ```

   Prices are returned in cents. The product API does not establish a currency for this listing; the subscription response includes the provider's currency when available. `isPartial` indicates a capped listing, and a partial catalog cannot authorize enrollment.
5. Subscribe, using a handle from the list:

   ```sh
   curl -k -H 'Authorization: Bearer TOKEN' -H 'Content-Type: application/json' \
     -d '{"productHandle":"eshop-pro","firstName":"Demo","lastName":"Shopper"}' \
     https://localhost:57423/api/subscriptions
   ```

   Names are required to create a customer; email and ownership come from the authenticated Identity account. The default `collectionMethod` is `remittance`; an explicitly supplied `"collectionMethod":"invoice"` supports sites using legacy Statements. Neither choice captures a card. These are invoiced collection methods: an `active` subscription is **not** proof that its invoice was paid. `paymentStatus: "not_verified"` makes this explicit. There is no automatic switch between methods. A site or product may still reject no-card enrollment.
6. Repeat the same request: it should return the same subscription or a pending result, not create another. A repeat with a different collection method is a conflict. Check the account:

   ```sh
   curl -k -H 'Authorization: Bearer TOKEN' https://localhost:57423/api/my-subscriptions
   ```

   Maxio supplies the subscription's price, currency, state, collection method and period end. A `202`/`pending` response or a timeout means the outcome is unresolved, not that the provider did nothing. Check the account again; do not create a new claim to force a retry.

## Recovery and operations

The Identity database atomically claims one customer per Identity user and one subscription per user/product before any provider write. Claims are fenced per attempt, and a transport guard prevents SDK write resends. Background recovery looks up pending claims by their stored references, records verified matches, and never resends merely because a lookup is negative or time has elapsed. Alert on aged pending claims. An authorized operator must inspect the claim and provider records, establish the final outcome including any charge, and attach a uniquely verified result or permit a new attempt only with affirmative evidence that the original request cannot still complete. Retain and escalate inconclusive claims. Avoid including customer data, tokens or credentials in logs or support tickets.

Subscription lifecycle changes, cancellation, resubscription after termination, payment capture and webhook processing are outside this feature; one user/product claim is deliberately retained. The local SDK project reference must be provisioned in every build environment.
