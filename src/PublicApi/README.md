# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Settings (section `PayPal:`): `ClientId`, `ClientSecret`, `Environment` (sandbox), `Currency`, optional `BaseUrl`
(used verbatim for every PayPal call, the token request included). Load them into user-secrets from the
`PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY` variables:

```
dotnet user-secrets set "PayPal:ClientId" "$PAYPAL_CLIENT_ID" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set "PayPal:Environment" "$PAYPAL_ENVIRONMENT" --project src/PublicApi
dotnet user-secrets set "PayPal:Currency" "$PAYPAL_CURRENCY" --project src/PublicApi
```

The host refuses to start if any of them is missing. Endpoints: `POST /api/orders`, `POST /api/orders/{id}/pay`,
`/fulfil` (admin), `/cancel` (admin), `/refunds`, `GET /api/my-orders`, `GET /api/reconciliation?from=&to=` (admin),
`POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`. The project references the PayPal Server SDK
source shipped with the paypal-server-sdk plugin (see the `ProjectReference` in `PublicApi.csproj`; re-point it on another machine).
