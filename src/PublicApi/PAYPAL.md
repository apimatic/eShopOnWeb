# PayPal payments in PublicApi

Configuration (`PayPal:` section; the host refuses to start when it is missing or invalid):

| Key | Source |
| --- | --- |
| `PayPal:ClientId`, `PayPal:ClientSecret` | user-secrets (or `PayPal__ClientId` / `PAYPAL_CLIENT_ID` ...) - never in files |
| `PayPal:Environment` | `sandbox` (the only environment the SDK declares) |
| `PayPal:Currency` | 3-letter code, e.g. `USD` |
| `PayPal:BaseUrl` | optional; used verbatim as API base for every call, token request included |

```
dotnet user-secrets set "PayPal:ClientId" "<value>" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "<value>" --project src/PublicApi
```

The `PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY` environment variables are also read (lowest priority).
Run with `DOTNET_ROLL_FORWARD=Major` when only the .NET 10 runtime is present. Apply the `AddPayPalPayments` migration to SQL Server, or run with `UseOnlyInMemoryDatabase=true`.
