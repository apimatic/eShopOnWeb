# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call the Mindbody Public API through the Mindbody .NET SDK. They read these settings
from the `Mindbody:` configuration section (the host refuses to start when one of the first four is missing):

`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and optionally `Mindbody:BaseUrl`
(used verbatim as the API's base address instead of the public one).

Load the sandbox credentials into user-secrets, for example:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```
