# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions` and `/api/admin/...`. Configure the `Maxio:` section
(`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment`, optional `Maxio:BaseUrl`) with `dotnet user-secrets` or
`Maxio__*` environment variables; the host refuses to start without a key and a subdomain. Never put the values in a file.
The project references the Maxio SDK that ships with the maxio plugin by a local path, so it builds only where that plugin is installed.
