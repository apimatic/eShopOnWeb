# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Configuration (section `PayPal:`; never commit values): `ClientId`, `ClientSecret`, `Environment` (sandbox), `Currency`, and the optional
`BaseUrl` (used verbatim for every PayPal call, token request included). Load them with `dotnet user-secrets set "PayPal:ClientId" ...`
or provide `PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY` (`PAYPAL_BASEURL`) as environment variables.
The host refuses to start when they are missing.

| Endpoint | Who | Purpose |
| --- | --- | --- |
| `POST /api/orders` | shopper | place an order (`items`, `shipTo`) -> `orderId` |
| `POST /api/orders/{id}/pay` | shopper | authorize the total with `card` or `paymentMethodId` |
| `POST /api/orders/{id}/fulfil` | admin | capture (renewing a stale authorization) |
| `POST /api/orders/{id}/cancel` | admin | void the authorization |
| `POST /api/orders/{id}/refunds` | shopper | refund (`amount?`, `idempotencyKey`) -> `refundId` |
| `GET /api/my-orders` | shopper | orders with payment state |
| `GET /api/reconciliation?from&to` | admin | PayPal transactions vs eShop orders |
| `POST/GET/DELETE /api/payment-methods` | shopper | saved cards (`paymentMethodId`) |
