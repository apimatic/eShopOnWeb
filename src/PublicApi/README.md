# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions

`SubscriptionEndpoints` sells recurring plans, with [Maxio Advanced Billing](https://www.maxio.com) as the system of record. All three need a bearer token from `POST /api/authenticate`; the shopper is always the token's user.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | The products of the configured product family. |
| `POST /api/subscriptions` `{"planHandle": "..."}` | `201` created · `200` already subscribed to this plan · `202` not confirmed yet · `400` plan not offered · `422` declined by Maxio · `502`/`503` Maxio failed or is unavailable |
| `GET /api/my-subscriptions` | The shopper's subscriptions, read from Maxio, including ended ones. |

### Configuration

The host refuses to start when a required setting is missing. Keep the key in user-secrets or your secret store, never in `appsettings*.json`.

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. |
| `Maxio:Subdomain` | The Maxio site. Required unless `Maxio:BaseUrl` is set. |
| `Maxio:ProductFamilyHandle` | Required. The family whose products are offered. |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API base address, e.g. for a site outside the US environment. |

A changed setting takes effect after a restart.

### How duplicates are prevented

Every customer and subscription gets a reference derived from the user and the plan. Before creating one, the API inserts a row with that reference as primary key into `BillingClaims`, so the database refuses the second of two simultaneous requests. When a create's outcome is unknown, for example because the connection dropped, the API looks the reference up in Maxio rather than sending it again; what cannot be settled at once is settled by `BillingClaimSweeper`.

### Building

The Maxio SDK is not on NuGet. `Infrastructure.csproj` references its source inside the maxio-advanced-billing plugin and needs a .NET 10 SDK to compile it. If the plugin is installed elsewhere, build with `-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`.
