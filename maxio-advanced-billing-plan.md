# Maxio Advanced Billing integration

## Scope and sequence

1. Register the plugin SDK and bind the Maxio section. Follow the configuration pattern in `src/PublicApi/Program.cs`.
2. List available products with `ListProductsForProductFamily` and read the default currency with `ReadSite`.
3. Resolve the JWT's Identity user, then use `ReadCustomerByReference` and `CreateCustomer` to establish ownership.
4. Verify the requested plan against the list, reconcile with `FindSubscription`, and enroll with `CreateSubscription`.
5. Use `ReadCustomerByReference` and `ListCustomerSubscriptions` for the account. Follow the Ardalis endpoint pattern in `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`.
6. Run the suite and verify all three authenticated routes against the assigned sandbox.

## Contract sheet

Signatures are generated code, verbatim. Operations with input take ONE generated request record first, initialized using its own members. Operations without input take none.
SDK types use the fully qualified namespace of their declaring source path.

`RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`. Each signature below ends with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. Requests are in `MaxioAdvancedBilling.Requests.<Controller>`, models in `MaxioAdvancedBilling.Models`, generated errors in `MaxioAdvancedBilling.Errors`, and `RawError` in `MaxioAdvancedBilling.Core.ErrorResponse`. Source paths are relative to the plugin's `sdk/dotnet/`.

| Controller and operation | Request and body fields | Response and fields read | Errors | Pagination | Source |
| --- | --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` | `ProductFamilyId: string` required, accepts `handle:<handle>`. `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?`. Leave date, filter and include inputs unset. | `IReadOnlyList<ProductResponse>` → required `Product (product)`. Optional `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`. | A, `ListProductsForProductFamilyError.TryGetString(out string?)` (404), `TryGetRawError(out RawError?)`. | Explicit page numbers, empty page ends the list. | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Sites.ReadSite(…)` | No request record. | `SiteResponse` → required `Site (site)` → optional `Currency (currency): string?` and `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`. | B, `RawError`. | None. | `map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` | Required `Reference: string`. | `CustomerResponse` → required `Customer (customer)` → `Id (id): int?`, `Reference (reference): string?`. | B, `RawError`. A 404 means missing. | None. | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/ReadCustomerByReferenceRequest.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, …)` | Optional `Body: CreateCustomerRequest?` supplied with required `Customer (customer): CreateCustomer` → required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`, plus optional unique `Reference (reference): string?`. Leave other profile fields unset. | Same customer envelope as lookup. | A, `CreateCustomerError.TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` (422, optional `Errors (errors)`), raw fallback. | None. | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/CreateCustomerOperationRequest.cs`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, …)` | Optional `Reference: string?` supplied. | `SubscriptionResponse` → optional `Subscription (subscription)` with `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): Customer?`, `Product (product): Product?`, `State (state): Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`. | A, `FindSubscriptionError.TryGetNoContent(out RawError?)` (404), raw fallback. | None. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, …)` | Optional `Body: CreateSubscriptionRequest?` supplied with required `Subscription (subscription): CreateSubscription`. Send optional `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?` and `PaymentCollectionMethod (payment_collection_method): Enums.CollectionMethod?`. The operation requires a product selector and existing customer selector for this flow. Omit alternate selectors, prices, payment credentials, dates and components. | Same subscription envelope as lookup. | A, `CreateSubscriptionError.TryGetErrorListResponseModel(out ErrorListResponseModel?)` (422, required `Errors (errors): IReadOnlyList<string>`), raw fallback. | None. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` | Required `CustomerId: int` from the caller's resolved customer. | `IReadOnlyList<SubscriptionResponse>` with the same fields as lookup. Product can be null. | B, `RawError`. | None. | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs`, `Models/SubscriptionResponse.cs` |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Enrollment accepts a handle from the set offered by the configured family. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBillingService.SubscribeAsync` validates eligibility before any write. |
| Subscription writes and reads use the customer's upstream ID resolved from the authenticated Identity user. | `CreateSubscription`, `FindSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference`, `CreateCustomer` | The billing service derives the reference from the Identity ID, validates lookup results, and checks subscription ownership. |

`MaxioAdvancedBilling.Models.Enums.IntervalUnit` declares Day (`day`) and Month (`month`). `MaxioAdvancedBilling.Models.Enums.SubscriptionState` declares Pending, FailedToCreate, Trialing, Assessing, Active, SoftFailure, PastDue, Suspended, Canceled, Expired, Paused, Unpaid, TrialEnded, OnHold and AwaitingSignup. Both are open enums and the API relays their string values.

`Models/Enums/CollectionMethod.cs` declares Remittance (`remittance`) for Relationship Invoicing and Invoice (`invoice`) for legacy Statements. The sandbox rejected the initial automatic-collection signup without a payment profile. The app selects the site's invoicing method for cardless enrollment and never confirms `FailedToCreate` as success.

The SDK's `MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)` and `AddMaxioAdvancedBillingClient` are declared in the root namespace. Basic auth uses `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with API key as username and `x` as password. These operations use the Production server group. The SDK declares Us and Eu, with `https://{site}.chargify.com` and `https://{site}.ebilling.maxio.com` for Production and `https://events.chargify.com/{site}` for Ebb. Set `Server.Production.Us.Site` or assign the configured string to `Server.Production.Us.BaseUrl`. The sandbox is selected by the supplied site and credentials. Source is `sdk-map.md`.

### Trap notes

- SDK registration and secret capture · **MUST load maxio-advanced-billing:dotnet-client-initialization** · **MUST load maxio-advanced-billing:dotnet-authentication**
- Request shape, open enums and nullable upstream fields · **MUST load maxio-advanced-billing:dotnet-calling-endpoints** · **MUST load maxio-advanced-billing:dotnet-models**
- Write retries, ambiguous results, logging and page completion · **MUST load maxio-advanced-billing:dotnet-configuration-resilience** · **MUST load maxio-advanced-billing:dotnet-error-handling**
- Transport behavior simulated through the SDK · **MUST load maxio-advanced-billing:dotnet-testing**

### Required reading

| Skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | SDK installation and contract lookup |
| maxio-advanced-billing:dotnet-client-initialization | Client setup |
| maxio-advanced-billing:dotnet-authentication | Configuration and startup |
| maxio-advanced-billing:dotnet-calling-endpoints | SDK calls |
| maxio-advanced-billing:dotnet-models | Model projection |
| maxio-advanced-billing:dotnet-configuration-resilience | Client and write lifecycle |
| maxio-advanced-billing:dotnet-error-handling | Error boundary |
| maxio-advanced-billing:dotnet-testing | Regression verification |

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | An absent Maxio section disables billing and lets the existing API start. Any supplied section must validate all required settings at startup. |
| Secret sourcing and rotation | Populate the configuration section using user-secrets locally. The singleton captures its options once. Restart for rotation. |
| Timeout budget | Bound each billing request to 30 seconds and each SDK attempt to 4 seconds. Follow the caller's cancellation and preserve a write claim across cancellation. |
| Retries | One SDK read retry and zero retries on each write. |
| Idempotency | Customer reference is documented unique. Subscription reference is searchable, with uniqueness unspecified. Persist a claim for each before sending. Neither operation exposes a caller-supplied idempotency header. |
| Observability | Log operation, upstream status or exception class, and local trace ID. Error bodies expose no documented correlation field used by this integration. |
| Sensitive data | Disable SDK and named HTTP client logging. Keep request bodies, authorization and provider validation text out of app logs and API responses. |
| Server selection | Use the SDK's Production/Us node with the supplied sandbox site or verbatim override. Ebb is outside the flow. |
| Duplicate claims | Use primary-key insertion in the existing Identity database. Keep confirmed provider IDs or unresolved claims. |
| Partial results | Fail the request if the catalog exhausts its page budget before completion. |
| Unknown outcomes | Look up the reference after ambiguous failure. If it remains unresolved, keep the claim and reconcile on subsequent requests. A confirmed rejection frees it. |
| Missing local records | Both reads and pre-write reconciliation use current provider resources via deterministic references. |

| Duplicate claims | Storage | Atomic refusal | Catch | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database billing claim keyed by site and customer reference | Primary-key collision on save | `BillingWriteClaims.TryClaimAsync` verifies the existing claim after the save fails | `FindOrWriteAsync` → `BillingWriteClaims.TryClaimAsync` → the `EnsureCustomerAsync` create delegate calls `CreateCustomer` |
| CreateSubscription | Identity database billing claim keyed by site and subscription reference | Primary-key collision on save | `BillingWriteClaims.TryClaimAsync` verifies the existing claim after the save fails | `FindOrWriteAsync` → `BillingWriteClaims.TryClaimAsync` → the `SubscribeAsync` create delegate calls `CreateSubscription` |

| Paged read | Cap | Caller signal | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of up to 200 rows and the request deadline | Problem Details with 502 if the catalog exceeds the supported size | `SubscriptionBillingService.ReadAvailableProductsAsync` |

| Unknown outcomes | Re-read | Reference | Where in code | Transport test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Stable Identity-derived reference | `FindOrWriteAsync` catch invokes the lookup through `FindCustomerAsync` and completes the claim when found | `ConcurrentRequestsRecoverBothWritesAfterLostResponses` |
| CreateSubscription | FindSubscription | Stable reference for Identity ID and plan handle | `FindOrWriteAsync` catch invokes `FindSubscriptionAsync`. A later lookup in the same method updates an unresolved claim when Maxio shows the enrollment | `ConcurrentRequestsRecoverBothWritesAfterLostResponses`, `UnresolvedWriteKeepsClaimUntilMaxioShowsTheSubscription` |

## Assumptions and blockers

- A shopper can enroll once per plan handle. Repeated requests return the enrollment's current state. A different offered plan can be purchased separately. Payment collection and managing or restarting an enrollment are outside this flow.
- Use the Identity account's email and user name, with a surname fallback because the app has no name fields. Billing accepts the immutable Identity ID in the JWT. Configured billing outside Development requires a private JWT signing key.
- A provider reference remains useful across product reseeds and restarts when the Identity user ID is retained. In-memory Identity users and write claims are ephemeral.
- A claim left unresolved after a crash or ambiguous response prevents a second send. An operator can clear it after confirming absence upstream. Provider subscription reference uniqueness is unverified and unnecessary for the claim guarantee.
- The solution builds. Both subscription regression tests pass. The full suite has the same nine failures reproduced on the untouched checkout (five Web functional and four PublicApi integration tests).
- Live sandbox verification covered both seeded plans, cardless enrollment, concurrent requests returning one subscription ID, account isolation, rejection of an unlisted handle, and the existing catalog API. EF reports no pending Identity model changes, and the SQL migration creates the claim table with its primary key.
