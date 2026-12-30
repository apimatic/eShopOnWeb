# Maxio subscription integration plan

## Scope and sequence
1. Configure the plugin SDK and credentials. ListProductsForProductFamily lists selectable products.
2. ReadCustomerByReference / CreateCustomer and FindSubscription / CreateSubscription reconcile and enroll; ListSubscriptions reads current provider state.
3. Add durable database claims, authenticated endpoints, migration, tests and sandbox verification.

## CONTRACT SHEET
Signatures are generated code, verbatim: each operation taking input takes ONE request record first, initialized using that record's properties.
Each SDK type is fully qualified using the namespace of its own source path.

| Controller and signature | Input and body fields used | Return and error | Source |
| --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId: string required; Page, PerPage: int | IReadOnlyList<ProductResponse>, Product: Product; Case A ListProductsForProductFamilyError, TryGetString 404, TryGetRawError | sdk/dotnet/map/operations/ProductFamilies.md; sdk/dotnet/src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string required | CustomerResponse.Customer.Id; Case B RawError | sdk/dotnet/map/operations/Customers.md |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateCustomerRequest?; Customer (customer): CreateCustomer required; FirstName (first_name), LastName (last_name), Email (email): string required; Reference (reference): string? | CustomerResponse.Customer.Id; Case A CreateCustomerError, TryGetCustomerErrorResponseModel 422, TryGetRawError | sdk/dotnet/map/operations/Customers.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateSubscriptionRequest?; Subscription (subscription): CreateSubscription required; ProductHandle (product_handle), Reference (reference): string?; CustomerId (customer_id): int?; PaymentCollectionMethod (payment_collection_method): CollectionMethod? | SubscriptionResponse.Subscription; Case A CreateSubscriptionError, TryGetErrorListResponseModel 422, TryGetRawError | sdk/dotnet/map/operations/Subscriptions.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string? | SubscriptionResponse.Subscription; Case A FindSubscriptionError, TryGetNoContent 404, TryGetRawError | sdk/dotnet/map/operations/Subscriptions.md |
| Subscriptions.ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId: int?, Page, PerPage: int | IReadOnlyList<SubscriptionResponse>; Case B RawError | sdk/dotnet/map/operations/Subscriptions.md; sdk/dotnet/src/MaxioAdvancedBilling/Requests/Subscriptions/ListSubscriptionsRequest.cs |

Product fields used: Id (id), Handle (handle), Name (name), PriceInCents (price_in_cents), Interval (interval), IntervalUnit (interval_unit), ArchivedAt (archived_at). Subscription fields used: Id (id), State (state), ProductPriceInCents (product_price_in_cents), CurrentPeriodEndsAt (current_period_ends_at), NextAssessmentAt (next_assessment_at), Product (product), Customer (customer), Reference (reference), Currency (currency). All are optional. Sources: sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs and Subscription.cs.

Enums: IntervalUnit Day=day, Month=month; SubscriptionState is open, preserve Value; CollectionMethod Remittance=remittance (other values automatic, prepaid, invoice). Sources: sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs, SubscriptionState.cs and CollectionMethod.cs. The sandbox required remittance for a paid plan with no payment method; SubscriptionService.Subscribe selects it.

BasicAuth uses API key as Username and `x` as Password. Production group Us uses site template; override Production.Us.BaseUrl. SDK has Us and Eu, no sandbox enum; sandbox is selected by site credentials. The Ebb group is unused. Source: sdk/dotnet/sdk-map.md.

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted handle must be an offered product | CreateSubscription ← ListProductsForProductFamily | Before creating subscription |

## Trap notes
* Initialization, authentication and server selection affect credential and host behavior — MUST load maxio-advanced-billing:dotnet-client-initialization, maxio-advanced-billing:dotnet-authentication and maxio-advanced-billing:dotnet-configuration-resilience.
* Body envelopes, nullable values and request records affect serialization — MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
* Errors and failed transport must not trigger a blind write retry — MUST load maxio-advanced-billing:dotnet-error-handling and maxio-advanced-billing:dotnet-testing.

## REQUIRED READING
* maxio-advanced-billing:dotnet-getting-started — SDK map.
* maxio-advanced-billing:dotnet-client-initialization — client.
* maxio-advanced-billing:dotnet-authentication — credentials.
* maxio-advanced-billing:dotnet-configuration-resilience — bounds, pagination and logs.
* maxio-advanced-billing:dotnet-calling-endpoints — calls.
* maxio-advanced-billing:dotnet-models — model shapes.
* maxio-advanced-billing:dotnet-error-handling — error boundary.
* maxio-advanced-billing:dotnet-testing — tests.

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind Maxio section, validate required values at startup. |
| Secret sourcing and rotation | User-secrets/environment; singleton client captures config on first resolution, restart after rotation. |
| Total timeout | Request deadline of 30 seconds; 5 seconds per attempt. A write reconciliation gets a separate 10-second budget after a failed write, for up to 40 seconds total. |
| Retries | One retry on reads, zero per write. |
| Idempotency | Neither create request has a real key. Persist claims before provider calls and reconcile by reference. |
| Observability | Log failure category and provider status, never bodies or credentials. |
| Sensitive data | No request bodies in logs; explicit logger factory. |
| Environment | Production/Us group configured for supplied sandbox site, optional verbatim BaseUrl; Ebb unused. |
| Duplicate prevention | Database primary-key claims precede writes; conflict stops the second call. |
| Partial results | Paged lists return a truncation indicator. |
| Unknown outcomes | Keep claims on ambiguous outcomes, reconcile by stable reference; never blindly retry. |
| Missing local records | Look up customer by reference and list provider subscriptions. |

### DUPLICATE CLAIMS
| Write | Where claim stored | Rejection | Catch | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database | primary key | SubscriptionService.Claim | SubscriptionService.Claim → SubscriptionService.EnsureCustomer |
| CreateSubscription | Catalog database | primary key | SubscriptionService.Claim | SubscriptionService.Claim → SubscriptionService.Subscribe |

### PAGED READS
| Read | Cap | Truncation signal | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 10 pages of 200 | Truncated | SubscriptionService.Plans |
| ListSubscriptions | 10 pages of 200 | Truncated | SubscriptionService.Mine |

### UNKNOWN OUTCOMES
| Write | Re-read | Reference | Where in code | Test that fails connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | user reference | SubscriptionService.EnsureCustomer catch and retry via claim | SubscriptionReconciliationTests.LostCreateResponseIsReconciledWithoutSendingAnotherWrite |
| CreateSubscription | FindSubscription | subscription reference | SubscriptionService.Subscribe catch and retry via claim | SubscriptionReconciliationTests.LostCreateResponseIsReconciledWithoutSendingAnotherWrite; UnknownSubscriptionIsNotSubmittedAgain |

## Assumptions & Blockers
The application permits one subscription per user and plan, returning the existing subscription on repeated requests. In-memory mode loses claims and identities across restarts, as stated in the task. Provider reference visibility after an uncertain write is unverified; retain unknown claims when no result can be established.
