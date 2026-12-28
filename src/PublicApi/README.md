# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscriptions

Recurring billing (Maxio Advanced Billing is the system of record) is exposed under `/api/subscription-plans`, `/api/subscriptions`, `/api/my-subscriptions`, `/api/subscriptions/{id}/switch` and `/api/subscriptions/{id}/cancel` (JWT required).

Configuration (section `Maxio`; the host refuses to start if a required key is missing):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` (used verbatim when set).
Set them with `dotnet user-secrets` (from `src/PublicApi`) or `Maxio__*` environment variables; never in tracked files.
The Maxio SDK is referenced by path from the maxio plugin install, so the project builds only where that plugin exists at that path.
