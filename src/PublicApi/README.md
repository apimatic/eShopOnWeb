# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

`GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`) and `GET /api/my-subscriptions` (JWT).
Settings bind from the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`
(used verbatim as the API base address). Load them with `dotnet user-secrets` (or environment variables, e.g. `Maxio__ApiKey`);
the host refuses to start when a required one is missing. The Maxio SDK is referenced as a local `ProjectReference` into the maxio plugin.
