# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Load the sandbox configuration into PublicApi user secrets from the supplied environment variables. Run this from the repository root in PowerShell.

   ```powershell
   @{
     Maxio = @{
       ApiKey = $env:MAXIO_API_KEY
       Subdomain = $env:MAXIO_SITE_SUBDOMAIN
       ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
     }
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The default URL follows the US server template in the OpenAPI spec. Set `Maxio:BaseUrl` for a different API base address, including any path prefix. For an EU site, use its `https://{site}.ebilling.maxio.com` address. [Maxio OpenAPI spec](../../maxio-spec/maxio/openapi.yaml)

2. Check HTTPS and start PublicApi on its assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with the seeded sandbox account `demouser@microsoft.com` and password `Pass@word1`. Under **Authorize**, enter `Bearer ` followed by the returned `token`.
4. Call `GET /api/subscription-plans`. The seeded `eshop-pro` and `basic-plan` are USD 299.00 and USD 29.00 per month. The list includes active plans in the configured family that can be enrolled through the cardless flow.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the Maxio subscription ID, plan, price in cents, currency, state, and `nextBillingAt`. Send the same request again and expect `200` with the same ID. Signup uses Maxio invoice collection and requires no card capture.
6. Call `GET /api/my-subscriptions` and confirm the same ID. Sign in as the seeded `admin@microsoft.com` with the same sandbox password and verify that the demo shopper's subscription is absent from that account.

## Enrollment and recovery

- The API derives the Maxio customer reference from the signed Identity user ID. It enrolls a shopper once per plan and reads the current subscription details directly from Maxio. It uses the account email for customer contact and derives a display label because the sample Identity profile has no name fields.
- The existing Identity database stores a signup reservation before sending the create request. SQL Server applies the reservation table migration at startup. If a create outcome is uncertain, repeating the POST looks up the Maxio reference and returns `409` while confirmation is unavailable. An operator can find the reference in `SubscriptionSignupAttempts` or the API logs and resolve the reservation after confirming the upstream outcome. A documented Maxio validation rejection allows another attempt.
- In-memory mode resets the sample Identity users and reservations on restart. Maxio retains its sandbox records. Use a persistent Identity database in deployed environments and share it across API replicas.
- Set a private `Jwt:SigningKey` of at least 32 bytes for persistent bearer tokens and share it with Web if Web issues API tokens. PublicApi uses a process-local signing key when Maxio is configured and the setting is absent. Enable billing with real user accounts when deploying outside the sandbox.

