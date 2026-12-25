# Subscription billing

The PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions` (JSON `{ "planHandle": "..." }`), and `GET /api/my-subscriptions`. The user is resolved from the authenticated token. Prices are in the site's currency and in the minor units Maxio calls cents. Subscription state, recurring price, currency, and current period end come from Maxio. Plans are the active products in the configured family; the default price point is used.

Enrollment uses the existing customer or creates one using the identity user ID as its unique Maxio customer reference. It uses `remittance` collection for relationship invoicing sites and `invoice` for legacy sites. This creates invoices without collecting a payment method; invoice collection and payment are handled in Maxio. A plan that requires payment details or other signup information may not be enrollable through this API.

## Run and verify on Windows

The Maxio variables must refer to a test site. User secrets are per project and outside the repository. For the US endpoint, `Maxio:BaseUrl` can be omitted; for an EU site set it to the site's `https://<site>.ebilling.maxio.com/` address. When set, the override is used in place of the US subdomain URL.

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --no-launch-profile --urls 'https://localhost:57883;http://localhost:57884'
```

In another PowerShell window:

```powershell
$root = 'https://localhost:57883'
$login = Invoke-RestMethod -Method Post -Uri "$root/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$auth = @{ Authorization = "Bearer $($login.token)" }
$plans = Invoke-RestMethod -Uri "$root/api/subscription-plans" -Headers $auth
$plans
$body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "$root/api/subscriptions" -Headers $auth -ContentType 'application/json' -Body $body
Invoke-RestMethod -Method Post -Uri "$root/api/subscriptions" -Headers $auth -ContentType 'application/json' -Body $body
Invoke-RestMethod -Uri "$root/api/my-subscriptions" -Headers $auth
```

Select a handle from `$plans` if the configured family has a different catalog. The two POSTs return the same subscription once Maxio has completed the signup. HTTP 202 means the result is still being reconciled; retry the same request. Use `dotnet dev-certs https --check --trust` if the development certificate is not trusted. The development database and its seeded user IDs are discarded on restart, so the existing Maxio customer and enrollment are not recovered after an in-memory restart.

## Deployment and recovery

Use a persistent shared identity database and apply the included identity migration before serving requests; the application's normal SQL Server startup also applies identity migrations. Configure `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optionally `Maxio:BaseUrl` with the normal configuration providers. In non-development environments configure a strong private `Jwt:Key` (at least 32 UTF-8 bytes), shared by the token issuer and PublicApi. The existing demo users and development JWT key are for local use only. Existing application dependencies and identity configuration should be reviewed before production deployment.

One durable reservation is allowed per identity user, site, and product. It is inserted before the Maxio create call and prevents duplicate creates across application instances sharing the database. Subsequent requests find the subscription by its reservation reference. This policy also prevents a second subscription for the same product after cancellation; changing that policy requires an explicit new enrollment lifecycle.

If creation fails or its outcome is uncertain, the reservation remains and the API returns 202. Maxio validation failures can also require investigation. The warning log includes the reservation reference and HTTP status, without credentials or response bodies. An operator should inspect that reference in Maxio and the `SubscriptionEnrollments` table. A found subscription will be returned on retry. If no subscription exists, only release the reservation after confirming with Maxio that no create is still in flight and no subscription can appear later; otherwise another create could duplicate billing. A crash before the create call has the same conservative recovery procedure.
