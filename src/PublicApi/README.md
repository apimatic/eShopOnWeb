# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

`/api/plans`, `/api/subscriptions/**` and `/api/admin/{plans,subscriptions}/**` use Maxio Advanced Billing as the
system of record. Settings come from the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment`
(`US` or `EU`) and the optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The app refuses
to start when a required key is missing. For local work store them with `dotnet user-secrets` (project
`src/PublicApi`); never put values in a file in the repository. The integration tests call the real Maxio sandbox.
