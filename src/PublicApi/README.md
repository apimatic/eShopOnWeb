# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

A signed-in shopper (identified by the user name in their JWT) can see and prepare their debts, which live in
[Spinwheel](https://docs.spinwheel.io). The endpoints are in `DebtEndpoints/`; the HTTP client for Spinwheel's REST
API is in `Spinwheel/` (plain `HttpClient` from `IHttpClientFactory`, no SDK).

| Endpoint | What it does |
| --- | --- |
| `PUT /api/debts/link` `{ "userId" }` | Links the shopper to their Spinwheel user, once. Repeating the same `userId` succeeds; a different one, or a Spinwheel user already linked to another shopper, answers 409. Unknown Spinwheel user: 404. |
| `GET /api/debts` | Every debt Spinwheel holds for the linked user: `debtId`, `type` (`creditCard`, `studentLoan`, `autoLoan`, `homeLoan`, `personalLoan`, `other`), `balance` (dollars), `canBePaid`, `missing`. |
| `PUT /api/debts/{debtId}/details` | Saves any of `accountNumber`, `billingAddress` (`line1`, `line2`, `city`, `state`, `zip`) and `cardExpiry` (`MM/YYYY`). Unknown debt: 404. |
| `POST /api/debts/payable` `{ "debts": [ { "debtId", ...details } ] }` | Saves each debt's details, then reports for every debt sent whether it was `saved` (with a `reason` if not) and whether it `canBePaid`. |
| `POST /api/debts/refresh` | Requests real-time balances for every debt that supports it, waits up to 60 s and answers with the debts. 409 when there is nothing to refresh, or when the refresh is still running (the next request picks it up). |

How Spinwheel's data is used:

* `canBePaid` is `capabilities.payments.billPayment.availability == "SUPPORTED"`; `missing` comes from that
  capability's `fieldErrors` (and `ACCOUNT_NUMBER_VERIFICATION_FAILED` means the account number is needed).
* Spinwheel takes `accountNumber` and `cardExpiry` for credit cards (secure host), `accountNumber` and
  `billingAddress` for student loans, and `accountNumber` for other debts. Other combinations answer 400 with the reason.
* Balance refreshes are only offered for credit cards whose `realtimeBalance` capability is `SUPPORTED`. The running
  refresh's `extRequestId` is kept in the `SpinwheelLinks` table so a retry, or a later request, picks it up.

When a request cannot be carried out the answer is a 4xx with `{ "statusCode", "reason", "message" }`. Failures on
Spinwheel's side (unreachable, 5xx, credentials refused, endpoint not enabled for the key) answer `424 Failed Dependency`.

### Settings

| Key | Meaning |
| --- | --- |
| `Spinwheel:ApiKey` | Spinwheel API key. Required. Keep it in user-secrets, never in a file in the repository. |
| `Spinwheel:BaseUrl` | Optional. Replaces the sandbox host `https://sandbox-api.spinwheel.io`, used verbatim. |
| `Spinwheel:SecureBaseUrl` | Optional. Replaces the secure sandbox host `https://secure-sandbox-api.spinwheel.io`, used verbatim. |

Load the sandbox key from the `SPINWHEEL_API_KEY` environment variable into user-secrets:

```bash
dotnet user-secrets set "Spinwheel:ApiKey" "$SPINWHEEL_API_KEY" --project src/PublicApi
```

The sandbox tests in `tests/PublicApiIntegrationTests/DebtEndpoints` also need a connected sandbox user, set as
`Spinwheel:TestUserId` in the same user-secrets (or the `SPINWHEEL_TEST_USER_ID` environment variable).
