# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscription billing

1. With the **sandbox** credentials in your environment, import them into PublicApi user-secrets (PowerShell, from the repo root). This does not print the secret values:

   ```powershell
   @{
       'Maxio:ApiKey'              = $env:MAXIO_API_KEY
       'Maxio:Subdomain'            = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The base address defaults to `https://{site}.chargify.com` per the bundled OpenAPI spec. An optional `Maxio:BaseUrl` overrides it, including any path prefix. Use HTTPS with real credentials. Configuration changes require an API restart.

2. Build and run PublicApi with the in-memory database. The `PublicApi` launch profile binds to its assigned ports and sets `Development`, which enables user-secrets. Use the HTTPS address printed by the host (and trust the dev certificate if needed):

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet build eShopOnWeb.sln
   dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
   ```

3. Open `/swagger` on that HTTPS address. Call `POST /api/authenticate` with the development seed account `demouser@microsoft.com` / `Pass@word1`. Copy `token` from the response and use **Authorize** with `Bearer <token>`. The storefront cookie is not used by this API.
4. Call `GET /api/subscription-plans`. Expect `eshop-pro` at `29900` USD cents and `basic-plan` at `2900` USD cents, each monthly. The list only offers unarchived plans with a handle that do not require a payment profile.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` and a Maxio subscription ID, plan and recurring price, `active` state, and `nextBillingDate`. Send the same request again and expect `200` with the same ID. `GET /api/my-subscriptions` returns the signed-in account's Maxio subscriptions. Try `basic-plan` for a separate subscription. Without a bearer token the routes return `401`.

### Deployment and retry behavior

- This flow uses Maxio's invoice-based collection (`remittance` on Relationship Invoicing sites, `invoice` on legacy sites). It does not collect a card or take an automatic payment. The existing basket and order flow is unchanged.
- Account ownership uses the immutable ASP.NET Identity user ID, not email or a customer ID supplied by the caller. The read endpoints take their plan and subscription data from Maxio. In-memory Identity and the signup dispatch table both reset on restart; Maxio sandbox records do not. Do not use in-memory mode across replicas or for persistent accounts.
- On SQL Server, apply the `AddSubscriptionSignups` catalog migration and share the catalog database across API replicas. The table gates dispatch to one provider POST per account and plan handle. A racing or uncertain signup can return `409`; retrying checks Maxio without dispatching a second POST. For a persistently unconfirmed dispatch, look for its customer and exact reference in Maxio using the `SubscriptionSignups` row. Do not remove the row unless you have confirmed the original provider request could not have created a subscription. An empty lookup alone is insufficient.
- When billing is configured, PublicApi never uses the sample's published JWT signing key. Without `Jwt:SigningKey`, it generates a private key at startup and tokens expire on restart. For replicas or Web-issued tokens, provision the same base64-encoded private random key (at least 32 bytes) in the configuration secret store for each API replica and Web host. Use real identity accounts, not the sample's seeded demo credentials, in a deployment.

For offline integration tests, run `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointsTest`.
