# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints (`/api/plans`, `/api/subscriptions/...`, `/api/admin/plans...`, `/api/admin/subscriptions/...`) call Maxio
through the Maxio Advanced Billing C# SDK. Settings come from the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:Environment` (`us`, `eu`, `sandbox`, `test` or `production`) and the optional `Maxio:BaseUrl`, used verbatim as the API
base address when set. The host refuses to start when a required value is missing. Keep the values in user-secrets
(`dotnet user-secrets set "Maxio:ApiKey" ...`), never in a file in this repository.

The SDK project is referenced from the maxio plugin's install directory, so the reference must be re-pointed on another machine.
