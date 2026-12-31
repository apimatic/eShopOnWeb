# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring plans, billed by Maxio Advanced Billing. All three endpoints need a bearer token from `api/authenticate`; the shopper is whoever the token names.

| Endpoint | Purpose |
| --- | --- |
| `GET api/subscription-plans` | The products of the configured product family |
| `POST api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. `201` created, `200` already subscribed, `202` outcome not confirmed yet (repeating is safe) |
| `GET api/my-subscriptions` | The caller's subscriptions, ended ones included |

Failures: `400` plan not offered, `422` refused by the billing provider, `502`/`503` billing unavailable.

### Configuration

The host does not start without these. Use user-secrets in development and environment variables (`Maxio__ApiKey`, ...) elsewhere; never commit values.

| Key | |
| --- | --- |
| `Maxio:ApiKey` | Required. Read at startup: restart after rotating it |
| `Maxio:ProductFamilyHandle` | Required |
| `Maxio:Subdomain` | Required unless `Maxio:BaseUrl` is set |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of the address derived from the subdomain, e.g. for a site hosted in the EU |

### Building

The Maxio SDK is not on NuGet: it ships as source in the maxio-advanced-billing plugin and needs the .NET 10 SDK to build. Set the `MaxioSdkProject` environment variable (or MSBuild property) to the plugin's `MaxioAdvancedBilling.csproj` if it is not at the default location in `Infrastructure.Maxio.csproj`.

### How duplicates are prevented

Before anything is created at Maxio, its reference is claimed as a primary key in the `BillingClaims` table, so only one of several simultaneous requests gets to create it. References derive from the username, plan and attempt, so existing customers and subscriptions are found again even if the table is lost. A create that got no answer is looked up instead of repeated, and `BillingSettlementWorker` settles what stays unknown.
