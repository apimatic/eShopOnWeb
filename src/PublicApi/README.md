# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The [Maxio OpenAPI spec](../../maxio-spec/maxio/openapi.yaml) defines the billing contract. PublicApi reads cardless, unarchived products from the configured family and creates invoice-billed subscriptions. Maxio supplies the price, state, and next billing date. Each eShop identity has one Maxio customer reference, and each identity and plan handle pair has one subscription reference. A repeated signup returns the existing subscription with `200 OK`. An initial signup returns `201 Created`.

### Configure the sandbox

From the repository root, load the sandbox values into PublicApi user-secrets. Pass an optional `Maxio:BaseUrl` through configuration when using a custom API base address. With the override unset, PublicApi uses the spec's site URL template.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

With billing enabled, PublicApi uses a private process-local JWT signing key by default. Set `Jwt:SigningKey` to the same private value in both hosts to keep JWTs valid across restarts and accept tokens issued by Web. Use a stable identity database to preserve the user IDs behind the Maxio references. With in-memory Identity, a restart recreates the seeded accounts with new IDs.

### Verify signup

1. Confirm the development certificate is trusted with `dotnet dev-certs https --check --trust`. Set `$env:UseOnlyInMemoryDatabase = 'true'` and run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Use the HTTPS port assigned to PublicApi in the launch profile.
2. Open `/swagger` on that address. Call `POST /api/authenticate` with the seeded shopper `demouser@microsoft.com` and the sample password `Pass@word1`. Enter `Bearer <token>` in Swagger's **Authorize** dialog.
3. Call `GET /api/subscription-plans`. The sandbox includes `eshop-pro` at `29900` cents and `basic-plan` at `2900` cents, both monthly.
4. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Verify the response includes the plan, `29900` cents in `USD`, the current state, and `nextBillingDate`. Repeat the call and verify it returns the same subscription ID.
5. Call `GET /api/my-subscriptions` and verify the subscription appears. To confirm account isolation, authenticate as a second user and repeat the account GET.

