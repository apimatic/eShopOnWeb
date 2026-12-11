# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscriptions

Endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (body `{"planHandle":"..."}`), `GET /api/my-subscriptions` (JWT required).
Configuration (host refuses to start without the first three): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim).
Set them with `dotnet user-secrets set "Maxio:ApiKey" "<value>"` in `src/PublicApi` or as `Maxio__ApiKey` etc. environment variables. Never commit values.
The project references the Maxio SDK from the local plugin install (`marketplace/plugins/maxio/sdk/dotnet`); re-point the ProjectReference on another machine.
