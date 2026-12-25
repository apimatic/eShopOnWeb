# Subscription billing

Subscriptions are independent of the basket and order flow. Maxio is the source of truth for plans and subscription state. The API offers unarchived products in the configured family that explicitly do not require a card. Enrollment uses remittance or invoice collection, according to the site's invoicing mode: this creates an invoice rather than collecting a card payment.

## Setup

1. Install the `maxio-advanced-billing` plugin. The SDK is referenced **in place**, not copied into this repository. The default `MaxioSdkRoot` points at the plugin alongside this checkout. On another machine set the MSBuild property `MaxioSdkRoot` to the plugin's `sdk/dotnet` directory, for example `dotnet build -p:MaxioSdkRoot=<path-to-sdk/dotnet>`. CI must also have that plugin source available.
2. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` in your environment for the sandbox site. The application maps them to `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`. Alternatively use .NET user-secrets or another configuration provider with those section keys. Optional `Maxio:BaseUrl` overrides the SDK base URL verbatim; the returned site's subdomain must still match `Maxio:Subdomain`. Development and test hosts refuse writes unless the site reports itself as a test site. `MAXIO_ENVIRONMENT` does not select the base URL; the default SDK server is US.
3. Configure the same high-entropy `Jwt:SigningKey` for PublicApi and Web (or set `JWT_SIGNING_KEY`). At least 32 UTF-8 bytes are required. Never use the repository's old sample JWT key in a deployed application. Existing tokens issued with that key or without a user ID must be replaced. For local development, one way to provision both hosts without saving the secret in this repository is:

   ```bash
   key=$(openssl rand -base64 48)
   dotnet user-secrets set --project src/PublicApi/PublicApi.csproj 'Jwt:SigningKey' "$key"
   dotnet user-secrets set --project src/Web/Web.csproj 'Jwt:SigningKey' "$key"
   unset key
   dotnet user-secrets set --project src/PublicApi/PublicApi.csproj 'Maxio:ApiKey' "$MAXIO_API_KEY"
   dotnet user-secrets set --project src/PublicApi/PublicApi.csproj 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN"
   dotnet user-secrets set --project src/PublicApi/PublicApi.csproj 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY"
   ```

4. For durable operation configure the existing SQL Server Catalog and Identity connections and apply the Catalog migrations. Claims are stored in Catalog with primary-key enforcement; Identity IDs must remain stable. `UseOnlyInMemoryDatabase=true` is for a single-process demo only: restarting loses identities and claims and **can create new provider customers/subscriptions**. It does not protect concurrent application instances. Provider credentials and JWT secrets are captured at startup/client creation; restart after rotation.

## Verify locally

Run from the repository root, with the sandbox environment variables set. The port must belong to your assigned block; the following uses its fourth port when that block is supplied:

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
port=$((APP_PORT_BLOCK_BASE + 3))
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile --urls "https://localhost:$port"
```

In another terminal (with the same `APP_PORT_BLOCK_BASE`), obtain a JWT from PublicApi, not a storefront cookie. The seeded demo password is for local use only:

```bash
port=$((APP_PORT_BLOCK_BASE + 3))
base="https://localhost:$port"
token=$(curl -fsS "$base/api/authenticate" -H 'Content-Type: application/json' \
  --data '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
curl -fsS "$base/api/subscription-plans" -H "Authorization: Bearer $token"
curl -fsS "$base/api/subscriptions" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
  --data '{"productHandle":"eshop-pro"}'
curl -fsS "$base/api/my-subscriptions" -H "Authorization: Bearer $token"
unset token
```

Use a returned handle instead of the example when testing a different catalog. The plan and account lists include `isPartial` and `continuationPage` when their bounded provider walk reaches its cap; pass the returned value as the `page` query parameter to continue. A completed enrollment returns its provider state, price, currency and next billing date. A `202` response means a concurrent or uncertain operation is still pending, not that it succeeded; retrying the same user/plan does not send a second create. The recovery worker re-reads pending/unknown claims, including after restart. If a provider outcome cannot be established, the claim stays blocked rather than being resent; operators must investigate it against provider records. Repeated enrollment for the same user and plan returns the existing subscription; this sample does not implement cancellation or resubscription.

The .NET SDK reference points outside the repository, and the sample's in-memory mode and seeded users are not production persistence or authentication provisioning. Protect production credentials, use HTTPS and durable databases, and review the existing sample's other security settings before deployment.
