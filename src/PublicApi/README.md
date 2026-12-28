# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

`GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel` (all JWT).
Settings: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`
(set via user-secrets or `Maxio__*` environment variables; the host refuses to start without them).
The SDK is referenced as a local project from the Maxio plugin install, so the plugin must be installed at the same relative path to build.
