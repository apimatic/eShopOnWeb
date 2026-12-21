# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Endpoints (JWT required): `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`), `GET /api/my-subscriptions`.

Configuration (section `Maxio:`; set secrets with `dotnet user-secrets`, never in appsettings):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim),
`Maxio:DefaultPlanHandle`, `Maxio:PaymentCollectionMethod` (default `remittance`). The host refuses to start when a required key is blank.

The project references the Maxio .NET SDK source from the local plugin install path (machine-local `ProjectReference`).
