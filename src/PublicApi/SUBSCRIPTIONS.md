# Subscription billing

The PublicApi endpoints use the Maxio Advanced Billing API described in `maxio-spec/maxio`.
They require the PublicApi bearer token. Plan prices are the default product prices and
the site's default currency; subscriptions report their own recurring price, currency,
state, balance, and billing dates from Maxio. Enrollment uses **remittance** collection:
Maxio issues an invoice and the balance remains payable; no card is collected or charged.
One application enrollment per account and product handle is allowed, including after
cancellation. Subscription state and price are always read from Maxio.

## Run locally

The Maxio API key, site subdomain and product family are loaded from the PublicApi user
secrets store as `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`.
To populate them from the supplied sandbox environment variables, from the repository root:

```powershell
dotnet user-secrets set --project src/PublicApi Maxio:ApiKey $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

Set optional `Maxio:BaseUrl` to override the `https://{subdomain}.chargify.com` API
address. For non-development deployments provide the same `Maxio` configuration keys
through the deployment's secret/configuration provider. Use a Maxio sandbox site for
development and testing.

In a PowerShell terminal, start the API on the assigned port:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet dev-certs https --trust
dotnet run --project src/PublicApi --no-launch-profile --urls https://localhost:57583
```

In a second terminal, obtain a token and exercise the endpoints:

```powershell
$api = 'https://localhost:57583'
$login = Invoke-RestMethod -Method Post "$api/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod -Method Post "$api/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

Use a handle returned by the plans endpoint for a different catalog. Repeat the POST to
receive the same subscription. Concurrent requests can receive HTTP 409 while the first
request is in progress; retry to reconcile. HTTP 422 means Maxio rejected enrollment and
requires investigation; HTTP 502/503 indicates billing service failure or timeout.

## Durability and recovery

Customer references use the Identity user ID, and Maxio enforces customer-reference
uniqueness. Before subscription creation, the app inserts a durable unique reservation
derived from the user ID, family handle and product handle. Only its owner sends the
non-idempotent creation request. A retry looks up the subscription by that reference and
checks customer and product ownership. A failed or interrupted POST is never automatically
replayed: if lookup cannot confirm creation, the reservation remains pending. Operators
must investigate Maxio and the original request before manually resolving the reservation;
do not delete it while a request may still be in flight or while the Maxio result is
uncertain. A definitive rejection is also retained and requires operator investigation.

The SQL Server Identity migration creates `SubscriptionEnrollments`; all API instances
must share the same persistent Identity database. The in-memory provider is only for local
testing: it loses users and reservations on restart and cannot provide crash recovery.
The app does not automatically create a replacement subscription after cancellation.

This reference app's existing JWT signing key and demo credentials are hard-coded, and
its dependencies report security advisories. Replace those and harden the host before
using it in production.
