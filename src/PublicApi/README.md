# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; `fulfil`, `cancel` and `reconciliation` need the Administrators role):
`POST /api/orders`, `POST /api/orders/{id}/pay`, `/fulfil`, `/cancel`, `/refunds`, `GET /api/my-orders`,
`GET /api/reconciliation?from&to`, `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`): `ClientId`, `ClientSecret`, `Environment` (`Sandbox`), `Currency`, optional `BaseUrl`
(used verbatim for every PayPal call, token request included). Load them with user-secrets, never into the repo:

    dotnet user-secrets set "PayPal:ClientId" "<from PAYPAL_CLIENT_ID>" --project src/PublicApi
    dotnet user-secrets set "PayPal:ClientSecret" "<from PAYPAL_CLIENT_SECRET>" --project src/PublicApi
    dotnet user-secrets set "PayPal:Environment" "<from PAYPAL_ENVIRONMENT>" --project src/PublicApi
    dotnet user-secrets set "PayPal:Currency" "<from PAYPAL_CURRENCY>" --project src/PublicApi

The host refuses to start when a credential is missing. The PayPal SDK is referenced from the paypal-server-sdk plugin
(a machine-local `ProjectReference`; re-point it if the plugin lives elsewhere). `global.json` rolls forward to the newest SDK.
