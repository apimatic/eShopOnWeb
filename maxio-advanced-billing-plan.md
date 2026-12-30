# Maxio Advanced Billing integration plan

## Scope and sequence

1. Bind PublicApi configuration and register the plugin SDK.
2. Serve the configured family's plans with `ListProductsForProductFamily` and `ReadSite`.
3. Validate the JWT subject and offered plan. Use `ReadCustomerByReference` and `CreateCustomer`, then `FindSubscription` and `CreateSubscription`.
4. Show the account's provider state using `ReadCustomerByReference` and `ListCustomerSubscriptions`.
5. Verify authenticated requests, concurrent replays, failure recovery and sandbox enrollment.

Repository patterns follow `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` for Ardalis MVC endpoints, `src/Infrastructure/Data/CatalogContext.cs` for EF persistence, and `tests/PublicApiIntegrationTests/ProgramTest.cs` for HTTP tests.

## CONTRACT SHEET

Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer using the record's own member names. An operation with no inputs takes none.

Every SDK type is identified by the namespace of its declaring source file. The table uses `A = MaxioAdvancedBilling`, `M = MaxioAdvancedBilling.Models`, `R = MaxioAdvancedBilling.Requests`, `E = MaxioAdvancedBilling.Errors`, and `RO = MaxioAdvancedBilling.Core.RequestOptions`.

| Controller and operation signature | Request and body | Response fields used | Error and pagination | Source under sdk/dotnet |
| --- | --- | --- | --- | --- |
| ProductFamilies · ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId required string supports `handle:` prefix. Page int defaults to 1, PerPage int defaults to 20 and allows 200, IncludeArchived bool? | IReadOnlyList<M.ProductResponse>, required Product (product) uses Name (name), Handle (handle), Description (description), PriceInCents (price_in_cents), Interval (interval), IntervalUnit (interval_unit), ArchivedAt (archived_at), RequireCreditCard (require_credit_card). All fields optional. | A · E.ListProductsForProductFamilyError.TryGetString (404) and TryGetRawError. Page until short page. | map/operations/ProductFamilies.md, named request, Models/Product.cs |
| Sites · ReadSite(RO? requestOptions = null, CancellationToken cancellationToken = default) | None | M.SiteResponse.Site (site) required, Currency (currency) string?, RelationshipInvoicingEnabled (relationship_invoicing_enabled) bool?, Test (test) bool? for sandbox verification | B · RawError. Single result. | map/operations/Sites.md, Models/Site.cs |
| Customers · ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | Reference required string | M.CustomerResponse.Customer (customer) required, Id (id) int?, Reference (reference) string? | B · RawError. 404 is absence. | map/operations/Customers.md, Api/Customers.cs, Models/Customer.cs |
| Customers · CreateCustomer(R.Customers.CreateCustomerOperationRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateCustomerRequest?, Customer (customer) M.CreateCustomer required, FirstName (first_name), LastName (last_name), Email (email) required strings, Reference (reference) optional string and unique when supplied. | M.CustomerResponse as above | A · E.CreateCustomerError.TryGetCustomerErrorResponseModel (422, M.CustomerErrorResponseModel) and TryGetRawError. | map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Subscriptions · FindSubscription(R.Subscriptions.FindSubscriptionRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | Reference string? | M.SubscriptionResponse.Subscription (subscription) M.Subscription?, Id (id) int?, State (state) M.Enums.SubscriptionState?, Customer (customer) M.Customer?, Product (product) M.Product?, ProductPriceInCents (product_price_in_cents) long?, NextAssessmentAt (next_assessment_at) DateTimeOffset?, Currency (currency) string?, Reference (reference) string? | A · E.FindSubscriptionError.TryGetNoContent (404, RawError) and TryGetRawError. Single result. | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/Subscription.cs |
| Subscriptions · CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateSubscriptionRequest?, Subscription (subscription) M.CreateSubscription required. ProductHandle (product_handle) optional string replaces ProductId, CustomerId (customer_id) optional int replaces CustomerReference or CustomerAttributes, Reference (reference) optional string for lookup, PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod?, ReceivesInvoiceEmails (receives_invoice_emails) string?. Use card-free collection and suppress invoice email. | M.SubscriptionResponse as above | A · E.CreateSubscriptionError.TryGetErrorListResponseModel (422, M.ErrorListResponseModel) and TryGetRawError. | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |
| Customers · ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, RO? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId required int | IReadOnlyList<M.SubscriptionResponse> as above. Product can be absent. | B · RawError. Endpoint returns all customer subscriptions. | map/operations/Customers.md, Api/Customers.cs, Models/Subscription.cs |

`RawError` is `A.Core.ErrorResponse.RawError`. Case B exposes status and raw payload readers. HTTP status is sufficient for the implemented branches, so the payload is kept out of logs and client errors.

| Cross-operation invariant | Operations | Enforcement |
| --- | --- | --- |
| The requested handle is an offered, unarchived plan in the configured family | CreateSubscription ← ListProductsForProductFamily | `SubscriptionBilling.SubscribeAsync` checks membership before any write. |
| A subscription uses the customer tied to the JWT's immutable Identity subject | CreateSubscription ← ReadCustomerByReference or CreateCustomer | `SubscriptionBilling.SubscribeAsync` resolves the account and passes its provider customer ID. |

Enum values are passed through with their wire spelling. `M.Enums.IntervalUnit` declares `day` and `month`. `M.Enums.SubscriptionState` declares `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold` and `awaiting_signup`.

`M.Enums.CollectionMethod.Remittance` is `remittance` for relationship invoicing and `Invoice` is `invoice` for legacy Statements Architecture. The sandbox returned HTTP 422 with automatic collection and confirmed both demo enrollments with remittance. Sources `Models/Enums/CollectionMethod.cs` and `Models/CreateSubscription.cs`.

Client constructor is `A.MaxioAdvancedBillingClient(HttpClient, A.MaxioAdvancedBillingClientOptions)`. `A.Core.Authentication.Basic.BasicAuthCredentials` takes the API key as Username and `x` as Password. All calls use Production server group. Its Us template is `https://{site}.chargify.com` and Eu is `https://{site}.ebilling.maxio.com`. Ebb uses `https://events.chargify.com/{site}` in both regions and is outside this flow. Set `Server.Production.Us.Site` or its `BaseUrl` when an override is supplied. The SDK has Us and Eu environments. The supplied test site's credentials and site select the sandbox. Source `sdk-map.md` Servers & auth.

## Trap notes

- Registration can capture credentials and transport settings for the entire client lifetime. MUST load `dotnet-client-initialization` and `dotnet-authentication`.
- Retry-after and pagination can exceed a request budget. MUST load `dotnet-configuration-resilience`.
- Generated operations take one request record and return an envelope. MUST load `dotnet-calling-endpoints` and `dotnet-models`.
- HTTP failures and connection failures use different exception types. MUST load `dotnet-error-handling`.
- Transport stubs must exercise the generated SDK rather than replace its behavior. MUST load `dotnet-testing`.

## Required reading

All names use the `maxio-advanced-billing:` plugin prefix.

- `maxio-advanced-billing:dotnet-client-initialization` · registration
- `maxio-advanced-billing:dotnet-authentication` · basic auth
- `maxio-advanced-billing:dotnet-calling-endpoints` · operation requests
- `maxio-advanced-billing:dotnet-models` · envelopes and open enum values
- `maxio-advanced-billing:dotnet-configuration-resilience` · URL, retry, timeout and logging
- `maxio-advanced-billing:dotnet-error-handling` · a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- `maxio-advanced-billing:dotnet-testing` · simulate interrupted writes

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind the four `Maxio:` keys. With the feature configured, reject incomplete or invalid settings on startup. With no section, existing PublicApi functions can start and authenticated billing requests get 503. |
| Secrets and rotation | Use Development user-secrets or deployment configuration. Capture SDK credentials in a singleton on resolution. Restart for rotation. |
| Time budget | Four seconds per SDK attempt. A 25-second linked budget bounds request reads and retry delays. An acquired write has its own six-second budget, with up to nine further seconds for reconciliation on failure. These can finish after the request budget expires or the client disconnects. |
| Retry policy | One retry for SDK reads, zero for both creates. |
| Idempotency | Neither write takes a real idempotency key. Customer reference is provider-unique. Subscription reference is lookup-only by contract. Both also use a local claim. |
| Observability | Log failure type, status and request trace context. Error models in scope declare no provider correlation field. Suppress payloads and authorization. |
| Sensitive data | Customer name placeholders and account email are sent as JSON. Explicit SDK logger factory disables SDK request-body logging. No form bodies. |
| Environment | Production group Us node uses the configured site or verbatim override. Test only against the supplied sandbox or a local test transport. Ebb unused. |
| Duplicate prevention | Catalog DB primary key fences both writes across replicas. InMemory provider serializes claims in the process. |
| Partial results | Plan listing exposes `isTruncated` at its page cap. Plan validation cannot admit a handle absent from the pages read. |
| Unknown outcomes | Look up the stable reference after interrupted or ambiguous writes. Retain the claim until a subsequent lookup confirms the provider record. A refused write releases its claim. |
| Missing records | Account reads always look up by durable user reference, then fetch current subscriptions from Maxio. |

| Write | Claim store | Duplicate rejection | Catch and method |
| --- | --- | --- | --- |
| CreateCustomer | Catalog DB with target and customer reference | Claim primary key | `SubscriptionBilling.TryClaimAsync` checks whether the claim exists after a failed insert before sending to Maxio. `EnsureCreatedAsync` records the returned ID. |
| CreateSubscription | Catalog DB with target and subscription reference | Claim primary key | `SubscriptionBilling.TryClaimAsync` checks whether the claim exists after a failed insert before sending to Maxio. `EnsureCreatedAsync` records the returned ID. |

| Unknown write outcome | Reconciliation | Match | Where in code and failure test |
| --- | --- | --- | --- |
| Customer create | ReadCustomerByReference | Identity-derived reference | `SubscriptionBilling.EnsureCreatedAsync` reconciles in its catch. `SubscribeUsesOneCustomerAndSubscriptionAndShowsItOnlyToTheShopper` covers a dropped response after the provider commits. |
| Subscription create | FindSubscription | Identity and plan reference plus provider customer ID | `SubscriptionBilling.EnsureCreatedAsync` reconciles in its catch. `UnconfirmedSubscriptionIsReconciledWithoutAnotherWrite` covers a record that becomes visible later. The shared customer and subscription test covers a dropped response after commit. |

## Assumptions and blockers

- The API supports one enrollment per account and plan. Replays return the existing Maxio record. Plan changes and cancellation have no write endpoint in this flow.
- Identity has no name fields. Use non-personal billing-name placeholders with the account email.
- In-memory Identity data is for local verification. Stable Identity IDs and SQL-backed claims are required for continuity across production restarts.
- The sandbox returned both active subscriptions with a recurring price and next assessment date. Concurrent Pro requests returned HTTP 201 and 200 with the same provider ID. SQL Server was unavailable locally, so the SQL migration and unique-key path were reviewed and the running API used EF InMemory.
