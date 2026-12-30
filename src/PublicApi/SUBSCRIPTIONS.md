# Subscription billing

The PublicApi endpoints use Maxio as the source of subscription state. They require a PublicApi JWT. `GET /api/subscription-plans` returns the configured family's available plans, `POST /api/subscriptions` accepts `{ "productHandle": "..." }`, and `GET /api/my-subscriptions` returns the caller's subscriptions. Prices are in cents. The demo uses remittance collection: no card is collected and Maxio issues the charge for offline payment.

## Local setup and verification

The Maxio SDK project is referenced in place from the installed plugin. The relative project reference in `PublicApi.csproj` must be adjusted if the plugin is installed elsewhere; the SDK is not a NuGet package.

In PowerShell, from the repository root, configure the PublicApi user secrets from the supplied sandbox environment variables (the setup in this workspace has already done this):

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$bytes = [byte[]]::new(48)
[System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
dotnet user-secrets set 'Jwt:SigningKey' ([Convert]::ToBase64String($bytes)) --project src/PublicApi
dotnet user-secrets set 'Jwt:SigningKey' ([Convert]::ToBase64String($bytes)) --project src/Web
```

For another deployment supply the same `Maxio:` keys and `Jwt:SigningKey` through its secret configuration. Web and PublicApi must share `Jwt:SigningKey` for the existing admin flow. The optional `Maxio:BaseUrl` overrides the SDK's site URL. Changing secrets requires a restart. The JWT key must contain at least 32 UTF-8 bytes and must be shared by instances; changing it invalidates existing tokens. Tokens previously signed with the reference app's checked-in key are no longer accepted.

1. Set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`, then run `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. POST to `https://localhost:18643/api/authenticate` with JSON `{ "username": "demouser@microsoft.com", "password": "Pass@word1" }`; save its `token` as a Bearer token.
3. GET `/api/subscription-plans` with that token. POST `/api/subscriptions` with a returned product handle; GET `/api/my-subscriptions` with the same token. The response shows the provider's plan, amount, currency, state and next billing date. Repeating the POST for the same account and plan returns the existing subscription; a concurrent request can return 409 while the first is in progress.

The seeded demo password is for local testing only. Use real identity and secure secrets in deployment. In-memory mode loses identities and claims on restart, so it cannot prevent duplicates across restarts. SQL deployments apply the included catalog migration and must share the catalog database across instances. A claim is kept after an uncertain provider response; subsequent POSTs reconcile by reference and `pendingReconciliation` signals unresolved claims. If the provider never makes the result visible, an operator must establish the outcome before clearing a claim. Lists report `truncated` if their page limit is reached.
