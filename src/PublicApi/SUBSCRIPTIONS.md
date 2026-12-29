# Subscriptions (Maxio Advanced Billing)

Recurring subscriptions, additive to the cart/checkout flow. Maxio is the system of record; PublicApi holds no
subscription state. The Maxio customer `reference` is the lower-cased JWT user name.

| Route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Products of the configured product family (`isTruncated` flags a capped list) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe (201 new, 200 if the caller already holds that plan live) |
| `GET /api/my-subscriptions` | The caller's subscriptions |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Move to another offered plan |
| `POST /api/subscriptions/{id}/cancel` | Cancel now |

All routes need a JWT (`POST /api/authenticate`). Another user's subscription id answers 404.

## Configuration (section `Maxio:`)

`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` (used verbatim when set).
The host refuses to start when a required key is missing. Load secrets with user-secrets, e.g.
`dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`.

The project references the Maxio SDK by a path into the local Maxio plugin install (machine-local; re-point it with
`dotnet remove reference` / `dotnet add reference` on another machine).
