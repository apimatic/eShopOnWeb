# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the plan catalog and subscription state from Maxio Advanced Billing. The basket and order endpoints are independent. All three billing endpoints require a bearer token issued by the app with an Identity user ID. Get a fresh token after upgrading.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains the unarchived products with handles in the configured family. Each includes its name, price in integer cents, currency, interval and interval unit. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from plans>"}`. The response includes `subscription.id`, `plan`, `state` and nullable `nextBillingDate`. A new enrollment returns 201. A repeat returns the current enrollment with 200. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's records in this family, including historical subscriptions. A shopper without a Maxio customer gets an empty list. |

Maxio invoices the shopper. No card is collected or charged at signup. The integration selects remittance for Relationship Invoicing and invoice for legacy sites. Subscription prices come from the subscribed product version. The next billing date comes from Maxio's next assessment timestamp, which can change after a failed payment.

### Run against a sandbox

From the repository root, use PowerShell with the sandbox environment variables already set. PublicApi reads user-secrets in Development. The three environment variables also work as fallbacks when the corresponding configuration keys are absent.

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

The default address uses the configured subdomain on the US API host. To supply the entire address, set `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`). An override takes precedence and retains any path prefix. Use HTTPS except for loopback test servers. The site's credentials determine sandbox access. Check the site before testing with new credentials.

In a second PowerShell window, use the HTTPS address printed by PublicApi. The example computes it from the assigned port block.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$handle = Read-Host 'Enter a listed plan handle'
$body = @{ productHandle = $handle } | ConvertTo-Json
1..2 | ForEach-Object {
  Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Both POSTs should return the same subscription ID. Run `dotnet test tests/PublicApiIntegrationTests` for offline coverage including concurrent enrollment and account isolation.

### Identity and retries

* The API uses the Identity user's ID as a namespaced Maxio customer reference. Only the server supplies the email and customer ID. Identity has no first or last name, so new customers use “eShop Shopper” for those required fields. In-memory Identity creates new user IDs on restart. Maxio retains earlier sandbox records. Use persistent Identity storage for continuity.
* A shopper can hold different plans. For a given plan, only canceled, expired or failed-to-create records allow a new enrollment. The API serializes enrollment per shopper locally, checks Maxio for existing records and uses deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) across instances. Maxio rejects token reuse for 60 minutes. After a conflict or timeout, check the account before retrying. The API never assumes a conflict means success.
* Blank handles return 400. Unknown or unavailable plans return 404. Unconfirmed duplicates return 409 and rejected requests return 422. Provider errors return 502, 503 or 504 without forwarding private response bodies.
* Before deployment, set the same private `Authentication:JwtSigningKey` (at least 32 random bytes encoded as text) on Web and PublicApi. The reference app's published demo key and seeded accounts are for local use only. Keep the Maxio key on PublicApi only.

