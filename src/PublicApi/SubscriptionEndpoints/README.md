# Subscription billing in PublicApi

PublicApi reads the current catalog and subscription state from Maxio Advanced Billing. The three routes require a PublicApi bearer token. Subscriptions use [remittance](https://ahshaikh.mintlify.app/core-concepts/subscription-signup#payment-methods) for recurring invoices without automatic card collection. Use a test site with Relationship Invoicing enabled.

## Run locally

From the repository root in PowerShell, import the sandbox settings once per site. The Development launch profile loads PublicApi's user-secrets.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

An optional `Maxio:BaseUrl` overrides the derived API address and preserves a path prefix. Only point it at a trusted host since it receives the API key. HTTPS is required except for loopback testing. The four settings can also come from standard .NET configuration, including environment variables with `Maxio__` prefixes.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, use the HTTPS address printed at startup. Select the desired handle from the returned plans. Only unarchived products with handles in the configured family that allow signup without a card are offered.

```powershell
$api = 'https://localhost:22203/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
    @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
)
$headers = @{ Authorization = "Bearer $($login.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
$body = @{ productHandle = Read-Host 'Product handle' } | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
    $result.StatusCode
    ($result.Content | ConvertFrom-Json).subscription | ConvertTo-Json -Depth 4
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
```

For a new plan, expect 201 then 200 with the same subscription ID. The account response includes the plan, price in cents, currency, cadence, current state and next assessment time (falling back to the current period end). A missing date is returned as null. Signing in as the seeded admin shows that user's subscriptions only.

## Operational notes

- The JWT username resolves to the Identity user. The Maxio customer reference uses the immutable Identity ID. The sample profile has no personal names, so new customers use “eShop Shopper” and the account email. The in-memory database creates fresh IDs on restart. Existing sandbox records remain in Maxio. Use persistent Identity storage and replace the sample JWT signing key and demo credentials before deployment.
- A shopper may enroll in multiple plans. Repeating a selection returns the existing enrollment, including its current state. This endpoint does not reactivate ended subscriptions. Per-shopper serialization, deterministic [duplicate-prevention tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) and remote lookups protect against double clicks and lost responses.
- A 400 indicates an invalid selection. For an uncertain write such as a timeout or conflict, check the account before retrying. A 503 can indicate missing settings, throttling or a service outage.
- Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP tests. The subscription suite replaces the Maxio transport and never posts to the sandbox.
