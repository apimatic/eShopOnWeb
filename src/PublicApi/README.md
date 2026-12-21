# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Debt manager (Spinwheel)

`DebtEndpoints/` adds the shopper debt manager on top of Spinwheel, through the Spinwheel C# SDK that ships with the
`spinwheel-api` plugin (`Spinwheel/SpinwheelGateway.cs` is the only class that calls it). Every route needs a shopper
JWT; failures answer 4xx with `{ "statusCode", "reason" }`.

| Route | Feature |
| --- | --- |
| `PUT /api/debts/link` `{ userId }` | Link the signed-in shopper to their Spinwheel user (once) |
| `GET /api/debts` | Every debt: `debtId`, `type`, `balance`, `canBePaid`, `missing` |
| `PUT /api/debts/{debtId}/details` | Save `accountNumber`, `billingAddress` or `cardExpiry` (`MM/YYYY`) |
| `POST /api/debts/payable` `{ debts: [...] }` | Save details for several debts, then report `saved` / `reason` / `canBePaid` per debt |
| `POST /api/debts/refresh` | Refresh real-time balances (waits up to 60 s; a refresh still running is picked up by the next request) |

Settings (section `Spinwheel:`): `Spinwheel:ApiKey` (required, the app refuses to start without it),
`Spinwheel:BaseUrl` and `Spinwheel:SecureBaseUrl` (optional; when set they replace the sandbox and secure-sandbox
addresses verbatim). Keep the key out of the repository, e.g. load it into user-secrets from the environment:

```bash
dotnet user-secrets set "Spinwheel:ApiKey" "$SPINWHEEL_API_KEY" --project src/PublicApi/PublicApi.csproj
```

The live sandbox tests in `tests/PublicApiIntegrationTests/DebtEndpoints` also read `SpinwheelTest:UserId` (a sandbox
Spinwheel user id) from the same user-secrets; without it those tests are reported inconclusive.

The SDK is referenced as a project inside the plugin's install directory (`PublicApi.csproj`), so building needs the
plugin installed at that path; re-point the `ProjectReference` if it lives elsewhere.
