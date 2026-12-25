# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

This is separate from catalog, basket, and order checkout. Authenticate with `POST /api/authenticate` and send `Authorization: Bearer <token>` on the subscription routes. A storefront cookie is not an API credential.

| Route | Result |
| --- | --- |
| `GET /api/subscription-plans` | Plans from the configured Maxio product family, with recurring base price in cents, site currency, and billing interval. Only plans that permit no-card enrollment without additional billing/shipping details are offered. |
| `POST /api/subscriptions` | Send `{ "planHandle": "eshop-pro" }`, using a handle returned by the catalog. `201` creates the enrollment; `200` returns the existing enrollment for the same shopper and plan. The result includes actual Maxio price, currency, state and next assessment date. |
| `GET /api/my-subscriptions` | The authenticated shopper's Maxio subscriptions, or `{ "subscriptions": [] }` before signup. No user or customer ID is accepted from the caller. |

No card is collected. Maxio invoices the shopper (`remittance` on Relationship Invoicing sites, `invoice` on legacy Statements sites); this does not mean the plan is free or that an invoice has been paid. `nextBillingAt` represents Maxio's next assessment and is nullable. Prices are recurring plan amounts, not invoice totals including taxes or other charges. Cancellation, plan changes, re-enrollment into the same plan after cancellation, card capture, and usage reporting are outside these endpoints.

### Verify in the sandbox

1. From the repo root, load the supplied environment variables into the PublicApi user-secrets store (Git Bash). Do not put their values in repo files.

   ```bash
   python -c 'import json,os; print(json.dumps({"Maxio:ApiKey":os.environ["MAXIO_API_KEY"],"Maxio:Subdomain":os.environ["MAXIO_SITE_SUBDOMAIN"],"Maxio:ProductFamilyHandle":os.environ["MAXIO_DEFAULT_PRODUCT_FAMILY"]}))' \
     | dotnet user-secrets set --project src/PublicApi
   ```

   The default API address is derived from `Maxio:Subdomain`. Optional `Maxio:BaseUrl` replaces it entirely, including any path prefix. Use HTTPS (HTTP is accepted only on loopback for local tests). Use only a Maxio sandbox for development; `Development` checks the site's test flag.

2. Trust the development certificate (`dotnet dev-certs https --check --trust`) and run on the HTTPS port in the assigned block. On this machine .NET 8 runtimes are available and `global.json` permits the .NET 10 SDK.

   ```bash
   ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true \
     dotnet run --project src/PublicApi --no-launch-profile -- --urls "https://localhost:$((APP_PORT_BLOCK_BASE+3))"
   ```

3. Open `/swagger` at that HTTPS address. Call `POST /api/authenticate` with `demouser@microsoft.com` and `Pass@word1`, then click **Authorize** and enter `Bearer <token>` from the response. `GET /api/subscription-plans` should show Pro at `29900` and Basic at `2900` cents. Use `POST /api/subscriptions` with a handle from that list (for example `eshop-pro`); confirm the response contains a Maxio ID, active state, price and a next assessment. Repeat the POST and verify the same ID, then check `GET /api/my-subscriptions` for the enrollment. Another login must not see it. These calls create real sandbox records and invoices.

4. Stop the app when finished. Run `dotnet test tests/PublicApiIntegrationTests` for automated tests that do not contact Maxio.

### Deployment and recovery

- Use a durable Identity SQL Server database shared by the PublicApi instances. The Identity migration adds `SubscriptionEnrollments`; it stores only a write reservation, not subscription state. With `UseOnlyInMemoryDatabase=true`, local reservations and the demo account IDs are recreated on restart, while sandbox records remain in Maxio.
- Set the same private, base64-encoded `Authentication:JwtSigningKey` (at least 32 random bytes) on all API replicas, and on Web if it issues tokens for those APIs. A billing-enabled API never accepts the public sample key; without a configured private key it generates a process-local key for development. Before deploying against a live billing site, set `SeedDemoAccounts=false` on both hosts and remove or disable any previously seeded demo accounts.
- Customer references come from the immutable Identity user ID, not email. An Identity SQL primary key grants one subscription write per Maxio site, customer, and plan handle. Maxio's expiring `uniqueness_token` provides additional duplicate protection; a deterministic subscription reference allows a read-back. If a write cannot be confirmed, `409` means pending rather than safe to resubmit. Retrying reads Maxio without sending a new enrollment. Check Maxio by the reference (`eshoponweb-s-` plus the logged enrollment key) before clearing a reservation; only clear it after confirming that no subscription was created and that no write is still in flight. Confirmed Maxio validation rejections return `422` and release the reservation.

Maxio contracts: [official .NET catalog SDK](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/AdvancedBilling.Standard/Controllers/ProductFamiliesController.cs), [site currency](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/AdvancedBilling.Standard/Controllers/SitesController.cs), [authentication](https://developers.maxio.com/http/getting-started/authentication), [customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription create/read/list](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md), and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention).

