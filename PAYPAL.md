# PayPal payments & saved cards (PublicApi)

Additive capability on `src/PublicApi`: authorize at checkout, capture at fulfilment, void on cancel, refund on return,
saved cards, and a PayPal-vs-eShop reconciliation report. Built on the PayPal Server SDK (`pay-pal-server-sdk-plan.md`
records the contracts and decisions).

## Configuration (`PayPal:` section)
`PayPal:ClientId`, `PayPal:ClientSecret`, `PayPal:Environment` (`sandbox`), `PayPal:Currency`, optional `PayPal:BaseUrl`
(used verbatim for every PayPal call, token request included). Never put values in appsettings files:

    dotnet user-secrets set "PayPal:ClientId" "<value of PAYPAL_CLIENT_ID>" --project src/PublicApi
    dotnet user-secrets set "PayPal:ClientSecret" "<value of PAYPAL_CLIENT_SECRET>" --project src/PublicApi
    dotnet user-secrets set "PayPal:Environment" "sandbox" --project src/PublicApi
    dotnet user-secrets set "PayPal:Currency" "USD" --project src/PublicApi

(If a key is missing, `PAYPAL_CLIENT_ID/_CLIENT_SECRET/_ENVIRONMENT/_CURRENCY` are used.) The host refuses to start without credentials.

## Run
The SDK ships inside the paypal-server-sdk plugin and is referenced by a machine-local path in `PublicApi.csproj`
(override with `-p:PayPalSdkProject=<path>`).

    set DOTNET_ROLL_FORWARD=Major
    set UseOnlyInMemoryDatabase=true      (or use LocalDB + migration AddPayPalPayments)
    dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:18163"

## Endpoints
| Route | Who |
| --- | --- |
| `POST /api/orders` `{items:[{catalogItemId,quantity}], shipToAddress?}` → `orderId` | shopper |
| `POST /api/orders/{id}/pay` `{card:{number,expiry,securityCode,name}}` or `{paymentMethodId}` | owner |
| `POST /api/orders/{id}/fulfil` / `cancel` | Administrators |
| `POST /api/orders/{id}/refunds` `{idempotencyKey, amount?}` → `refundId` | owner |
| `GET /api/my-orders` | shopper |
| `GET /api/reconciliation?from=&to=` | Administrators |
| `POST/GET /api/payment-methods`, `DELETE /api/payment-methods/{id}` → `paymentMethodId` | shopper |

Seeded logins (password `Pass@word1`): `demouser@microsoft.com` (shopper), `admin@microsoft.com` (Administrators).
Get a token with `POST /api/authenticate {"username","password"}`.

## Verify by hand (sandbox card Visa 4111 1111 1111 1111, any future expiry/CVC)
1. Token for each user. 2. `POST /api/orders` as demouser → `orderId`.
3. `POST /api/orders/{id}/pay` with the card → `Authorized` + `authorizationId` (repeat the call: same authorization, no second hold).
4. `POST /api/orders/{id}/fulfil` as admin → `Captured`, with `capturedAmount`, `payPalFee`, `netAmount`.
5. `POST /api/orders/{id}/refunds` `{"idempotencyKey":"a","amount":5}` twice → same `refundId`; a different key refunds again; exceeding the captured amount → 422.
6. New order, pay, then `cancel` as admin → hold voided, order `Cancelled`.
7. `POST /api/payment-methods` → `paymentMethodId`; place a second order and pay with `{"paymentMethodId":"…"}`.
   `DELETE` it → gone from the list and unusable. The admin account sees none of the shopper's cards/orders.
8. `GET /api/reconciliation?from=…&to=…` as admin (PayPal's reporting lags up to ~3h; recent captures show as `eshop_only` with a note).
