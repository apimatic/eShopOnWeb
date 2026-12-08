# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions/...` (signed-in shoppers) and `/api/admin/...` (Administrators).
Maxio Advanced Billing is the system of record and is called through the Maxio C# SDK.

Settings are read from the `Maxio:` section (the host refuses to start when one is missing): `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:Environment` (`US` or `EU`) and the optional `Maxio:BaseUrl`, which when set is used verbatim as the API base address.
Keep the values out of the repository, e.g. with user-secrets:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi

The SDK is referenced by a local `ProjectReference` into the Maxio plugin's `sdk/dotnet` folder, so the build needs the plugin at that path.
