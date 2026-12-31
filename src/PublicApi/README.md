# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing

Recurring plans are sold through Maxio Advanced Billing, next to and independent of the basket and orders.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | The plans on offer: the active products of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. 201 when created, 200 with the existing subscription when the shopper already holds the plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, read from Maxio |

All three need a bearer token from `POST /api/authenticate`; the shopper is whoever the token names.

### Configuration

The host does not start without these. Keep them in user-secrets or another secret store, never in this repository.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key of the Maxio site |
| `Maxio:Subdomain` | Subdomain of the site. Not needed when `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address as is |

### Building

The Maxio SDK is not on NuGet. It ships as source in the `maxio-advanced-billing` plugin and is referenced from there by
`src/Infrastructure/Infrastructure.csproj`. If the plugin is somewhere else on your machine, set the `MaxioSdkProject`
environment variable to the full path of `MaxioAdvancedBilling.csproj`. The SDK needs the .NET 10 SDK to compile.
