# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The three JWT-protected endpoints are `GET /api/subscription-plans`, `POST /api/subscriptions` (body: `{"productHandle":"eshop-pro"}`), and `GET /api/my-subscriptions`. Plans are read from the configured Maxio product family; plans requiring a payment profile are excluded. Enrollment uses invoiced remittance (or invoice on legacy sites), so the customer owes the invoiced charges and is not automatically charged. The response reports the actual Maxio state, recurring product price, currency, next regular billing date, and collection method. A subscription still being created can temporarily have a pending state and no billing date.

### Run locally (PowerShell)

1. Provide the sandbox environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. Store them outside the repository:

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   `Maxio:BaseUrl` optionally overrides the derived `https://<subdomain>.chargify.com` base address. Set it in user-secrets or with `Maxio__BaseUrl`; it is not required for this sandbox. The settings use standard .NET configuration, so production can use `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, and `Maxio__BaseUrl` from its secret provider or environment.

2. Trust the HTTPS development certificate if necessary and start PublicApi from the repository root:

   ```powershell
   dotnet dev-certs https --check --trust
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --no-launch-profile --urls https://localhost:21703
   ```

3. In another PowerShell window, authenticate and exercise the flow:

   ```powershell
   $api = 'https://localhost:21703/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   The repeat returns the same subscription; `basic-plan` is another sandbox option. These calls create sandbox invoices/subscriptions. The API process can be stopped with Ctrl+C.

### Operation

Maxio is the source of subscription state. Customer references identify the Identity user; the Identity database stores a unique reservation per site, user and plan before the billable request. Repeated requests reconcile by subscription reference rather than sending another creation request. If Maxio's response is lost, a `502` or `202` can indicate an unresolved request; repeat the same request to look it up. Maxio's duplicate-prevention token is valid for only 60 minutes, so the application never automatically resends an unresolved creation. Operators can find the reservation in `SubscriptionEnrollments`; its `Id` corresponds to Maxio reference `eshop-sub-` followed by the GUID in `N` format. Investigate the request in Maxio and reconcile it before any manual reset; a missing lookup alone does not prove that an in-flight request failed.

The in-memory database loses identities and reservations on restart, and is for local demonstration only. A persistent shared SQL Server Identity database with the included migration is required for durable duplicate protection across restarts and instances. The app's existing startup applies Identity migrations when using SQL Server. Identity only stores email, so new Maxio customers use the email as the first name and `Customer` as the last name.

Outside development, configure a unique random `Jwt:SigningKey` of at least 32 bytes via a secret provider (or `Jwt__SigningKey` environment variable) on both Web and PublicApi. Development retains the reference app's test key and seeded credentials; replace those credentials and configure the remaining reference-app security settings before deployment.

