# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Payments (PayPal) and saved cards

PublicApi takes real payments through PayPal (Orders v2 / Payments v2 / Vault v3 / Transaction Search v1) using the
PayPal Server SDK that ships, as source, inside the `paypal-server-sdk` plugin. `src/Infrastructure` references that
project via the `PayPalServerSdkProject` MSBuild property, which defaults to the plugin's location beside this
repository. Override it when the plugin is installed elsewhere:
`dotnet build -p:PayPalServerSdkProject=<path>/PayPalServerSdk.csproj`.

### Configuration (`PayPal:` section — no values live in the repository)

| Key | Source | Notes |
| --- | --- | --- |
| `PayPal:ClientId` | `PAYPAL_CLIENT_ID` / user-secrets | required |
| `PayPal:ClientSecret` | `PAYPAL_CLIENT_SECRET` / user-secrets | required |
| `PayPal:Environment` | `PAYPAL_ENVIRONMENT` / user-secrets | `sandbox`; any other value requires `PayPal:BaseUrl` |
| `PayPal:Currency` | `PAYPAL_CURRENCY` / user-secrets | ISO-4217, e.g. `USD` |
| `PayPal:BaseUrl` | optional | when set, used verbatim as the base address of **every** PayPal call, the OAuth token request included |
| `PayPal:AttemptTimeoutSeconds` | optional | per-attempt timeout (default 30) |
| `PayPal:ReadBudgetSeconds` | optional | budget for a whole read incl. retries (default 45) |

PublicApi refuses to start when a required key is missing or blank. Secrets are read once, when the PayPal client is
first resolved; rotating them needs a restart.

```bash
cd src/PublicApi
dotnet user-secrets set "PayPal:ClientId" "$PAYPAL_CLIENT_ID"
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET"
dotnet user-secrets set "PayPal:Environment" "$PAYPAL_ENVIRONMENT"
dotnet user-secrets set "PayPal:Currency" "$PAYPAL_CURRENCY"
```

### Endpoints (JWT from `POST /api/authenticate`)

| Route | Who | What |
| --- | --- | --- |
| `POST /api/orders` | shopper | place an order: `{"items":[{"catalogItemId":1,"quantity":2}],"shippingAddress":{...}?}` → `orderId` |
| `POST /api/orders/{orderId}/pay` | owner | authorize (hold) the total: `{"card":{"number","expiry":"YYYY-MM","securityCode","name","billingAddress"?}}` **or** `{"paymentMethodId":1}` |
| `POST /api/orders/{orderId}/fulfil` | Administrators | capture the hold (renews a stale hold first); shows captured amount, PayPal fee, net |
| `POST /api/orders/{orderId}/cancel` | Administrators | void the hold before fulfilment |
| `POST /api/orders/{orderId}/refunds` | owner | `{"amount":5.00}` (omit for the remaining balance) + `Idempotency-Key` header (or `idempotencyKey` field) → `refundId` |
| `GET /api/my-orders` | shopper | the caller's orders and payment state |
| `POST /api/payment-methods` | shopper | save a card (`{"card":{...}}`; optional `Idempotency-Key`) → `paymentMethodId` |
| `GET /api/payment-methods` | shopper | the caller's saved cards (brand, last digits, expiry only) |
| `DELETE /api/payment-methods/{id}` | owner | remove a saved card (204; 202 if PayPal's copy is still being deleted) |
| `GET /api/reconciliation?from=&to=` | Administrators | PayPal's transactions for the range lined up against eShop captures/refunds |

Errors are JSON `{statusCode, code, message, paypalDebugId, paypalIssue}`: 400 invalid input, 402 card declined,
404 not found / not yours, 409 wrong state or already in progress (incl. `AuthorizationNotRenewable`), 422 PayPal
refused the request or a refund exceeds the refundable balance, 502 PayPal refused our credentials, 503 PayPal
unavailable or `OutcomeUnknown` (repeat the same request; nothing is done twice).

Money-moving operations are guarded by durable claims (`OperationClaims` table, primary key = operation) taken
before PayPal is called, and every PayPal write carries a deterministic `PayPal-Request-Id`, so double-clicks and
retries never authorize, capture or refund twice. Card numbers are never stored or logged; only PayPal's vault token,
brand, last digits and expiry are kept.
