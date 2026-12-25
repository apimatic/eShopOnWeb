# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscriptions run alongside basket and order checkout. All three routes require a PublicApi JWT; the Web storefront cookie does not authenticate these routes.

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists non-archived, cardless plans in the configured Maxio product family, with the default-currency price in cents and billing interval. |
| `POST /api/subscriptions` | Accepts `{"planHandle":"eshop-pro"}`. Returns `201` when created or `200` for an existing enrollment. The response includes plan, recurring price in cents, currency, state, and `nextBillingDate`. |
| `GET /api/my-subscriptions` | Reads the current subscriptions for the JWT's Identity user from Maxio. Returns `{"subscriptions":[]}` before their first enrollment. |

Signup uses Maxio's invoice collection (`remittance` for Relationship Invoicing, `invoice` for legacy Statements sites). It does not collect a card or attempt automatic payment. Maxio may briefly return `pending` with a null `nextBillingDate` while completing signup; refresh `GET /api/my-subscriptions` for the current state and next assessment date. Invoice delivery follows the site's Maxio settings.

A stable Maxio customer reference is derived from the immutable Identity user ID. A separate unique subscription reference identifies that user and plan handle. Repeating signup returns the existing subscription, even if it has since been canceled; reactivation is not part of this endpoint. No provider IDs or billing state are stored locally. Use a persistent Identity database outside local testing: restarting the in-memory host recreates the demo user with a different ID, so it will not find the prior demo account's subscriptions.

### Verify locally with the Maxio sandbox

1. With the sandbox variables exported, load the PublicApi user-secrets from the repository root (Git Bash):

   ```bash
   dotnet user-secrets set --project src/PublicApi Maxio:ApiKey "$MAXIO_API_KEY"
   dotnet user-secrets set --project src/PublicApi Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN"
   dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY"
   ```

   The default host is `https://{subdomain}.chargify.com/`. Set `Maxio:BaseUrl` only to use a different base address (for example, for an EU Maxio site or a test proxy). An override uses that address and preserves its path prefix; use HTTPS except for local loopback testing. The sandbox is a Maxio site in test mode, not a separate US API hostname.
2. Run `dotnet dev-certs https --check --trust`, then start PublicApi on the assigned port:

   ```bash
   ASPNETCORE_ENVIRONMENT=Development DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true \
     dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:${APP_PORT_BLOCK_BASE}"
   ```

3. Open `/swagger` on that host. `POST /api/authenticate` with username `demouser@microsoft.com` and the seeded `DEFAULT_PASSWORD` from [AuthorizationConstants.cs](../ApplicationCore/Constants/AuthorizationConstants.cs). Copy the `token` from the response. Use Swagger's **Authorize** button with `Bearer <token>`.
4. Call `GET /api/subscription-plans`, then `POST /api/subscriptions` with the returned `eshop-pro` handle. Repeat the request: it should return `200` with the same subscription ID. Call `GET /api/my-subscriptions` and confirm one Pro subscription for that user, with `29900` cents in USD and a next billing date once active. Repeat with `basic-plan` to verify a separate subscription under the same Maxio customer.

To run the sandbox-independent tests without inheriting the live host's listen or redirect configuration:

```bash
env -u ASPNETCORE_URLS -u ASPNETCORE_HTTPS_PORT -u ASPNETCORE_HTTP_PORTS -u ASPNETCORE_HTTPS_PORTS \
  DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests
```

### Deployment notes

Use a persistent Identity store and provision the `Maxio:` keys from your deployment's secret/configuration providers. Set `Jwt:SigningKey` to the same Base64-encoded, randomly generated key (at least 32 bytes) in PublicApi and Web if the storefront also issues tokens for PublicApi. With Maxio configured and no JWT key set, PublicApi generates a process-local key for development; tokens then do not survive restarts or work across hosts. For a live site, set `Identity:SeedDemoUsers=false` on both hosts and remove any existing demo accounts from the Identity store before deploying.

Maxio contract: [official .NET API client](https://github.com/maxio-com/ab-dotnet-sdk/tree/main/AdvancedBilling.Standard), [create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [find by subscription reference](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), and [subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file).

