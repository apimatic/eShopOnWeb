# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket and order flow. Maxio is the system of record.
All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Does |
| --- | --- |
| `GET /api/subscription-plans` | Lists the plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the signed-in shopper. `201` when created, `200` when they already hold the plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions with plan, price, state and next billing date |

### Settings

The host does not start unless these are set (user-secrets in Development, environment variables such as
`Maxio__ApiKey` elsewhere). Never put their values in a file in the repository.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Site subdomain (US hosting) |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address. Needed for EU-hosted sites |

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi > /dev/null
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi > /dev/null
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi > /dev/null
```

### The SDK reference

The Maxio SDK is referenced as source from the `maxio-advanced-billing` plugin directory; it is not on NuGet.
On a machine where the plugin is elsewhere, set the `MaxioSdkProject` MSBuild property (or environment
variable) to the path of `MaxioAdvancedBilling.csproj`. The PublicApi Dockerfile cannot reach that directory,
so the container image does not build until the SDK is made available inside the build context.

### Behaviour worth knowing

- No payment method is collected. Plans that do not require one are subscribed with invoice (`remittance`)
  collection; Maxio refuses plans that do require one.
- A shopper holds at most one live subscription per plan. Different plans can be held together.
- The Maxio customer reference is the lower-cased user name.
- A `503` saying the provider "has not confirmed the request yet" means the subscription may exist. Check
  `GET /api/my-subscriptions`; the request is not re-sent for two minutes.
- With SQL Server, apply the `AddSubscriptionClaims` migration (the hosts do this at start-up).
