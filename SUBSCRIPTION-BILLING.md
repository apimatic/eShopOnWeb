# Verify Maxio subscription billing

Billing is a PublicApi feature, separate from the storefront's basket and checkout. Maxio owns the plans, enrolled prices, state, and billing dates; the Catalog DB records only dispatch claims and their outcomes.

## 1. Configure and build

Use the .NET 10 SDK and the Maxio Advanced Billing .NET SDK source bundled with the installed plugin. The provisioned workspace discovers the SDK in its sibling `marketplace` directory. On another workstation or CI, set `MaxioSdkProject` to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.

From the repo root in Bash, with the sandbox environment variables already set:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
dotnet build eShopOnWeb.sln
dotnet dev-certs https --check --trust
```

The supplied region hint is `US`; the sandbox is selected by the configured site's test posture. Leave `Maxio:BaseUrl` unset for the normal sandbox. When set it replaces the SDK base address; use HTTPS or loopback HTTP in development.

## 2. Start PublicApi

```bash
ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
  dotnet run --no-build --project src/PublicApi --no-launch-profile \
  --urls "https://localhost:$((APP_PORT_BLOCK_BASE + 3))"
```

Use the assigned port. Do the checks in one run: the in-memory databases lose Identity IDs and dispatch claims on restart, but Maxio retains the sandbox subscriptions. Stop the host with Ctrl+C when finished.

## 3. Verify the flow

1. Open `/swagger` on PublicApi. `POST /api/authenticate` with `demouser@microsoft.com` and the seeded `DEFAULT_PASSWORD` from `src/ApplicationCore/Constants/AuthorizationConstants.cs`. Check `result: true`, then enter `Bearer <token>` in Swagger's **Authorize** box. The storefront cookie does not work here.
2. `GET /api/subscription-plans`. Expect at least `eshop-pro` (29,900 USD cents/month) and `basic-plan` (2,900 USD cents/month). Other eligible plans can exist; `isPartial: true` means the result is incomplete.
3. `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. First enrollment returns `201`; replay returns `200` with the same ID. An unconfirmed write returns `202` with `Retry-After`; retry the same request or refresh the account. Enrollment specifies the site's manual invoice/remittance collection method, so there is no card capture or claim that payment has been collected.
4. `GET /api/my-subscriptions`. Confirm the ID, plan, price, state, and `nextBillingAt`. Another signed-in shopper must not see the first shopper's subscription. An unoffered plan returns `400` before any writes; unauthenticated requests return `401`.

Run the offline SDK-transport integration tests:

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests \
  --filter FullyQualifiedName~SubscriptionBillingTests
```

## Deployment and recovery

- Leave the entire `Maxio` section absent to disable billing; partial configuration prevents startup. Use the same `Maxio__*` keys in the deployment config or secret provider. Restart PublicApi when rotating Maxio credentials.
- Apply the additive `AddBillingClaims` Catalog migration to the existing durable SQL Server DB. Use a secret-backed `Jwt__SigningKey` of at least 32 UTF-8 bytes and remove or secure the reference app's sample accounts before exposing the host.
- Each shopper can enroll once per plan per site. A database claim is committed before each create. Subsequent requests and a background worker reconcile uncertain outcomes without resending them. For an aged unresolved claim, verify the exact provider reference and customer/plan pair. Retain it unless an operator independently establishes that no mutation occurred; deleting it blindly can create a duplicate.
