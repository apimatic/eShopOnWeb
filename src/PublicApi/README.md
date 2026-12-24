# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Advanced Billing contract in `maxio-spec/maxio/openapi.yaml`. This is independent of basket checkout. Use a **test site** for development. From the repository root, import the environment into local Development user-secrets (PowerShell):

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The same environment variables are fallbacks when the section keys are absent. `Maxio:BaseUrl`, if set, replaces the site URL including any path prefix. Use only a trusted destination: it receives the Basic credentials. The API contract uses the site subdomain for both test and live sites, not a separate environment host.

1. Set `UseOnlyInMemoryDatabase=true` and run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on its HTTPS address.
2. `POST /api/authenticate` with `username` set to `demouser@microsoft.com` and the `password` from `AuthorizationConstants.DEFAULT_PASSWORD`. Click **Authorize** and enter `Bearer ` followed by the returned `token`.
3. `GET /api/subscription-plans` returns the site's currency and eligible plans (prices in cents). Pick a `handle`. Products requiring a card or address are excluded.
4. `POST /api/subscriptions` with `{ "productHandle": "<selected handle>" }`. Expect `201` and `created: true`. Repeat to get `200`, `created: false` and the same `subscription.id`. Signup uses invoice collection, not a card payment. Active does not mean the invoice has been paid.
5. `GET /api/my-subscriptions` returns Maxio's current state, subscribed product price, interval and next billing timestamp (next assessment, otherwise current period end; nullable). Another account cannot select this customer by supplying an ID.

The Identity user ID supplies the unique customer reference. The `SubscriptionSignup` Identity migration adds a unique reservation per site, user and plan before the outbound POST. There is no local billing snapshot. In-memory Identity, including seeded user IDs and reservations, resets on restart; Maxio test data does not. Use persistent Identity storage for real deployments.

A definitive rejection releases the reservation. An ambiguous outcome (e.g. a timeout after Maxio accepted the request) does not. Repeating the request reads Maxio first; `409` means confirmation is still pending. If this persists, operations should reconcile the logged subscription reference using Maxio's subscription lookup before clearing a reservation. Never clear one while the original write may still succeed. Re-enrollment after cancellation and plan changes are outside this flow.

`dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionTests` uses an isolated handler and does not call the sandbox.

