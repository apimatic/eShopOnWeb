# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing as the source of subscription state. The
configured product family supplies the plans; catalog IDs and prices are not
stored in this application. The API accepts one subscription per user and
product handle. Repeating enrollment returns that subscription, including if
it was subsequently canceled.

Set these user secrets in the PublicApi project. The environment variables are
read here only to populate user-secrets; do not put their values in the repo.

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`Maxio:BaseUrl` is optional. If set, it is the direct Billing API base URL,
including any path prefix; otherwise the direct US site URL is derived from
`Maxio:Subdomain`. For another region or a proxy, configure the appropriate
direct API URL via `Maxio:BaseUrl`. The client uses Basic API-key
authentication and does not support the separate bearer-authenticated Maxio
API Gateway.

To verify locally, from the repository root:

1. Start PublicApi on the assigned HTTPS port:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $port = [int]$env:APP_PORT_BLOCK_BASE + 3
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$port"
   ```

2. In a second PowerShell window, authenticate and inspect the plans:

   ```powershell
   $port = [int]$env:APP_PORT_BLOCK_BASE + 3
   $api = "https://localhost:$port/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

3. Subscribe and read the account. Repeating the POST returns the same subscription:

   ```powershell
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

All three endpoints require a PublicApi bearer token. The POST uses a product
handle from the plans response, never a Maxio customer or user ID supplied by
the caller. Only unarchived products that do not require a payment profile are
offered. Prices are integer cents in the site's currency. Setup and trial
terms are included in the plans response.

No payment profile is collected. Enrollments use Maxio's remittance method
(or invoice on legacy statement sites), so invoices must be paid separately;
`balanceInCents` is the outstanding balance, not evidence of payment.
`nextBillingDate` is the end of the current recurring period. Subscription
state and price are read from Maxio on every account request.

The identity database stores a reservation for each user and plan before the
subscription POST. A repeated request looks up its Maxio reference instead of
creating again, including after a timeout. A `202 pending` response means the
outcome could not be confirmed. An operator should reconcile that reservation
against Maxio before allowing another attempt; a missing lookup alone does not
prove an earlier request failed. Never remove an uncertain reservation merely
to retry. The SQL Server identity migration creates this table automatically.
In-memory mode loses users and reservations on restart and is only for local
testing. Coordinate the Maxio four-request site limit across application
instances; each process limits itself to four and pauses after a 429.

For production, configure a unique `Jwt:SigningKey` of at least 32 bytes in
both token-issuing and token-validating hosts using secret storage. PublicApi
requires it outside Development/Testing. The sample development accounts and
the checked-in development JWT key are unsuitable for production.

Maxio reference: [authentication](https://ahshaikh.mintlify.app/introduction/authentication),
[duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention),
[create subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription),
and [subscription signup](https://ahshaikh.mintlify.app/core-concepts/subscription-signup).

