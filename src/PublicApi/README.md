# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints (`/api/plans`, `/api/subscriptions/...`, `/api/admin/plans/...`, `/api/admin/subscriptions/...`) call Maxio
through the Maxio C# SDK. Configure them in the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment`
(`US` or `EU`) and the optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The app refuses to start
when the first three are missing. For local development load them into user-secrets, for example
`dotnet user-secrets set "Maxio:ApiKey" "<value>"`; never put the values in a file in this repository.
