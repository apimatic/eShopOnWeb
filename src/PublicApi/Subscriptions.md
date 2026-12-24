# Subscription billing

PublicApi uses Maxio Advanced Billing independently of the basket and order database. No migrations, local billing tables, SDK, or worker are needed. The API calls Maxio directly; the account view is not a signup snapshot.

## Run locally (PowerShell, from the repository root)

The development host reads `Maxio` from PublicApi user secrets. To provision a new machine with the supplied sandbox environment variables, run:

```powershell
@{
  'Maxio:ApiKey'              = $env:MAXIO_API_KEY
  'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

`MAXIO_ENVIRONMENT` denotes the region, not whether the site is a sandbox. The default host is `https://{subdomain}.chargify.com/`. For another API host, set `Maxio:BaseUrl` (or `Maxio__BaseUrl` in the process environment) to a trusted absolute HTTPS base address, including any path prefix. It overrides the subdomain. HTTP is supported only on loopback for local tests. The server sends credentials to this address; never make it shopper-controlled.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

From a second PowerShell window, use the HTTPS port printed by PublicApi. The assigned profile uses the port below. This **creates an invoice-backed sandbox subscription**, without capturing a card:

```powershell
$api = 'https://localhost:55663/api'
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($auth.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Repeat the POST to get the same subscription ID. Use a different handle from the list to enroll in a second plan. Only the JWT identifies the account; use a fresh token from `/api/authenticate`, not a storefront cookie. The optional `firstName` and `lastName` fields are used only on initial customer creation. Maxio requires both, but eShop Identity has neither, so they default to `eShop` and `Shopper`. The email always comes from Identity.

## Behavior

- Plans are unarchived, recurring, card-optional products in the configured family. Prices are integer cents in the indicated currency, per `interval` × `intervalUnit`, not invoice totals. The service rechecks the handle and family before writing. Maxio handles invoicing, not eShop checkout. Remittance (or invoice on legacy sites) means an active subscription **does not imply a paid invoice**.
- One enrollment per Identity user ID and plan handle. Site-unique references in Maxio link the customer to the stable Identity ID and identify the subscription on retries, including across application instances. A collision is accepted only after verifying the owner and plan. A repeat returns the existing record even if it has ended; reactivation is not part of signup. In-memory Identity recreates the demo accounts with new IDs on restart; use persistent Identity for durable account continuity.
- `201` means created, `200` means already enrolled. `nextBillingDate` uses Maxio's next assessment, falling back to the period end; it can be null, e.g. during pending signup. Check the account again for updated state. `400` indicates invalid input, `401` missing/invalid authentication, `404` an unavailable plan, `422` a rejected signup and `502`/`503`/`504` a provider/configuration failure. After an uncertain result, check the account or repeat the same handle. The server does not automatically replay writes.
- Run `dotnet test tests/PublicApiIntegrationTests` for offline coverage with an intercepted HTTP handler. The test fixture uses no live billing credentials. Before any production deployment, replace the reference application's demo JWT signing secret and seeded credentials, and use a persistent identity store.

## Maxio contracts

[Authentication and base URL](https://github.com/maxio-com/ab-dotnet-sdk), [site](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/site.md), [family handle and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/products.md), [customer references and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [enrollment](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md), [subscription lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md), [unique references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions), [remittance](https://docs.maxio.com/billing/invoicing/overview/understand-how-invoices-are-generated).
