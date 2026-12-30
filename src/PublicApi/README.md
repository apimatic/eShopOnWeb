# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads plans and subscriptions from Maxio Advanced Billing. The plan list includes
active products in the configured family that support signup without card or address
collection. Signup uses invoice collection (`remittance` on Relationship Invoicing sites
and `invoice` on legacy sites). Responses use integer cents and Maxio's billing currency.

### Configure the sandbox

Load the supplied Maxio credentials into PublicApi's .NET user-secrets from the repository root.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

`MAXIO_ENVIRONMENT` selects the spec's US or EU host and defaults to US. If configured,
`Maxio:BaseUrl` supplies the complete base address. Include the trailing slash when the
override has a path prefix. Outside Development, billing endpoints require a deployment-specific
`Authentication:JwtSigningKey` of at least 32 bytes. Use the same signing key on Web if it
issues tokens for PublicApi.

### Verify the flow

1. Run `dotnet dev-certs https --check --trust`. Set
   `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`.
1. Run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger`
   on the PublicApi HTTPS address in the assigned port block.
1. Call `POST /api/authenticate` with the seeded shopper `demouser@microsoft.com` and
   password `Pass@word1`. Authorize in Swagger with `Bearer <token>` from the response.
1. Call `GET /api/subscription-plans`. Use a returned handle in `POST /api/subscriptions`,
   for example `{"planHandle":"eshop-pro"}`. The initial request returns HTTP 201 with the
   subscribed plan, price, state, and next billing date. Repeat the request and verify
   that HTTP 200 returns the same subscription ID.
1. Call `GET /api/my-subscriptions` and verify that the subscription appears once.

### Signup recovery

Each Identity user can enroll once per plan handle in the configured family. A deterministic
Maxio reference ties the customer to the Identity user ID. PublicApi uses the same approach
for each signup and records a reservation in the existing Identity database before creating
the subscription. All production instances must share this database. In-memory restarts
recreate the demo user IDs and reservations, which starts a fresh demo account.

When Maxio's create response is lost, a retry reconciles by reference. A signup that is
still awaiting confirmation returns HTTP 409. If investigation confirms that Maxio did
not create a subscription, an operator can remove the reservation identified by
`SiteId` and `Reference` in the app's warning log to permit another attempt.

