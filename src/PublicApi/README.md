# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call the Mindbody Public API through the C# SDK from the `mindbody` plugin
(referenced as a local project, so the plugin must be installed at the path in `PublicApi.csproj`).

Settings live in the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional
`BaseUrl` (used verbatim as the API base address when set). The host refuses to start without the first four.
Load the sandbox credentials from the `MINDBODY_*` environment variables into user-secrets with
`./load-mindbody-secrets.ps1`; never put the values in a tracked file.
