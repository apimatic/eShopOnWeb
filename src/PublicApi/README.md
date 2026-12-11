# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (body `{ "planHandle": "..." }`, optional), `GET /api/my-subscriptions`.

Settings are read from the `Maxio:` configuration section — `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as the API base address), optional `Maxio:DefaultPlanHandle` and `Maxio:PaymentCollectionMethod` (default `remittance`). Load them with `dotnet user-secrets` (or `Maxio__ApiKey`-style environment variables); never commit values. The host refuses to start when a required value is missing.

The Maxio SDK is referenced as a local project (`marketplace/plugins/maxio/sdk/dotnet`), so the build only works where that plugin is installed at that relative path; re-point the `ProjectReference` otherwise.
