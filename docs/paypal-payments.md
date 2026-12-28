# PayPal payments and saved cards (PublicApi)

All PayPal traffic goes through `PayPalServerSdk` (`src/PublicApi/Payments/PayPalGateway.cs`). Business rules live in
`PaymentService`; endpoints are in `OrderEndpoints/` and `PaymentMethodEndpoints/`.

## Configuration (`PayPal:` section)

| Key | Meaning |
| --- | --- |
| `PayPal:ClientId` / `PayPal:ClientSecret` | REST credentials of the merchant (required; the host refuses to start without them) |
| `PayPal:Environment` | `Sandbox`. The SDK ships only a sandbox environment: any other value requires `PayPal:BaseUrl` |
| `PayPal:Currency` | 3-letter ISO currency used for every order |
| `PayPal:BaseUrl` | optional; used verbatim as the API base for every call, token request included |

Load the credentials into user-secrets (never into the repository):

```
dotnet user-secrets set PayPal:ClientId     "$PAYPAL_CLIENT_ID"     --project src/PublicApi
dotnet user-secrets set PayPal:ClientSecret "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set PayPal:Environment  "$PAYPAL_ENVIRONMENT"   --project src/PublicApi
dotnet user-secrets set PayPal:Currency     "$PAYPAL_CURRENCY"      --project src/PublicApi
```

## Verifying by hand (bash + curl, PublicApi on https://localhost:59083)

1. `UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi`
2. Tokens: `POST /api/authenticate {"username":"demouser@microsoft.com","password":"Pass@word1"}` (shopper) and `admin@microsoft.com` (operator).
3. `POST /api/orders {"items":[{"catalogItemId":4,"quantity":2}]}` -> `orderId`.
4. `POST /api/orders/{id}/pay {"card":{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"A B","billingAddress":{"addressLine1":"1 Main St","city":"San Jose","state":"CA","postalCode":"95131","countryCode":"US"}}}` -> status `Authorized`.
5. `POST /api/orders/{id}/fulfil` (admin) -> `Captured`, with `payPalFee` and `netAmount`.
6. `POST /api/orders/{id}/refunds {"amount":10.00,"idempotencyKey":"r1"}` -> `refundId`; repeat -> same refund; another key -> second partial refund.
7. `POST /api/payment-methods {card...}` -> `paymentMethodId`; pay a new order with `{"paymentMethodId":"..."}`.
8. `POST /api/orders/{id}/cancel` (admin) on an authorized-only order releases the hold.
9. `GET /api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-29T00:00:00Z` (admin).
