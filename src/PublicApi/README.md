# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscriptions use Maxio Advanced Billing as the system of record. The catalog, basket, and order flows are unchanged. The integration uses the supplied `maxio-spec/maxio/openapi.yaml` and its component schemas. This signup flow does not collect payment or address details. It creates **remittance** subscriptions (Maxio invoices the shopper rather than charging a card), on sites using the current Relationship Invoicing architecture.

### Verify against the sandbox

1. From the repository root, load the sandbox configuration into local user-secrets if it isn't already there. These Git Bash commands use environment variables, not literal secrets:

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   The default address is `https://{Subdomain}.chargify.com`. Set `Maxio:BaseUrl` only to override that address; any path prefix is retained. Use HTTPS, except for local loopback test doubles. In Development the API only uses a Maxio site whose `GET /site.json` reports `test: true`.
2. Check the HTTPS certificate and launch only PublicApi. The `PublicApi` launch profile uses Development and the assigned ports in this checkout:

   ```bash
   dotnet dev-certs https --check --trust
   DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS URL printed by PublicApi. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}` (the seeded demo account). Copy `token` into **Authorize** as `Bearer <token>`. Re-authenticate if you have a token issued before the subscription integration; the new token carries the immutable account ID.
4. Call `GET /api/subscription-plans`. On the supplied sandbox, Basic is 2,900 USD cents/month and Pro is 29,900 USD cents/month. Use a returned `handle` with `canSubscribeWithoutPaymentDetails: true`.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` on first enrollment, with the plan, recurring product price, currency, `state`, and `nextBillingDate` (Maxio's `next_assessment_at`). Repeat the same POST: expect `200` and the same subscription ID. A different plan is a separate signup, not an automatic upgrade or replacement.
6. Call `GET /api/my-subscriptions`. Expect the new record. A different shopper's token will not list it. Stop the API with Ctrl+C.

Automated API tests use a Maxio HTTP stub and do not require sandbox credentials:

```bash
dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointTests
```

### Deployment and retry behavior

- Use persistent SQL Server Identity storage in a deployment. The Identity migration adds only a signup reservation table; Maxio owns the customer, subscription, state, price, and renewal dates. The in-memory mode loses reservations and Identity users on restart; a reseeded demo login is a new account, while its previous sandbox subscriptions remain in Maxio.
- Supply a private random `Authentication:JwtSigningKey` (at least 32 bytes) before enabling billing outside Development. Do not expose the reference app's seeded demo accounts in a real deployment. Use your deployment's secret provider for the signing key and `Maxio:ApiKey`.
- Signup is idempotent per site, account, family, and plan. A replay returns the existing enrollment even if its Maxio state changes. For a timeout or an unconfirmed write, retry the **same** plan or check `my-subscriptions`. The API checks Maxio by reference and never resends an uncertain signup. If reconciliation continues to return `503`, an operator must verify the outcome in Maxio before clearing the matching reservation; a missing lookup result alone is not sufficient. There is no automatic re-enrollment after cancellation.

