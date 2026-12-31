# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing

| Endpoint | What it does |
| --- | --- |
| `GET api/subscription-plans` | The plans on offer: the products of one Maxio product family |
| `POST api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the caller. `201` new, `200` already subscribed, `202` not confirmed yet |
| `GET api/my-subscriptions` | The caller's subscriptions, read from Maxio |

All three need a bearer token from `POST api/authenticate`. Maxio Advanced Billing is the system of record. The
`BillingClaims` table only makes sure that a repeated request never creates a second customer or subscription.

### Configuration

The application does not start without these. Keep them in user-secrets or environment variables (`Maxio__ApiKey`), never in a file of this repository.

| Key | |
| --- | --- |
| `Maxio:ApiKey` | API key of the Maxio site |
| `Maxio:Subdomain` | The site, as in `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | The product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. The API base address, used as given instead of one derived from the subdomain. Needed for a site hosted in the EU |

### Building

The Maxio SDK is not on NuGet: `src/Infrastructure.Maxio` references its source in the maxio-advanced-billing plugin.
When that is not at the default path, set the environment variable `MaxioSdkProject` to its
`sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Building it needs the .NET 10 SDK.
