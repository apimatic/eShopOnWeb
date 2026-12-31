# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans, billed by Maxio Advanced Billing. This is separate from the basket and order flow. All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The plans in the configured product family |
| `POST /api/subscriptions` with `{ "productHandle": "..." }` | `201` when a subscription is created, `200` when the shopper already has that plan, `409` while an earlier request is still in progress |
| `GET /api/my-subscriptions` | The shopper's subscriptions, read from Maxio |

### Settings

The host refuses to start when a required setting is missing. Keep the API key in user-secrets or the environment (`Maxio__ApiKey`), never in a settings file.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain (US hosting) |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used as the API base address in place of the one derived from the subdomain |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

### Behaviour worth knowing

- The shopper's lower-cased user name is the Maxio customer reference.
- No card is captured: subscriptions use the `remittance` (invoice) collection method.
- A short-lived claim in the catalog database stops concurrent requests from creating duplicates. With the in-memory database it only covers a single instance.
- The Maxio .NET SDK is referenced as a project inside the plugin directory, so building `PublicApi` (including its Dockerfile) needs that directory at the same relative path.
