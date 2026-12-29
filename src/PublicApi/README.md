# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; `fulfil`, `cancel` and `reconciliation` need the Administrators role):
`POST /api/orders`, `POST /api/orders/{id}/pay`, `/fulfil`, `/cancel`, `/refunds`, `GET /api/my-orders`,
`GET /api/reconciliation?from=&to=`, `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`; nothing is hard-coded, the host refuses to start if a value is missing):
`ClientId`, `ClientSecret`, `Environment` (`sandbox`), `Currency`, and the optional `BaseUrl` (used verbatim for every PayPal call,
the token request included). Load secrets with user-secrets, e.g.
`dotnet user-secrets set "PayPal:ClientSecret" "<value>" --project src/PublicApi`. As a fallback the `PAYPAL_CLIENT_ID`,
`PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT` and `PAYPAL_CURRENCY` environment variables feed the same keys.
Card numbers are never stored or logged. PayPal is reached only through the PayPal Server SDK.
