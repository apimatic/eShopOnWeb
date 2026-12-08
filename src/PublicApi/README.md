# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints call Maxio Advanced Billing through the Maxio .NET SDK. Settings come from the `Maxio:` configuration
section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US` or `EU`) and the optional `Maxio:BaseUrl`
(used verbatim as the API base address when set). The host refuses to start when they are missing. Keep the values in
user-secrets or environment variables (`Maxio__ApiKey` ...), never in a file in this repository:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi

Endpoints: `GET /api/plans`, `POST /api/subscriptions`, `GET /api/subscriptions/{id}`, `POST /api/subscriptions/{id}/pause|resume|cancel|restart|switch`,
`GET /api/subscriptions/{id}/usage?date=YYYY-MM-DD`, and for administrators `POST /api/admin/plans`,
`POST /api/admin/plans/{planId}/currency-prices`, `PUT /api/admin/subscriptions/{id}/next-billing-date`.
The shopper is identified by the JWT name claim (the Maxio customer reference). The tests in
`tests/PublicApiIntegrationTests/BillingEndpoints` run against the Maxio sandbox named by those settings.
