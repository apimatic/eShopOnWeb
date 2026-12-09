# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Settings are read from the `Maxio:` section (`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` = `US`/`EU`, optional `Maxio:BaseUrl` used verbatim). Keep them in user-secrets or environment variables (`Maxio__ApiKey`, ...), never in a file. The app refuses to start when they are missing. The project references the Maxio SDK from the maxio plugin by local path.
