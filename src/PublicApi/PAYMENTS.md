# PayPal payments and saved cards (PublicApi)

All endpoints are JWT-authenticated (`POST /api/authenticate` first). `fulfil`, `cancel` and `reconciliation` need the `Administrators` role (`admin@microsoft.com`); the rest act only on the caller's own data (`demouser@microsoft.com`). Password for both seeded users is the app's default demo password.

## Configuration (`PayPal:` section; the host refuses to start if invalid)

| Key | Source |
| --- | --- |
| `PayPal:ClientId` | user-secrets (from `PAYPAL_CLIENT_ID`) |
| `PayPal:ClientSecret` | user-secrets (from `PAYPAL_CLIENT_SECRET`) |
| `PayPal:Environment` | user-secrets (from `PAYPAL_ENVIRONMENT`) — only `sandbox` exists in the SDK |
| `PayPal:Currency` | user-secrets (from `PAYPAL_CURRENCY`) |
| `PayPal:BaseUrl` | optional; when set it is the API base for every call incl. the token request |

```
dotnet user-secrets set PayPal:ClientId     "$PAYPAL_CLIENT_ID"     --project src/PublicApi
dotnet user-secrets set PayPal:ClientSecret "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set PayPal:Environment  "$PAYPAL_ENVIRONMENT"   --project src/PublicApi
dotnet user-secrets set PayPal:Currency     "$PAYPAL_CURRENCY"      --project src/PublicApi
```

As a fallback (lowest precedence) the `PAYPAL_*` environment variables are mapped onto the same keys. The PayPal SDK is referenced as a project from the `paypal-server-sdk` plugin checkout (path in `Infrastructure.csproj`; machine-local).

## Run

```
export DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true
export ASPNETCORE_URLS="https://localhost:<port>;http://localhost:<port+1>"
dotnet run --project src/PublicApi --no-launch-profile
```

(`UseOnlyInMemoryDatabase=false` uses SQL Server; apply the `PayPalPayments` EF migration — it runs at startup.)

## Endpoints

| Route | Who | Notes |
| --- | --- | --- |
| `POST /api/orders` `{items:[{catalogItemId,quantity}], shipTo?}` | shopper | returns `orderId`; prices from catalog; starts `AwaitingPayment` |
| `POST /api/orders/{id}/pay` `{card:{name,number,expiry:"YYYY-MM",securityCode}}` or `{paymentMethodId}` | shopper | authorizes (hold) the total; repeats are idempotent |
| `POST /api/orders/{id}/fulfil` | admin | captures; payment shows captured amount, `payPalFee`, `netAmount`; renews a stale hold |
| `POST /api/orders/{id}/cancel` | admin | voids the hold (before fulfilment) |
| `POST /api/orders/{id}/refunds` `{amount?, idempotencyKey}` | shopper | omit `amount` for the remaining balance; returns `refundId` |
| `GET /api/my-orders` | shopper | orders + payment state |
| `GET /api/reconciliation?from=&to=` | admin | all pages / 30-day windows; `matched`, `payPalOnly`, `eShopOnly`, `complete`, `warnings` |
| `POST /api/payment-methods` `{card:{...}, idempotencyKey?}` | shopper | returns `paymentMethodId` + safe description |
| `GET /api/payment-methods` | shopper | |
| `DELETE /api/payment-methods/{paymentMethodId}` | shopper | |

Card numbers/CVV are passed through to PayPal only: never stored, never logged (SDK body logging is off).
