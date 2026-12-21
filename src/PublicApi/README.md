# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

Endpoints under `/api/debts` (JWT required): `PUT link`, `GET /`, `PUT {debtId}/details`, `POST payable`, `POST refresh`.

Settings come from the `Spinwheel:` configuration section: `Spinwheel:ApiKey` (required), and the optional overrides
`Spinwheel:BaseUrl` / `Spinwheel:SecureBaseUrl`. Keep the key out of the repo, e.g.
`dotnet user-secrets set "Spinwheel:ApiKey" "<key>" --project src/PublicApi` or the `Spinwheel__ApiKey` environment variable.
