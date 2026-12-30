# Maxio Advanced Billing integration plan

## Scope & sequence
1. Bind and validate Maxio options and initialize the plugin SDK.
2. List family products; use the same list to validate a requested plan.
3. Claim customer and subscription writes in the application's database, look up references, then create or reconcile.
4. Read subscriptions from the provider for the authenticated user's customer; expose authenticated API endpoints and tests.

## CONTRACT SHEET
Signatures are generated code, verbatim: every operation with inputs takes ONE request record as its first parameter, initialized with its own members.
SDK types use the namespaces declared by their source paths, not a neighbouring type's namespace.

| Controller and signature | Request and body used | Response used | Error and pagination | Source |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required; `Page: int`, `PerPage: int` | `IReadOnlyList<ProductResponse>`; `Product` has `handle`, `name`, `price_in_cents`, `interval`, `interval_unit`, `archived_at` | A: `ListProductsForProductFamilyError.TryGetString` (404), `TryGetRawError`; explicit page/per-page | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `CustomerResponse.Customer.Id` | B: `RawError`; unpaged | `map/operations/Customers.md`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; `customer` required: `first_name`, `last_name`, `email` required strings, `reference` optional string | `CustomerResponse.Customer.Id` | A: `CreateCustomerError.TryGetCustomerErrorResponseModel` (422), `TryGetRawError`; unpaged | `map/operations/Customers.md`, `Models/CreateCustomer.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required | list of `SubscriptionResponse.Subscription` | B: `RawError`; unpaged in SDK contract | `map/operations/Customers.md`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; `subscription` required: `product_handle`, `customer_id`, `reference` optional in model but product and customer required by endpoint semantics | `SubscriptionResponse.Subscription`: `id`, `state`, `product`, `product_price_in_cents`, `next_assessment_at`, `currency`, `reference` | A: `CreateSubscriptionError.TryGetErrorListResponseModel` (422), `TryGetRawError`; unpaged | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Models/Subscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.Subscription` | A: `FindSubscriptionError.TryGetNoContent` (404), `TryGetRawError`; unpaged | `map/operations/Subscriptions.md` |

`IntervalUnit` wire values: `day`, `month`; `SubscriptionState` is an open string enum, so retain its `Value`. Source: `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`. Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; BasicAuth username is the API key and password is `x`. US Production server default is `https://{site}.chargify.com`; EU Production is `https://{site}.ebilling.maxio.com`; Ebb uses `https://events.chargify.com/{site}` in both environments. Scope uses Production only. The SDK declares no sandbox environment; configured sandbox site isolates testing.

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested product handle must be among current non-archived products in the configured family | `CreateSubscription` ← `ListProductsForProductFamily` | subscription service before claim and write |
| Customer ID must belong to the authenticated user's reference | `CreateSubscription` ← `ReadCustomerByReference`/`CreateCustomer` | subscription service before write |

## Trap notes
| Step | Hazard |
| --- | --- |
| Client | Construction and lifetime affect credentials and transport; MUST load maxio-advanced-billing:dotnet-client-initialization |
| Client | Missing credentials fail at call time; MUST load maxio-advanced-billing:dotnet-authentication |
| Calls | Request records and returned envelopes differ from raw models; MUST load maxio-advanced-billing:dotnet-calling-endpoints |
| Models | Open enums and nullable response properties require deliberate handling; MUST load maxio-advanced-billing:dotnet-models |
| Boundary | Typed errors do not cover every failure; MUST load maxio-advanced-billing:dotnet-error-handling |
| Calls | Retry, timeout, body logging, base URL and paging affect safety; MUST load maxio-advanced-billing:dotnet-configuration-resilience |
| Tests | SDK transport failures need a real HTTP handler seam; MUST load maxio-advanced-billing:dotnet-testing |

## REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization — client
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-calling-endpoints — calls
- maxio-advanced-billing:dotnet-models — models
- maxio-advanced-billing:dotnet-error-handling — boundary
- maxio-advanced-billing:dotnet-configuration-resilience — configuration and resilience
- maxio-advanced-billing:dotnet-testing — tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`; validate key and family and subdomain unless override is supplied on startup. |
| Secret sourcing and rotation | User-secrets/configuration; construct SDK options once at first resolution; rotation requires restart. |
| Total timeout budget | Set 8 second attempt, one read retry; bound each entire API interaction with a 30 second token. |
| Retries | One retry for reads, zero per write. |
| Idempotency and ambiguous writes | No caller-supplied SDK idempotency key; local primary-key claims precede writes; stable customer and subscription references permit re-reads. |
| Observability | Log safe operation/status and provider correlation when available; never body or secret. |
| Sensitive data | Customer email/name are personal data; explicitly configure logger and disable body logging. No form bodies used. |
| Environments | Set US Production site; override `Maxio:BaseUrl` verbatim if supplied. Ebb is unused. Sandbox is the configured site. |
| Concurrency | Primary-key claims persist in the existing application database; in-memory mode is single-process and non-durable. |
| Partial results | Product page cap is disclosed to the caller; writes reject incomplete catalog results. |
| Unknown outcomes | Preserve pending claims, reconcile by reference immediately and on later requests; never resend an unresolved write. |
| Missing records | Look up the customer at Maxio by stable user reference before returning no subscriptions. |
| Collection | Use `CollectionMethod.Remittance` and expose collection method and balance; the sandbox rejected automatic collection without a payment method. Source: `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Create customer | application EF database | primary key | `SubscriptionService.TryClaim` | `SubscriptionService.TryClaim` → `SubscriptionService.EnsureCustomer` |
| Create subscription | application EF database | primary key | `SubscriptionService.TryClaim` | `SubscriptionService.TryClaim` → `SubscriptionService.Enroll` |

### PAGED READS
| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| Family products | 50 pages of 200 | `truncated` response flag; subscription creation rejects incomplete results | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| Create customer | ReadCustomerByReference | application user ID | `SubscriptionService.EnsureCustomer`, `SubscriptionService.ReconcileCustomer` | `SubscriptionServiceTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite`, `UnknownCustomerOutcomeKeepsClaimAndDoesNotResend` |
| Create subscription | FindSubscription | deterministic application user and plan reference | `SubscriptionService.Enroll`, `SubscriptionService.ReconcileSubscription` | `SubscriptionServiceTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite`, `UnknownSubscriptionOutcomeKeepsClaimAndDoesNotResend` |

## Assumptions & Blockers
The existing identity database supplies persistent user IDs in production; the seeded in-memory identities change on restart and cannot provide cross-restart identity mapping. One enrollment per user and plan is the intended duplicate boundary. Unknown pending claims require reconciliation and must not automatically be resent. The plugin SDK is referenced from its installed location and is not portable without the plugin.

## Source labels
All SDK sources above are relative to the plugin's `sdk/dotnet/` root. Catalog and remittance signup were accepted by the configured sandbox.
