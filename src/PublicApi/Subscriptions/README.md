# Maxio subscriptions (PublicApi)

Endpoints (JWT; identity = `ClaimTypes.Name` of the token):
`GET /api/subscription-plans`, `POST /api/subscriptions` `{"planHandle":"..."}`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` `{"planHandle":"..."}`, `POST /api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim when set).
Load the values with user-secrets (`dotnet user-secrets set "Maxio:ApiKey" ... --project src/PublicApi`); never commit them.

The SDK is referenced by project path from the `maxio` plugin install (local to this machine; re-point with
`dotnet remove/add reference` elsewhere).

Run locally: `DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi`
