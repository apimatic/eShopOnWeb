# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi uses Maxio Advanced Billing to list plans, enroll shoppers, and read their current subscriptions. The integration uses the bundled `maxio-spec/maxio/openapi.yaml` contract. Plans are discovered by the configured family handle and include active products that can be subscribed to without collecting card details. Cardless signups use Maxio invoice collection.

### Run against the sandbox

From the repository root in PowerShell, import the sandbox credentials into the PublicApi user-secret store, then start the launch profile on its assigned ports.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

dotnet dev-certs https --check --trust
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

`Maxio:BaseUrl` optionally replaces the base address derived from the subdomain. Set it through configuration when the deployment needs an override. For a stable JWT across PublicApi instances and restarts, set `Authentication:PublicApiSigningKey` to the same base64-encoded random key of at least 32 bytes on each instance. PublicApi generates a process-local key by default.

### Verify in Swagger

1. Open `/swagger` on the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy the response token into **Authorize** with the `Bearer ` prefix.
2. Call `GET /api/subscription-plans`. Confirm that `eshop-pro` is `29900` USD cents per month and `basic-plan` is `2900` USD cents per month.
3. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. The confirmation includes the Maxio subscription ID, plan, recurring price, state, and next billing attempt. You can also provide `firstName` and `lastName` for the new billing contact. The API takes the email from the authenticated account and uses `eShop Shopper` as the default billing name.
4. Repeat the same POST. A new subscription returns `201 Created` and a repeat returns `200 OK` with the same subscription ID. If Maxio is still processing the signup, the API returns `202 Accepted` and you can check its state with `GET /api/my-subscriptions`.
5. Call `GET /api/my-subscriptions` and confirm the Pro subscription appears once. You can also subscribe to `basic-plan` to verify a second enrollment under the same account.

An enrollment uses one Maxio reference per persistent Identity user ID and plan handle. Repeating a signup returns that enrollment even if its Maxio state has since changed. In-memory Identity creates new demo account IDs on restart, so use a persistent Identity database to keep access to the same Maxio subscriptions across restarts.

