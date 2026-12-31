# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses Maxio Advanced Billing for plans, customers, recurring invoices and subscription state. All three routes require a bearer token issued by `POST /api/authenticate`. Sign in again after upgrading to get the Identity user ID claim.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` lists unarchived products with handles in the configured family that allow signup without a card. Each plan includes its handle, name, price in cents, currency, interval and interval unit. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from plans>"}`. Returns `subscription` with its ID, plan, state and nullable `nextBillingAt`. A new enrollment returns 201. A repeat returns 200 with the existing subscription. |
| `GET /api/my-subscriptions` | `subscriptions` lists the caller's subscriptions in this family, including historical states. An account without a Maxio customer gets an empty list. |

### Sandbox setup

From the repository root, load the sandbox environment into the PublicApi development secret store once. Run this again when switching sites. PowerShell passes the values through standard input.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The three environment variables also work as fallbacks when the corresponding section keys are absent. `MAXIO_ENVIRONMENT` selects the region and falls back to the OpenAPI default. The optional `Maxio:BaseUrl` overrides server selection and preserves any path prefix. Only configure a trusted billing host because it receives the API key.

### Try the flow

1. Start PublicApi with `$env:UseOnlyInMemoryDatabase='true'` and then `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. In a second PowerShell 7 window at the repository root, run the following. Use the seeded demo password from `AuthorizationConstants.DEFAULT_PASSWORD`. Select a handle from the displayed plans. This creates a recurring sandbox invoice subscription.

```powershell
$launchSettings = Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json
$api = $launchSettings.profiles.PublicApi.applicationUrl.Split(';')[0] + '/api'
$credentials = @{
    username = 'demouser@microsoft.com'
    password = Read-Host 'Demo password' -MaskInput
} | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $credentials
$headers = @{ Authorization = "Bearer $($auth.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
$body = @{ productHandle = Read-Host 'Plan handle' } | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body -StatusCodeVariable status
    $status
    $result.subscription | ConvertTo-Json
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

3. Check that both responses identify the same subscription and that the account shows it once. Keep the API running throughout. In-memory Identity assigns new IDs after a restart, while Maxio retains the earlier sandbox records.

### Billing behavior

The contract is [Maxio OpenAPI](../../maxio-spec/maxio/openapi.yaml). Customer references use the immutable Identity user ID. Email comes from the Identity store. Since the app has no profile names, the required first and last names default to “eShop” and “Shopper”. Signup uses remittance on relationship invoicing sites and invoice on legacy sites. An active subscription can have an unpaid invoice. The confirmed price comes from the subscription's product version and the next billing time comes from `next_assessment_at`.

PublicApi serializes signups per shopper within the process and checks Maxio before creating an enrollment. Different plans are independent. Cancellation, expiration or a failed signup permits a new enrollment. Retries use deterministic references and recheck Maxio on validation conflicts. After a timeout or transport failure, check the account before retrying. No local billing table or migration is required.

Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract and authorization tests.

