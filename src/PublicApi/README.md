# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Recurring plans, next to the one-time catalog/basket/order flow. Maxio is the system of record. All three endpoints need a bearer token from `POST api/authenticate`; the shopper is always the user in the token.

| Endpoint | Answer |
| --- | --- |
| `GET api/subscription-plans` | The plans of the configured product family |
| `POST api/subscriptions` with `{ "planHandle": "..." }` | `201` created, `200` the shopper already had this plan, `202` Maxio has not confirmed it yet (repeating the request is safe) |
| `GET api/my-subscriptions` | The shopper's subscriptions, newest first, ended ones included |

Errors: `400` missing or unknown plan, `401` no valid user, `422` refused by Maxio or the plan needs a payment method, `502`/`503`/`504` Maxio unavailable, busy or too slow.

### Settings

The host does not start when a required setting is missing.

| Key | Required | |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret: user-secrets or a secret store, never `appsettings*.json` |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | The Maxio site |
| `Maxio:ProductFamilyHandle` | yes | The product family whose plans are offered |
| `Maxio:BaseUrl` | no | Used as the API base address as it is, instead of one built from the subdomain. EU-hosted sites need it |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

Settings are read once: restart after changing one.

### How duplicates are prevented

Before anything is created at Maxio, a row in `BillingClaims` claims the right to do so; its primary key refuses a second simultaneous request, across instances too when they share a SQL Server database. If the answer to a create is lost, the record is looked up by the reference we gave it, and `BillingClaimSweepService` settles what is still open after two minutes. With `UseOnlyInMemoryDatabase` claims do not survive a restart; Maxio is still asked for an existing subscription before one is created.

### Building

The Maxio SDK is not on NuGet. It is referenced as a project inside the maxio-advanced-billing plugin and needs the .NET 10 SDK to compile. When the plugin is not at the default path, set `MaxioSdkProject` (environment variable or `-p:MaxioSdkProject=...`) to its `MaxioAdvancedBilling.csproj`.
