# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is
the system of record; nothing about a subscription is stored locally. All endpoints need a JWT from
`POST /api/authenticate`, and the shopper's identity comes from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured Maxio product family (`isComplete` is false if the listing was cut short) |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | Subscribe. **201** means created; **200** with `alreadyInRequestedState: true` means you already hold a live subscription to that plan. Double-clicks never create two |
| `GET /api/my-subscriptions` | The caller's subscriptions (newest first, any state) |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "basic-plan" }` | Immediate plan change (repeating it is a no-op) |
| `POST /api/subscriptions/{id}/cancel` | Immediate cancellation (repeating it is a no-op) |

Errors: 400 invalid input or unknown plan · 404 not your subscription · 409 wrong state (e.g. switching a canceled
subscription) · 422 refused by Maxio (its message is passed through) · 502 Maxio unavailable or misconfigured ·
504 a write whose outcome could not be confirmed (check `GET /api/my-subscriptions`; retrying is safe).

No card is captured, so subscriptions are invoiced rather than auto-charged: `remittance` collection on
Relationship-Invoicing sites, `invoice` on statement-based sites.

### Configuration

The host refuses to start unless these are set. Never put the values in a file in this repository:

| Key | Source |
| --- | --- |
| `Maxio:ApiKey` | user-secrets, or the `MAXIO_API_KEY` environment variable |
| `Maxio:Subdomain` | user-secrets, or `MAXIO_SITE_SUBDOMAIN` (not needed when `Maxio:BaseUrl` is set) |
| `Maxio:ProductFamilyHandle` | user-secrets, or `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | optional; when set it is used verbatim as the API base address |

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The Maxio .NET SDK is not on NuGet. `src/Infrastructure` references it from the Claude Code `maxio` plugin, by
default at `../marketplace/plugins/maxio/sdk/dotnet` next to the repository; override the path with
`-p:MaxioSdkProjectPath=<path to MaxioAdvancedBilling.csproj>`. It needs the .NET 10 SDK, which `global.json`
allows via `rollForward: latestMajor`. The projects still target `net8.0`.
