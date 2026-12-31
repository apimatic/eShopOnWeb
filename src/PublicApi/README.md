# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring subscriptions are billed through Maxio Advanced Billing, which is the system of record. All three endpoints need a bearer token from `POST /api/authenticate`; the shopper is always the one named in the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | The plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | Subscribe. `201` created, `200` the shopper already has it, `202` not confirmed by Maxio yet |
| `GET /api/my-subscriptions` | The shopper's subscriptions, ended ones included |

Subscribing is safe to repeat. Before each write to Maxio a row is inserted in `BillingClaims`, whose primary key refuses a second request for the same customer or subscription. A write whose outcome is unclear is never repeated blindly: it is looked up again by its reference, at once and then every minute in the background.

### Settings

The host does not start without these. Keep the values out of the repository: use user-secrets in development and environment variables (`Maxio__ApiKey`) or a secret store elsewhere.

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | API key of the Maxio site |
| `Maxio:Subdomain` | The site's subdomain. Not needed when `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the one derived from the subdomain, for example for an EU site |

### Building

The Maxio SDK is not on NuGet. `PublicApi.csproj` references its source inside the `maxio-advanced-billing` plugin; set the `MaxioSdkProject` environment variable to the full path of `MaxioAdvancedBilling.csproj` when the plugin is installed elsewhere. Building it needs the .NET 10 SDK.
