# Maxio Advanced Billing integration

## Scope and sequence

| Step | Work | Repository precedent |
| --- | --- | --- |
| 1 | Reference the plugin SDK, bind configuration, register the client and add JWT-protected PublicApi endpoints. | `src/PublicApi/Program.cs` and `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` |
| 2 | Discover plans with `ListProductsForProductFamily` and currency with `ReadSite`. | `src/PublicApi/CatalogTypeEndpoints/CatalogTypeListEndpoint.cs` |
| 3 | Resolve the authenticated shopper and use `ReadCustomerByReference` and `CreateCustomer`. Use `FindSubscription` and `CreateSubscription` for one enrollment per shopper and plan. | `src/Infrastructure/Identity/AppIdentityDbContext.cs` |
| 4 | Read bills and states from Maxio using `ReadCustomerByReference` and `ListCustomerSubscriptions`. Verify the normal path, concurrency and connection-loss recovery. | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

## Contract sheet

Generated signatures are verbatim. Each operation with inputs takes one request record as its first parameter, built with an object initializer using the record's own property names. An operation without inputs takes none.

Each SDK type uses the namespace from its own source path. In the table, `M` means `MaxioAdvancedBilling.Models`, `R` means `MaxioAdvancedBilling.Requests`, `E` means `MaxioAdvancedBilling.Errors`, `ReqOpt` means `MaxioAdvancedBilling.Core.RequestOptions` and `RawError` means `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. Operation parameters end with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Controller and operation | Request members used and body | Envelope and fields read | Errors and paging | Source in `sdk/dotnet` |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request, …)` | Required `ProductFamilyId: string` accepts `handle:` prefix, optional `Page: int` (1), `PerPage: int` (20, up to 200), `IncludeArchived: bool?`. | List of `M.ProductResponse` with required `Product (product): M.Product`. Read optional `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): M.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`. | A, `E.ListProductsForProductFamilyError.TryGetString` (404), raw fallback. Caller loops pages. | `map/operations/ProductFamilies.md`, named record and models |
| `Sites.ReadSite(ReqOpt? requestOptions = null, CancellationToken cancellationToken = default)` | No request record. | `M.SiteResponse` with required `Site (site): M.Site`. Read `Currency (currency): string?` and verify the sandbox with `Test (test): bool?`. | B, raw. No paging. | `map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `Customers.ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, …)` | Required `Reference: string`. | `M.CustomerResponse` with required `Customer (customer): M.Customer`. Read optional `Id (id): int?` and `Reference (reference): string?`. | B, raw. Expected absence is 404. No paging. | `map/operations/Customers.md`, named record and models |
| `Customers.CreateCustomer(R.Customers.CreateCustomerOperationRequest request, …)` | `Body: M.CreateCustomerRequest?` with required `Customer (customer): M.CreateCustomer`. Required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`. Optional `Reference (reference): string?` is supplied and must be unique. Address and tax fields are omitted. | `M.CustomerResponse`; same fields as lookup. | A, `E.CreateCustomerError.TryGetCustomerErrorResponseModel` with `M.CustomerErrorResponseModel` (422), raw fallback. No paging. | `map/operations/Customers.md`, `Api/Customers.cs`, named request and models |
| `Subscriptions.FindSubscription(R.Subscriptions.FindSubscriptionRequest request, …)` | Optional `Reference: string?` is supplied. | `M.SubscriptionResponse` optional `Subscription (subscription): M.Subscription?`. Read `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): M.Customer?`, `Product (product): M.Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `State (state): M.Enums.SubscriptionState?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`. | A, `E.FindSubscriptionError.TryGetNoContent` with `RawError` (404), raw fallback. No paging. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, named request and models |
| `Subscriptions.CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, …)` | `Body: M.CreateSubscriptionRequest?` with required `Subscription (subscription): M.CreateSubscription`. Supply optional `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, and `PaymentCollectionMethod (payment_collection_method): M.Enums.CollectionMethod?` set to `Remittance`. Use the default price point. Omit payment profiles, coupons, components and other signup overrides. | `M.SubscriptionResponse`; same fields as lookup. | A, `E.CreateSubscriptionError.TryGetErrorListResponseModel` with `M.ErrorListResponseModel` (422), raw fallback. No paging. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs` |
| `Customers.ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, …)` | Required `CustomerId: int`. | List of `M.SubscriptionResponse`; same display fields as lookup. Catalog-independent subscriptions can have a null product. | B, raw. Provider documents this as the full list. | `map/operations/Customers.md`, `Api/Customers.cs`, named request and models |

All calls use the Production server group with the US node and Basic auth. Map defaults for the US and EU nodes are the `chargify.com` and `ebilling.maxio.com` site templates, respectively. The unused Ebb group uses the `events.chargify.com` site path. Use `Server.Production.Us.Site` or set that node's `BaseUrl` to the configured override. The username is the site's API key and the password is the SDK-documented literal `x`. Both provider enums are open strings. Interval values are `day` and `month`. State values include `active`, `pending`, `past_due`, `canceled` and other states defined in `Models/Enums/SubscriptionState.cs`. Expose the wire value to callers.

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The submitted plan handle must be in the application's active plan listing. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBilling.SubscribeAsync` before any write |
| Only the JWT shopper's customer may be used. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference`, `CreateCustomer` | `SubscriptionBilling` derives the reference from the Identity user ID and checks returned ownership. |

## Required reading and traps

| Plugin skill | Step and hazard |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | SDK location and source contracts |
| maxio-advanced-billing:dotnet-client-initialization | Client and HTTP transport lifetimes |
| maxio-advanced-billing:dotnet-authentication | Required credential source and startup validation |
| maxio-advanced-billing:dotnet-calling-endpoints | Generated input records and cancellation |
| maxio-advanced-billing:dotnet-models | Optional envelopes and preserving open enum values |
| maxio-advanced-billing:dotnet-error-handling | A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type. |
| maxio-advanced-billing:dotnet-configuration-resilience | Retries, whole-call budget, uncertain writes, paging and sensitive logging |
| maxio-advanced-billing:dotnet-testing | Wire-contract test seam and ambiguous write recovery |

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential validation | Validate all fields when Maxio is configured. If the optional integration has no configuration, its authenticated endpoints return 503 and the rest of PublicApi remains available. |
| Secrets and rotation | Bind the four requested keys. Store sandbox values in PublicApi user-secrets. The process snapshots configuration for its singleton client, so restart after rotation. |
| Timeout budget | Cap the billing request with a cancellation token and use a short per-attempt SDK timeout. Retain time for reconciliation after an attempted write. |
| Retries | One read retry. Zero retries for both writes. |
| Idempotency | The customer reference has a documented uniqueness contract. Subscription reference is searchable. Its uniqueness is unverified, so persist the claim before dispatch. |
| Observability | Log exception type and upstream HTTP status, with application trace ID. No catalog response, error body, URL with query or shopper fields in logs. |
| Sensitive data | Explicit SDK logger factory with body logging disabled. JSON is the only submission format in scope. |
| Environments | Use the assigned sandbox and verify its `Test` flag during development. Configuration controls the Production group's US template or override. |
| Concurrency | Identity database primary key enforces write claims. An in-memory development database enforces the same key while running. |
| Partial results | Return an upstream error if the catalog reaches the page cap without a confirmed end. |
| Unknown outcomes | Re-read by reference. An ambiguous absence keeps the claim and later requests re-read Maxio without repeating the write. |
| Missing local records | Look up the customer and subscription by their stable provider references. Account reads always use Maxio. |

### Duplicate claims

| Write | Store and duplicate | Catch | Where in the code |
| --- | --- | --- | --- |
| Create customer | Identity database, primary key scoped by site and customer reference | Claim insert boundary checks for the competing row after a database failure | `SubscriptionBilling.TryClaimAsync` → `SubscriptionBilling.CreateCustomerAsync` |
| Create subscription | Identity database, primary key scoped by site and subscription reference | Claim insert boundary checks for the competing row after a database failure | `SubscriptionBilling.TryClaimAsync` → `client.Subscriptions.CreateSubscription` in `SubscribeAsync` |

### Paged reads

| Read | Cap | Caller signal | Where in the code |
| --- | --- | --- | --- |
| List products for product family | 20 pages of 200 and the request budget | 502 when no end is confirmed by the page cap | `SubscriptionBilling.ListProductsAsync` |

### Unknown outcomes

| Write | Re-read | Reference | Where in the code | Test |
| --- | --- | --- | --- | --- |
| Create customer | ReadCustomerByReference | Stable Identity user reference | `SubscriptionBilling.EnsureWriteAsync` | `ReconcilesLostWriteResponsesAndRejectsAConcurrentDuplicate` drops the customer creation response after the customer exists |
| Create subscription | FindSubscription | Stable Identity user and plan reference | `SubscriptionBilling.EnsureWriteAsync` | The same test drops the subscription creation response after the subscription exists |

## Assumptions and blockers

The subscribe endpoint takes a plan handle. One enrollment per shopper per plan makes repeat submissions idempotent. Account reads include the provider's current states. Sandbox traffic confirmed the site uses automatic collection by default and rejects paid signups without a payment profile under that setting. Explicit remittance collection accepted both seeded plans with no payment profile. SQL-backed production billing requires a deployment JWT signing key. In-memory seed identities retain stable IDs across restarts for sandbox verification.
