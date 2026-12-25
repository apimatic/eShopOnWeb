# Subscription billing

The PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions`. Existing basket and order checkout are unchanged. Maxio is the system of record; the API retrieves the catalog and subscription status from Maxio, rather than copying billing state locally.

## Configuration

The `Maxio` configuration section has `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optional `BaseUrl`. With no `BaseUrl`, the API uses the US endpoint `https://{Subdomain}.chargify.com/`. For another region or a proxy, set `Maxio:BaseUrl` to the complete base URL including any path prefix. HTTPS is required except for loopback test servers; redirects are not followed. Never put the API key in a repository file. In a development environment, populate .NET user-secrets from the supplied environment variables, for example in PowerShell:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
# Only if needed, supply a complete override from your own environment:
# dotnet user-secrets set Maxio:BaseUrl $env:MAXIO_BASE_URL --project src/PublicApi
```

`MAXIO_ENVIRONMENT` identifies the supplied region; it is not a `Maxio` configuration key. For production, supply the four settings through a secure configuration provider. Set a unique `Jwt:Key` of at least 32 UTF-8 bytes in **both** Web and PublicApi using a secret provider; restart both hosts together to rotate it. Outside Development, both hosts refuse to start without it and the sample accounts are no longer automatically seeded. The existing Docker Compose profile takes the shared value from `JWT_KEY`; provide it securely before launching and provision real users. The old demo credentials and signing key are public: remove or disable any demo accounts already present in a real Identity database, and do not deploy Development settings. Provision real users and secure the rest of this reference application before production deployment. Tokens issued before this change do not include an immutable user ID and must be reacquired for the subscription endpoints.

## Verify with the sandbox

1. Ensure the provided credentials target a Maxio **test** site. The following creates real test-site customers, subscriptions and unpaid invoices. It does not capture a card. Verify that the HTTPS development certificate is trusted with `dotnet dev-certs https --check --trust`.
2. Start PublicApi in a PowerShell terminal, from the repository root:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   The launch profile uses its assigned HTTPS port; in this environment it is `$env:APP_PORT_BLOCK_BASE + 3`. In-memory Identity and catalog data disappear on restart and Web and PublicApi do not share in-memory data.
3. In a second PowerShell terminal, authenticate and browse plans. Adjust the URL if your profile uses a different assigned port:

   ```powershell
   $base = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   $login = Invoke-RestMethod -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body (@{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json)
   $headers = @{Authorization = "Bearer $($login.token)"}
   Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
   ```

4. Select a returned handle and subscribe; repeat the POST to verify it returns the same subscription, then list the account's subscriptions:

   ```powershell
   $body = @{productHandle='eshop-pro'; firstName='Demo'; lastName='Shopper'} | ConvertTo-Json
   Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
   ```

   Responses include the subscribed product's price in minor currency units, currency, state, interval, and payment collection method. The next billing date uses the current-period end only when the subscription is active or trialing and has no scheduled cancellation; otherwise it is null. A transient `pending` state can be refreshed through the account list. A productless subscription created outside this API has null product and price fields. The product price excludes metered components, taxes, discounts and other invoice adjustments. Currency comes from the subscription when supplied, otherwise the site currency.

## Billing and retry behavior

Paid subscriptions without a stored payment method cannot be automatically collected. The API explicitly creates subscriptions using Maxio's `remittance` collection on Relationship Invoicing sites, or `invoice` on legacy sites. This issues an amount due rather than collecting a card payment. Site invoice settings, due dates, emails, dunning and collections still apply. Unsupported product/site configurations return an error; they are not silently changed.

Customer and subscription references are deterministic, scoped to the Identity user ID and (for subscriptions) product handle. Maxio's uniqueness tokens and unique references prevent concurrent and retried creates from producing duplicate customers or subscriptions; on a conflict the API looks up and verifies the existing object. If a request's outcome is still uncertain, the API returns 503 and the caller can retry rather than treating it as a successful purchase. Maxio consumes uniqueness tokens even on validation failure and retains them for a site-configured period (one hour by default); a corrected retry during that window can remain unavailable until the token expires. Maxio is consulted on each read.

This flow creates at most one subscription for a given Identity user and product handle, including when that subscription is cancelled. A POST for an existing inactive subscription returns 409 and its state rather than implying a new enrollment. Resubscription, plan changes, cancellations, payment capture and metered usage are not implemented. Keep the Identity database durable: resetting it generates new IDs, so it can create new Maxio customers and subscriptions for apparently identical usernames. Database backup, account lifecycle, invoice settlement and operational reconciliation remain deployment responsibilities.

## Maxio references

- [Authentication](https://developers.maxio.com/http/getting-started/authentication)
- [Product family API](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/product-families.md)
- [Customers API](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/customers.md)
- [Subscriptions API](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/subscriptions.md)
- [Uniqueness token settings](https://docs.maxio.com/configuration/advanced-billing/settings/configure-uniqueness-token-settings)
- [Invoice generation](https://docs.maxio.com/billing/invoicing/overview/understand-how-invoices-are-generated)
