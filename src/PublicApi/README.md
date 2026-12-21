# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

`DebtEndpoints/` adds a debt manager for signed-in shoppers. The shopper comes from the JWT's name claim,
and Spinwheel is called through the C# SDK that ships with the `spinwheel-api` plugin. The
`ProjectReference` in `PublicApi.csproj` points at that plugin's install directory. It only builds where
the plugin is installed at that path, so re-point it on other machines and CI.

| Route | What it does |
| --- | --- |
| `PUT /api/debts/link` `{ "userId": "…" }` | Links the shopper to their existing Spinwheel user, once. |
| `GET /api/debts` | Lists every debt: `debtId`, `type`, `balance`, `canBePaid`, `missing`. |
| `PUT /api/debts/{debtId}/details` | Saves `accountNumber`, `billingAddress` (`line1`, `line2`, `city`, `state`, `zip`) or `cardExpiry` (`MM/YYYY`). |
| `POST /api/debts/payable` `{ "debts": [ { "debtId": "…", … } ] }` | Saves each debt's details (up to 25), then reports `saved`, `reason` and `canBePaid` per debt. |
| `POST /api/debts/refresh` | Refreshes balances (waits up to 60 s), then answers like `GET /api/debts`. |

A request the app cannot carry out answers with a 4xx status and `{ "statusCode": …, "reason": "…" }`.

### Settings

Settings are read from the `Spinwheel:` configuration section:

| Key | Required | Meaning |
| --- | --- | --- |
| `Spinwheel:ApiKey` | yes | Spinwheel secret key. The app refuses to start without it. |
| `Spinwheel:BaseUrl` | no | Used verbatim in place of the sandbox API address. |
| `Spinwheel:SecureBaseUrl` | no | Used verbatim in place of the sandbox secure API address. |

Never put the key in a file in this repository. For local development, load it into user-secrets from
the `SPINWHEEL_API_KEY` environment variable:

```bash
cd src/PublicApi
dotnet user-secrets set "Spinwheel:ApiKey" "$SPINWHEEL_API_KEY"
```

Other environments set `Spinwheel__ApiKey` through their own configuration source. The key is read on
every request, so a rotated key takes effect without a restart.

The shopper-to-Spinwheel link is stored in the `SpinwheelLinks` table (migration `AddSpinwheelLink`).

`tests/PublicApiIntegrationTests/DebtEndpoints` runs against the Spinwheel sandbox. When no key is
configured, those tests report inconclusive.
