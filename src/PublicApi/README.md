# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The PublicApi calls Maxio Advanced Billing through its C# SDK. Settings are read from the `Maxio:` section
(`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment`, optional `Maxio:BaseUrl`); the host refuses to start
when one is missing. Keep the values out of the repository, e.g.
`dotnet user-secrets set "Maxio:ApiKey" "<value>"` from `src/PublicApi`.
