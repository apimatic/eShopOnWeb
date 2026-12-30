# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for plans, customers and recurring invoices. The basket, checkout and orders are independent. All three routes require a PublicApi bearer token. Sign in again after upgrading so the token contains the Identity user ID.

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Returns `plans` from the configured product family, excluding archived products and those requiring a card. Prices are in cents in the site's currency. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from plans>"}`. Returns `subscription` with ID, plan, enrolled price, state and nullable `nextBillingAt`. A new enrollment returns 201. Repeating the request returns 200 with the existing subscription. |
| `GET /api/my-subscriptions` | Returns `subscriptions` for the caller and configured family directly from Maxio. An unknown customer gets an empty list. |

### Sandbox setup

Run from the repository root in PowerShell with the sandbox environment variables available. The following command writes only to the PublicApi development user-secrets store.

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The default Advanced Billing API address is `https://{subdomain}.chargify.com/`. An optional `Maxio:BaseUrl` overrides the entire base address, including any path prefix. Use a trusted HTTPS endpoint for credentials. The hosting region alone does not indicate test mode. Verify the selected site is a Maxio test site before sandbox enrollment.

### Verify

In a second PowerShell terminal, run the following with the same port block. Set `$handle` to the desired handle from the displayed plans.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
    -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
$handle = Read-Host 'Product handle'
$body = @{ productHandle = $handle } | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers `
        -ContentType application/json -Body $body -UseBasicParsing
    $result.StatusCode
    $result.Content
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Check that both responses have the same ID and the account shows one entry for the plan. Requests without a bearer token return 401. Missing or unavailable handles return 400. After an ambiguous network error, check the account and retry the same handle.

For offline tests, clear inherited host URLs in the test shell to avoid HTTP redirects in the in-process test server. Run `$env:ASPNETCORE_URLS = $null` followed by `dotnet test eShopOnWeb.sln`. The billing tests substitute an HTTP handler and require no Maxio credentials.

### Billing decisions

- The caller supplies only the product handle. The customer reference uses the immutable Identity ID. Identity has email but no personal names, so the required customer name fields use “eShop Shopper”. The in-memory seed creates fresh IDs on restart. Use persistent Identity storage to retain the same account across restarts.
- One subscription per shopper and handle is supported. Maxio's unique references protect against competing creates. A repeat returns the current state even for a canceled enrollment. Reactivation and switching are outside this API. Selecting a different handle creates a separate recurring subscription.
- Cardless signup uses manual invoice collection (`remittance` on Relationship Invoicing sites and `invoice` on legacy sites). An active subscription does not imply a paid invoice. The next billing timestamp uses Maxio's next assessment, falling back to the current period end.

### Maxio contract

The HTTP implementation follows Maxio's [Advanced Billing SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/75cfa27875553be321a6a033c4b2b7bc2cad89ad) and its references for [sites](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md), [family products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md), [customers and their subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md) and [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md). Maxio also documents [unique subscription references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file) and [manual remittance](https://docs.maxio.com/billing/subscriptions/dunning/overview/understand-manual-remittance-dunning).

