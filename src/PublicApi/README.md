# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Advanced Billing contract in [maxio-spec](../../maxio-spec/maxio/openapi.yaml).
Maxio owns the customers and subscriptions. The basket, orders and checkout are independent.

| Configuration key | Environment fallback | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | HTTP Basic username. The password is `x` per the spec. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site in `https://{site}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Family of plans to offer |
| `Maxio:BaseUrl` | Optional | Overrides the site URL, including any path prefix |

In Development, put the first three settings in the PublicApi user-secrets store.
Use a sandbox site and key for testing. The site determines the environment.
To load the provided values from PowerShell at the repository root, run

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

### Verify a sandbox enrollment

1. Start PublicApi from the repository root. The launch profile supplies the HTTPS address.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, sign in with the seeded demo account and list available plans.

   ```powershell
   $profileSettings = Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json
   $api = ($profileSettings.profiles.PublicApi.applicationUrl -split ';')[0] + '/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a returned handle. This creates a real sandbox subscription with invoice billing.
   Running the same request twice should return the same subscription ID.

   ```powershell
   $body = @{ planHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
   1..2 | ForEach-Object {
       (Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body).subscription
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

The first creation returns `201`. Repeat requests for the same plan return `200`.
Different handles create separate subscriptions. An ended subscription returns `409`
and requires a separate reactivation decision. A rejected enrollment returns `422`.
After a timeout or provider failure, read `my-subscriptions` before retrying.

### Billing behavior

- All three routes require a PublicApi JWT. Sign in again for a token containing the Identity user ID.
  The API accepts only `planHandle` in the POST body. It takes the email from Identity and uses
  `eShop` and `Customer` for Maxio's required first and last names because Identity stores neither.
- Enrollment uses the configured family’s unarchived products with handles that require no card
  or address. The collection method is `remittance` for relationship invoicing and `invoice` for legacy sites.
  The integration does not capture cards or collect payment at checkout.
- Prices are integer cents. Account responses use Maxio's subscribed product price and currency.
  `nextBillingDate` uses `next_assessment_at`, falling back to `current_period_ends_at`. Both can be null.
- A customer reference uses the immutable Identity ID. A subscription reference adds the plan handle.
  Requests for a shopper are serialized within one process. A competing create that returns a validation
  error triggers a fresh scoped read. The client never automatically retries a write.
- Keep Identity persistent for long-lived accounts. With the in-memory database, restarting generates
  new demo user IDs. Prior subscriptions remain at Maxio under the original references.
- Run `dotnet test tests/PublicApiIntegrationTests` to exercise the HTTP flow against an isolated Maxio
  test double, including simultaneous requests, account isolation, validation errors and lost responses.

