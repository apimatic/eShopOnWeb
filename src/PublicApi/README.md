# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

`DebtEndpoints/` adds a debt manager on top of [Spinwheel](https://spinwheel.io), called through the Spinwheel C# SDK
(`Debts/SpinwheelGateway.cs` is the only class that calls it). Every route needs a shopper JWT; the shopper is the
token's name claim, and every route works on the Spinwheel user that shopper linked.

| Route | What it does |
| --- | --- |
| `PUT /api/debts/link` `{ "userId": "..." }` | Links the shopper to their Spinwheel user (once; repeating the same link is a success). |
| `GET /api/debts` | Every debt: `debtId`, `type`, `balance` (dollars), `canBePaid`, `missing`. |
| `PUT /api/debts/{debtId}/details` | Saves `accountNumber`, `billingAddress` (`line1`, `line2`, `city`, `state`, `zip`) and/or `cardExpiry` (`MM/YYYY`). |
| `POST /api/debts/payable` `{ "debts": [ { "debtId": "...", ... } ] }` | Saves each debt's details, then answers `debtId`, `saved`, `reason`, `canBePaid` for every debt sent. |
| `POST /api/debts/refresh` | Requests fresh balances, waits up to 60 s, answers the debts; `409` when there is nothing to refresh or the refresh is still running (the next request picks it up). |

A request the app cannot carry out is answered with a 4xx and `{ "statusCode": ..., "reason": "..." }`
(`424` when Spinwheel itself is unavailable).

**Settings** — the `Spinwheel:` configuration section:

- `Spinwheel:ApiKey` (required; the host refuses to start without it). Keep it out of the repository; for local work
  load it into user-secrets: `dotnet user-secrets set "Spinwheel:ApiKey" "<key>" --project src/PublicApi`
  (from the `SPINWHEEL_API_KEY` environment variable). The key is read on every request, so a rotated key is picked
  up without a restart. The integration tests also accept it from `SPINWHEEL_API_KEY`.
- `Spinwheel:BaseUrl`, `Spinwheel:SecureBaseUrl` (optional) — used verbatim in place of the sandbox addresses
  `https://sandbox-api.spinwheel.io` and `https://secure-sandbox-api.spinwheel.io`.

**SDK reference** — `PublicApi.csproj` references the SDK project shipped with the `spinwheel-api` Claude Code plugin by a
relative path into the plugin's install directory, so it builds only where that plugin is installed at that path
(re-point the `ProjectReference` otherwise). The SDK needs a .NET 10+ SDK to compile.

The shopper ↔ Spinwheel user link is stored in the `SpinwheelLinks` table (migration `AddSpinwheelLinks`).
