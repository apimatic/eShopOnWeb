# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio recurring subscriptions

The subscription API is separate from the one-time basket and checkout endpoints. It uses the Maxio Advanced Billing .NET SDK to read plans in the configured product family, create or recover a Maxio customer, create a subscription, and read the account's current subscription state from Maxio.

### Configuration

In a local PowerShell session, load the Maxio sandbox settings from the provided environment variables into user-secrets for this project:

```powershell
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "MAXIO_ENVIRONMENT" "$env:MAXIO_ENVIRONMENT" --project src/PublicApi/PublicApi.csproj
```

`Maxio:BaseUrl` is optional. If it is set, the SDK uses that address as its Production API base URL. If it is omitted, the configured subdomain supplies the URL. `MAXIO_ENVIRONMENT` selects the Maxio hosting region (`us` or `eu`); sandbox isolation comes from the sandbox site subdomain and API key.

The project references the SDK source included with the installed Maxio plugin. On another machine, install that plugin and update the SDK `ProjectReference` path in `PublicApi.csproj` to the local plugin installation.

### Local verification

1. Trust the local HTTPS certificate and run PublicApi with the in-memory stores:

   ```powershell
   dotnet dev-certs https --trust
   $env:DOTNET_ROLL_FORWARD = "Major"
   $env:UseOnlyInMemoryDatabase = "true"
   dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
   ```

2. Get a JWT by posting the seeded demo account's username and password to `POST https://localhost:58303/api/authenticate` with a JSON body containing `username` and `password`.

3. Send that token in an `Authorization: Bearer <token>` header. `GET https://localhost:58303/api/subscription-plans` returns plan handles, price in cents and decimal units, billing interval, and payment-method requirements.

4. Subscribe with `POST https://localhost:58303/api/subscriptions` and JSON such as:

   ```json
   {
     "planHandle": "<a handle returned by subscription-plans>",
     "firstName": "Demo",
     "lastName": "Shopper"
   }
   ```

   The API derives the Maxio customer reference and email from the authenticated Identity account. Repeating this request for the same user and plan returns the existing Maxio subscription or a provisioning response while a prior request is still being reconciled.

5. Call `GET https://localhost:58303/api/my-subscriptions` with the same token. The response includes the Maxio plan handle/name, current price and currency, subscription state, and next assessment date (falling back to the current-period end when Maxio omits the next assessment date).

6. Try a handle absent from the returned plan list. The API rejects it before creating a customer or subscription. Calls without a JWT are rejected by PublicApi's JWT authentication.

The in-memory database drops both the local user and user-to-Maxio mappings when PublicApi stops. The seeded demo user's Identity ID can change on the next run, so a later run may create a new sandbox customer and subscription. Within one run, repeated requests reuse the same provider references. A normal SQL-backed deployment persists the user's Identity ID and billing mappings using the included migration.

