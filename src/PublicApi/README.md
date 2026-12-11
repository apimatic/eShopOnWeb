# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow, with Maxio Advanced Billing as the
billing system of record. All three endpoints require a JWT from `POST /api/authenticate`; the caller is always the
token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) of the configured Maxio product family. `isComplete` is false if the listing was cut short. |
| `POST /api/subscriptions` | Body `{ "planHandle": "...", "firstName"?: "...", "lastName"?: "..." }`. Ensures one Maxio customer per user, then enrols them. `201 created`, `200 already_subscribed`, `202 pending_confirmation` (sent but not yet confirmed; settled on the next read), `400` unknown plan, `409` the same request is already in flight, `422` Maxio refused it. |
| `GET /api/my-subscriptions` | The caller's subscriptions as Maxio reports them (plan, price, state, `nextBillingAt`), plus any `pending` ones. |

Subscriptions are billed by invoice (`remittance` on Relationship Invoicing sites, `invoice` on Statements sites), so
no card is captured. A double-submit never reaches Maxio twice: a claim row whose primary key is (user, plan) is
written before the call.

### Configuration

The host refuses to start without these settings. Keep them out of the repository and use user-secrets locally:

```bash
dotnet user-secrets set "Maxio:ApiKey"              "<api key>"        --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain"           "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>"  --project src/PublicApi
# optional: use this base address verbatim instead of https://{subdomain}.chargify.com
dotnet user-secrets set "Maxio:BaseUrl"             "<https://...>"    --project src/PublicApi
```

In other environments, supply the same keys through configuration, for example environment variables such as
`Maxio__ApiKey`. A rotated API key takes effect on the next process start.

The SDK is referenced from the Maxio plugin's install directory
(`../marketplace/plugins/maxio/sdk/dotnet/...` in `PublicApi.csproj`). A machine without the plugin at that path must
re-point the `ProjectReference`.
