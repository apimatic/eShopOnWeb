# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Recurring subscriptions (Maxio Advanced Billing is the system of record). Endpoints (JWT):
`GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section; the host refuses to start if required values are missing):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim),
optional `Maxio:DefaultPlanHandle`, `Maxio:PaymentCollectionMethod` (default `remittance`), `Maxio:CallBudgetSeconds`.
Load secrets with `dotnet user-secrets set "Maxio:ApiKey" "<value>"` — never into a file in this repo.
The SDK is a local `ProjectReference` into the maxio plugin install directory; re-point it on another machine.
