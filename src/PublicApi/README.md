# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions` and `/api/admin/...`. Settings are read from the `Maxio:` section
(`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` = `US`/`EU`, optional `Maxio:BaseUrl` used verbatim). Load them into user-secrets, e.g.
`dotnet user-secrets set "Maxio:ApiKey" <value>`; never commit values. The Maxio SDK is a local `ProjectReference` into the maxio plugin install.
