# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

Recurring plans are billed by [Maxio Advanced Billing](https://www.maxio.com), the system of record. They are separate from the one-time basket and checkout. All three endpoints need a bearer token from `POST /api/authenticate`; the shopper is taken from the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` created, `200` already subscribed to that plan, `202` accepted but not confirmed by Maxio yet (repeat the request or check `my-subscriptions`) |
| `GET /api/my-subscriptions` | The shopper's subscriptions: plan, price, state and next billing date |

Errors: `400` missing or unknown plan, `422` refused by Maxio (with its reason), `502` Maxio settings are wrong, `503`/`504` Maxio is unavailable or too slow.

### Configuration

The host does not start while a required setting is missing. Use user-secrets in development (`dotnet user-secrets set "Maxio:ApiKey" "..." --project src/PublicApi`) and environment variables (`Maxio__ApiKey`) or a secret store elsewhere. Never commit the key.

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required |
| `Maxio:ProductFamilyHandle` | Required. The family whose plans are offered |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set |
| `Maxio:BaseUrl` | Optional. Used as is instead of the address derived from the subdomain, e.g. for a site hosted in the EU |

### How duplicates are prevented

Before anything is created at Maxio, a row in `BillingClaims` is inserted whose primary key is derived from the user name and plan, so of several simultaneous requests one proceeds and the others wait for its result. Maxio is then checked for an existing subscription, which also covers a lost local database. A create whose answer is lost is looked up by its reference, never sent again blindly; `BillingClaimSweeper` settles what remains open.

### The Maxio SDK

The SDK is not on NuGet. `src/Infrastructure/Infrastructure.csproj` references its source inside the installed `maxio-advanced-billing` plugin, and building it takes the .NET 10 SDK. If the plugin is elsewhere, set the `MaxioSdkProject` environment variable to the path of `MaxioAdvancedBilling.csproj`.
