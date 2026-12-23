# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

Recurring plans are billed through Maxio Advanced Billing, which is the system of record. All three endpoints need a bearer token from `POST /api/authenticate`; the caller is always the user in the token.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` subscribed, `200` already subscribed, `202` outcome still being confirmed, `400` plan not offered, `422` refused by Maxio |
| `GET /api/my-subscriptions` | The caller's subscriptions, ended ones included |

`502` means our Maxio settings are wrong, `503` that Maxio is unavailable.

### Configuration

The API refuses to start when a required setting is missing. Never commit the values: use user-secrets in development and your secret store (e.g. `Maxio__ApiKey`) elsewhere. A changed value takes effect after a restart.

| Key | Required | |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | The Maxio site |
| `Maxio:ProductFamilyHandle` | yes | The family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address, e.g. for a site hosted in the EU |

The Maxio SDK is not on NuGet; it is referenced as source from the `maxio-advanced-billing` plugin and needs the .NET 10 SDK to build. If the plugin is not at the default path in `Infrastructure.csproj`, set the `MaxioSdkProject` environment variable to the full path of `MaxioAdvancedBilling.csproj`.

### How double subscriptions are prevented

Before anything is created in Maxio, `BillingWriteGuard` inserts a row into `BillingClaims` whose primary key is the reference of the record to create, so the database lets only one request through. Writes are sent once. If the answer is lost, the reference is looked up in Maxio, and `BillingClaimSweeper` settles whatever could not be settled right away.
