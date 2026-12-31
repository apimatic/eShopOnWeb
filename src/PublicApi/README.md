# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring subscriptions are billed by [Maxio Advanced Billing](https://www.maxio.com), next to and independent of the basket and checkout. All endpoints need a bearer token from `POST /api/authenticate`; the shopper is always the token's user.

| Endpoint | Does |
| --- | --- |
| `GET /api/subscription-plans` | Lists the plans of the configured product family. |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the shopper. 201 when created, 200 with the same subscription when they already have the plan. |
| `GET /api/my-subscriptions` | Lists the shopper's subscriptions, newest first, ended ones included. |

Errors: 400 no plan given, 404 unknown plan, 409 the same request is still being processed, 422 refused by the billing service or the plan needs a payment method, 502/503 billing unavailable, 504 the outcome is not known yet (check `my-subscriptions`; it is settled automatically).

### Configuration

The host does not start without these. Keep the values out of the repository.

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | API key of the Maxio site |
| `Maxio:Subdomain` | Site subdomain; not needed when `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the one derived from the subdomain, for example for an EU-hosted site |

    dotnet user-secrets set "Maxio:ApiKey" "<key>"

### Building

The Maxio SDK is not on NuGet. `Infrastructure.csproj` references its source inside the `maxio-advanced-billing` plugin; where the plugin is installed elsewhere (another machine, CI, Docker), set the `MaxioSdkProject` environment variable or MSBuild property to the full path of `MaxioAdvancedBilling.csproj`. The SDK needs the .NET 10 SDK to compile.

### How duplicates are prevented

Before writing to Maxio, a request inserts a row in `BillingClaims` whose primary key is the reference of the record it is about to create. A second request is refused by the database, waits for the first, and returns its result. References are derived from the user name and plan, so a lost local database is recovered from Maxio. With SQL Server, apply the `AddBillingClaims` migration.
