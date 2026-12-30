# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi uses Maxio Advanced Billing for the plan catalog, customers, and subscriptions. The client follows the OpenAPI contract in `maxio-spec/maxio/openapi.yaml`. Plans use the site's primary currency. Cardless signups use recurring invoices through Maxio's `remittance` method on Relationship Invoicing sites or `invoice` on legacy sites.

| Configuration key | Sandbox setting |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API base address. It takes precedence over the site subdomain. |

From the repository root, load the sandbox credentials into PublicApi's development user secrets.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

### Verify in the sandbox

1. Check the development certificate with `dotnet dev-certs https --check --trust`. Set `$env:UseOnlyInMemoryDatabase = 'true'` and `$env:DOTNET_ROLL_FORWARD = 'Major'`, then run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on the profile's HTTPS address within the assigned port block.
2. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger's **Authorize** dialog, paste `Bearer ` followed by the returned `token`.
3. Call `GET /api/subscription-plans`. The seeded `eshop-pro` and `basic-plan` cost `29900` and `2900` cents per month in USD.
4. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with an `active` subscription and `nextBillingAt`. Repeat the request and expect `200` with the same ID. A concurrent request can return `409` while the first signup is pending confirmation.
5. Call `GET /api/my-subscriptions` and check that the Pro ID appears once. To verify a second enrollment, submit `basic-plan` and check that both subscriptions appear.

The in-memory database resets Identity users and signup reservations when PublicApi restarts. Sign in again after a restart. Sandbox subscriptions already created in Maxio still exist there.

### Deployment behavior

PublicApi associates a Maxio customer with the immutable Identity user ID. It allows one signup per shopper and plan on each site. The Identity database reserves that signup before submission. Maxio remains the source of account state and pricing. Following an ambiguous submission failure, a replay checks Maxio for the original subscription. Support can use the logged Maxio subscription reference to investigate a pending signup.

For a persistent deployment, use the existing SQL Server Identity database and apply its `ReserveSubscriptionSignup` migration. Outside Development, billing requires a private base64-encoded `Jwt:SigningKey` of at least 32 bytes. Configure the same key on Web and PublicApi when Web issues tokens for PublicApi, and provision production Identity accounts in place of the sample accounts.

