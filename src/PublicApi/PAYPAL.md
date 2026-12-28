# PayPal payments in PublicApi

Settings (section `PayPal`): `ClientId`, `ClientSecret`, `Environment` (`Sandbox`), `Currency`, optional `BaseUrl`
(used for every PayPal call, token request included). Load them with user-secrets:

    dotnet user-secrets set "PayPal:ClientId" "<value>" --project src/PublicApi   # likewise ClientSecret, Environment, Currency

The host refuses to start when a credential/currency is missing. The SDK is referenced from the paypal-server-sdk plugin
checkout (a machine-local `ProjectReference` in `PublicApi.csproj`; re-point it where the plugin lives).

Run (this machine): `DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi` (needs the DB: LocalDB, or
`UseOnlyInMemoryDatabase=true`). Get a JWT from `POST /api/authenticate` (`demouser@microsoft.com` / `admin@microsoft.com`,
password `Pass@word1`).

| Endpoint | Who | Notes |
| --- | --- | --- |
| `POST /api/orders` `{"items":[{"catalogItemId":1,"quantity":2}]}` | shopper | returns `orderId`, status AwaitingPayment |
| `POST /api/orders/{id}/pay` `{"card":{...}}` or `{"paymentMethodId":"..."}` | owner | authorizes (hold) the total |
| `POST /api/orders/{id}/fulfil` | admin | captures; payment shows captured amount, `payPalFee`, `netAmount` |
| `POST /api/orders/{id}/cancel` | admin | voids the hold (before fulfilment) |
| `POST /api/orders/{id}/refunds` `{"amount":5.00,"idempotencyKey":"k1"}` | owner | full/partial; key in body or `Idempotency-Key` header; returns `refundId` |
| `GET /api/my-orders` | shopper | orders + payment state |
| `GET /api/reconciliation?from=..&to=..` | admin | PayPal transactions vs eShop, all pages, 31-day windows |
| `POST/GET/DELETE /api/payment-methods[/{id}]` | shopper | vaulted cards; returns `paymentMethodId`, brand, last4 |

Card body: `{"name":"..","number":"4111111111111111","expiry":"2030-12","securityCode":"123","billingAddress":{"addressLine1":"..","city":"..","state":"..","postalCode":"..","countryCode":"US"}}`.
