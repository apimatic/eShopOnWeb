# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel` (JWT bearer required).

Configuration (section `Maxio:`; set via user-secrets or `Maxio__*` environment variables, never in the repo):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim when set).
The host refuses to start when they are missing. The Maxio SDK is referenced by a machine-local `ProjectReference`
into the maxio plugin's `sdk/dotnet` folder; re-point it if the plugin is installed elsewhere.
