# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

From the repository root, load the sandbox settings into the PublicApi user-secrets store and run the API with the in-memory database.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

Open `/swagger` at the PublicApi HTTPS address printed by the host. Call `POST /api/authenticate` with the development account `demouser@microsoft.com` and password `Pass@word1`. Enter `Bearer <token>` in Swagger's **Authorize** dialog.

1. Call `GET /api/subscription-plans`. Pick a handle from the returned catalog, such as `eshop-pro`.
2. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the subscription ID, plan, recurring price in cents, currency, state, and next billing date.
3. Send the same request again. Expect `200` with the same subscription ID. If Maxio is still processing signup, the API returns `202` with the current state. Repeat the request or call `GET /api/my-subscriptions` to see the latest state.
4. Call `GET /api/my-subscriptions` to confirm the subscription appears once. Choose `basic-plan` to verify a second plan can use the same Maxio customer.

Each eShop identity has one Maxio customer reference and one subscription reference per plan handle. Maxio stores the records and supplies their current state and price. Use a persistent Identity database outside local development to retain the user IDs that connect accounts to Maxio across restarts.

The catalog includes unarchived products in the configured family that allow signup without a card. On Relationship Invoicing sites, signups use remittance and generate invoices for manual payment. Legacy Statements sites use invoice collection. The API disables invoice emails for signups on Maxio test sites.

Set `Maxio:BaseUrl` to override the API base address, including any path prefix. Outside Development, billing endpoints require a private `Jwt:SigningKey` of at least 32 bytes. Configure the same signing key anywhere issuing JWTs for this PublicApi.

Maxio publishes the REST paths, fields, and response models in its official SDK documentation. [Authentication](https://github.com/maxio-com/ab-dotnet-sdk#request-example) · [Site](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md#read-site) · [Product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family) · [Products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/products.md#read-product-by-handle) · [Customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md) · [Subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md)

