# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

`DebtEndpoints/` adds a debt manager on top of [Spinwheel](https://spinwheel.io), called through the Spinwheel API C# SDK that ships with the `spinwheel-api` Claude Code plugin (`Spinwheel/` holds the integration). Every route needs a shopper JWT, and the shopper is the token's user name.

| Route | What it does |
| --- | --- |
| `PUT /api/debts/link` `{ "userId" }` | Links the shopper to their existing Spinwheel user. Spinwheel must know the user. One shopper per Spinwheel user. |
| `GET /api/debts` | Lists the linked user's debts: `debtId`, `type`, `balance`, `canBePaid`, `missing`. |
| `PUT /api/debts/{debtId}/details` | Saves `accountNumber`, `billingAddress` (`line1`, `line2`, `city`, `state`, `zip`) and/or `cardExpiry` (`MM/YYYY`). Answers 404 when Spinwheel does not know the debt. |
| `POST /api/debts/payable` `{ "debts": [ { "debtId", ...details } ] }` | Saves each debt's details on its own, then reports `saved`, `reason` and `canBePaid` for every debt sent. |
| `POST /api/debts/refresh` | Refreshes balances where Spinwheel supports it (credit cards with real-time balance) and answers the debts. Answers 409 when there is nothing to refresh, or when the refresh is still running after 60 s; the next request picks that refresh up. |

When a request cannot be carried out, the answer is a 4xx with `{ "statusCode", "message" }`. A Spinwheel outage or refused credentials answer 424.

### Settings

The settings live in the `Spinwheel` configuration section:

* `Spinwheel:ApiKey` (required): the API will not start without it. For local development, load the sandbox key into user-secrets from your environment: `dotnet user-secrets set "Spinwheel:ApiKey" "$SPINWHEEL_API_KEY" --project src/PublicApi`. Never put the key in a file in this repository.
* `Spinwheel:BaseUrl` and `Spinwheel:SecureBaseUrl` (optional): when set, they replace the standard and secure sandbox hosts, verbatim.

### Building

`PublicApi.csproj` references the SDK project where the plugin is installed on this machine (`..\..\..\marketplace\plugins\spinwheel-api\sdk\dotnet\...`). On another machine or a CI runner, install the plugin and re-point that `ProjectReference` at its copy.

### Database

The links live in the catalog database (table `SpinwheelLinks`, migration `AddSpinwheelLink`). The migration is applied at startup when SQL Server is used.
