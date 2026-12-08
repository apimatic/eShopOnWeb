# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Settings come from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US`/`EU`) and the optional `Maxio:BaseUrl` (used verbatim when set). The host refuses to start without a key and subdomain.
For development load them into user-secrets from your environment (never commit values):

    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
    dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"

The project references the Maxio SDK from the maxio plugin install path, so it builds only where that plugin is installed.
The claim table `MaxioWriteClaims` needs the `AddMaxioWriteClaims` EF migration on SQL Server.
