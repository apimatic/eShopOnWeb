# Subscription billing in PublicApi

This integration uses the Maxio Advanced Billing contract in `maxio-spec/maxio`. It lists the current unarchived products in the configured family and creates subscriptions with **remittance** collection: invoices are due without an automatic card charge. The response shows the collection method, subscription price, currency, state and next regular billing date. The Maxio site must support remittance. The existing basket and checkout are unchanged.

## Configuration

The development environment loads these PublicApi user secrets, already initialized from the supplied environment variables on this machine:

```powershell
dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

`Maxio:BaseUrl` is optional. When present it overrides the US site URL derived from the subdomain; for an EU site, supply the appropriate site URL from the Maxio contract. Use HTTPS except for loopback test servers. `MAXIO_ENVIRONMENT` identifies the supplied sandbox; make sure the configured site and any override point to that sandbox when testing. Secrets must come from a secure configuration provider in deployed environments, for example `Maxio__ApiKey`, `Maxio__Subdomain` and `Maxio__ProductFamilyHandle` environment variables.

The sample previously used a public constant to sign JWTs. Outside Development, set `Jwt:SigningKey` to a high-entropy secret of at least 32 bytes on PublicApi and any Web host issuing its tokens. Development retains the sample key for local tests. Protect the signing key and disable the sample seeded accounts and passwords in a real deployment.

## Verify locally (PowerShell)

1. From the repository root, run the API in a terminal:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell terminal, authenticate and list plans. The certificate check is skipped here only for this local development host.

   ```powershell
   $api = 'https://localhost:57643/api'
   $auth = Invoke-RestMethod -SkipCertificateCheck -Method Post "$api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod -SkipCertificateCheck -Headers $headers "$api/subscription-plans"
   ```

3. Subscribe using a handle returned above, then repeat the same request and list the account's subscriptions:

   ```powershell
   $body = '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod -SkipCertificateCheck -Headers $headers -Method Post "$api/subscriptions" -ContentType 'application/json' -Body $body
   Invoke-RestMethod -SkipCertificateCheck -Headers $headers -Method Post "$api/subscriptions" -ContentType 'application/json' -Body $body
   Invoke-RestMethod -SkipCertificateCheck -Headers $headers "$api/my-subscriptions"
   ```

   The repeated request returns the same subscription ID. Unauthenticated requests receive 401; handles outside the configured family receive 400. The API returns 422 if Maxio rejects signup and 502 for upstream failures. A 409 means a prior create has an uncertain outcome and cannot safely be retried yet.

4. Run the failure and authorization tests with `dotnet test tests/PublicApiIntegrationTests --filter 'FullyQualifiedName~EnrollmentTests'`.

## Durability and reconciliation

A unique database reservation per user ID and product handle is committed before the single Maxio subscription create request. Duplicate callers look up that reservation's Maxio subscription reference. If the create times out or the process fails, later requests reconcile by reference; if Maxio cannot confirm it, the API keeps returning 409 and does not send another create. A rejected attempt is also retained. For an unresolved or rejected reservation, support must inspect the reservation reference and Maxio's records and resolve the outcome before allowing another purchase. This design permits one enrollment per account and plan, including a canceled or rejected enrollment; re-enrollment requires an explicit support decision. Maxio remains the source of the current subscription status and price.

For durable deployments, configure the shared SQL Server identity database and apply the included Identity migration before serving traffic (the application also applies migrations during identity seeding). All API instances must share that database. The in-memory provider is only for local testing: restarting it recreates users and loses reservations, so it cannot protect against duplicates across restarts. Keep backups and do not reset reservations while an earlier request might still be processing.
