# Subscription API

The endpoints require a PublicApi bearer token. `GET /api/subscription-plans` returns the configured family's unarchived plans, currency, collection method, and a `truncated` flag. `POST /api/subscriptions` accepts `{ "planHandle": "..." }`; `GET /api/my-subscriptions` reports the current provider state. Enrollment uses invoice/remittance collection; it does not collect a card. Only one enrollment is allowed per account. A different plan returns 409; an unresolved request returns 202/pending while reconciliation continues.

## Sandbox verification (PowerShell)

1. Install the Maxio plugin at the location referenced by `PublicApi.csproj`; otherwise update that project reference to the installed plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Populate user-secrets from the supplied environment:

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   `Maxio:BaseUrl` is an optional full base-address override. Development checks that the configured site is a test site. The credentials are captured when the client is initialized; restart after rotation.

2. Start PublicApi in a separate terminal:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Use the HTTPS address printed by the host. For the provided launch profile:

   ```powershell
   $url = 'https://localhost:57903'
   $auth = Invoke-RestMethod -SkipCertificateCheck -Method Post "$url/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod -SkipCertificateCheck "$url/api/subscription-plans" -Headers $headers
   Invoke-RestMethod -SkipCertificateCheck -Method Post "$url/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
   Invoke-RestMethod -SkipCertificateCheck "$url/api/my-subscriptions" -Headers $headers
   ```

   Repeat the POST to confirm it returns the same subscription. `-SkipCertificateCheck` is only for local development when the development certificate is not trusted.

In-memory identities and claims disappear on restart. A new run creates a new demo identity, so do not use this mode to establish cross-restart deduplication. Production needs the Identity SQL migrations, a persistent shared database, a strong `Jwt:SigningKey` shared by token issuers and PublicApi, and removal of the reference app's seeded demo credentials. A claim whose provider outcome cannot be established remains pending and requires operator investigation; do not delete it before verifying the provider. Existing sample dependencies also report vulnerability advisories during restore.
