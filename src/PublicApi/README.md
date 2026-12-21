# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

`DebtEndpoints/` adds a debt manager for shoppers, backed by [Spinwheel](https://docs.spinwheel.io)'s REST API
(called over plain HTTP from `Spinwheel/SpinwheelClient.cs`, no SDK). Every endpoint needs a shopper JWT
(from `api/authenticate`); the shopper is the JWT's name claim, the same identity baskets and orders use.

| Route | What it does |
| --- | --- |
| `PUT /api/debts/link` `{ "userId": "<spinwheel user id>" }` | Links the shopper to their (already connected) Spinwheel user. Repeating the same link succeeds; a different user, or a user another shopper linked, is `409`; an unknown user is `404`. |
| `GET /api/debts` | `{ "debts": [ { debtId, type, balance, canBePaid, missing } ] }` for every liability Spinwheel holds. `type` is `creditCard`, `studentLoan`, `autoLoan`, `homeLoan`, `personalLoan` or `other`; `balance` is in dollars; `canBePaid` is Spinwheel's bill-payment capability; `missing` lists `accountNumber` / `billingAddress` / `cardExpiry` that Spinwheel still needs. |
| `PUT /api/debts/{debtId}/details` `{ accountNumber?, billingAddress?: { line1, line2, city, state, zip }, cardExpiry?: "MM/YYYY" }` | Saves account details with Spinwheel and answers `{ "debt": {...} }`. `404` when Spinwheel does not know the debt. |
| `POST /api/debts/payable` `{ "debts": [ { debtId, ...details } ] }` (or a bare array) | Saves each debt's details independently, then re-reads Spinwheel. Answers `200` with `{ "debts": [ { debtId, saved, reason?, canBePaid } ] }`; one debt's rejection never stops the others. |
| `POST /api/debts/refresh` | Requests real-time balances for every debt that supports them, waits up to 60 s and answers like `GET /api/debts`. `409` when nothing supports a refresh, or when the refresh is still running — the next call picks up that same refresh instead of starting another. |

Which details Spinwheel accepts depends on the debt: credit cards take `accountNumber` and `cardExpiry`
(saved on Spinwheel's *secure* host), student loans take `accountNumber` and `billingAddress`, and all other
debts take `accountNumber` only. Anything else is answered `400` with a reason.

Failures are always a 4xx JSON body `{ "statusCode": ..., "reason": "..." }`: `400` bad input, `404` unknown
user/debt, `409` not linked yet / conflicting link / refresh state, `422` Spinwheel rejected the details,
`429` Spinwheel rate limit, `424` Spinwheel could not be reached or refused the call.

### Settings

Read from the `Spinwheel` configuration section:

| Key | Required | Meaning |
| --- | --- | --- |
| `Spinwheel:ApiKey` | yes | Spinwheel secret key. Keep it in user-secrets or the environment, never in a file in the repo. |
| `Spinwheel:BaseUrl` | no | Used verbatim instead of the sandbox standard host (`https://sandbox-api.spinwheel.io`). |
| `Spinwheel:SecureBaseUrl` | no | Used verbatim instead of the sandbox secure host (`https://secure-sandbox-api.spinwheel.io`). |

For local development, load the sandbox key from the `SPINWHEEL_API_KEY` environment variable into user-secrets:

```bash
dotnet user-secrets set "Spinwheel:ApiKey" "$SPINWHEEL_API_KEY" --project src/PublicApi/PublicApi.csproj
```

Settings are re-read on every Spinwheel call, so a rotated key takes effect without a restart.
Shopper-to-Spinwheel links are stored in the catalog database (`SpinwheelUserLinks`, migration `AddSpinwheelUserLinks`).

### Tests

`tests/PublicApiIntegrationTests/DebtEndpoints` runs against the real Spinwheel sandbox using the user-secrets key.
Tests that need a linked user read an existing sandbox Spinwheel user ID from `SPINWHEEL_TEST_USER_ID`
and are reported inconclusive without it.
