# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. List plans with `ProductFamilies.ListProductsForProductFamily` by configured family handle, paging until complete.
2. Claim a customer per authenticated identity; `Customers.ReadCustomerByReference` or `CreateCustomer`.
3. Validate the requested handle against the plan list, claim a subscription per user and plan, then `Subscriptions.CreateSubscription`; reconcile with `FindSubscription`.
4. Retrieve current subscriptions through `Customers.ListCustomerSubscriptions`.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All use `requestOptions = null, CancellationToken cancellationToken = default`; all use BasicAuth and Production server. Paths below are relative to the plugin's `sdk/dotnet/`.

| Operation/signature | Request and body | Result and fields | Errors, paging | Source |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required (handle prefixed `handle:`), `Page: int`, `PerPage: int` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `Product` required; `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt` optional | A: `ListProductsForProductFamilyError.TryGetString` 404, `TryGetRawError`; manual pages, max 200/page | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: string` required | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; `Id: int?`, `Reference: string?` | B: RawError; no paging | `map/operations/Customers.md`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: CreateCustomerRequest?`; `customer` required `CreateCustomer`: `first_name`, `last_name`, `email` required strings; `reference` optional string | `CustomerResponse.Customer.Id` | A: `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, `TryGetRawError`; no paging | `map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: CreateSubscriptionRequest?`; required `subscription: CreateSubscription`; `product_handle`, `customer_id`, `reference` optional in generated model but product and customer are required semantically; `payment_collection_method` remittance, no payment details | `SubscriptionResponse.Subscription: Subscription?`: `Id`, `Reference`, `Customer`, `Product`, `State`, `ProductPriceInCents`, `CurrentPeriodEndsAt`, `NextAssessmentAt`, `Currency` | A: `CreateSubscriptionError.TryGetErrorListResponseModel` 422, `TryGetRawError`; no paging | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Models/Subscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?` | `SubscriptionResponse.Subscription` | A: `FindSubscriptionError.TryGetNoContent` 404, `TryGetRawError`; no paging | `map/operations/Subscriptions.md` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required | list of `SubscriptionResponse` as above | B: RawError; no paging parameters in generated request | `map/operations/Customers.md` |

`MaxioAdvancedBilling.Models.Enums.IntervalUnit`: `Day=day`, `Month=month`; `SubscriptionState` is an open string enum; `CollectionMethod.Remittance=remittance` is for current Relationship Invoicing, `Invoice=invoice` for legacy Statements (`Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`, `Models/Enums/CollectionMethod.cs`). Client: `MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; `BasicAuthCredentials.Username` is API key, `Password` is `x`. `ServerEnvironment.Us` production group `https://{site}.chargify.com`; optional `Server.Production.Us.BaseUrl`. `Ebb` is unused. Source: `sdk-map.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Selected product handle must be among the configured family's offered products | CreateSubscription ← ListProductsForProductFamily | Subscription service before claiming or creating a subscription |

## 3. Trap notes

- Construct client and credentials without leaking secrets or mismanaging lifetime — MUST load maxio-advanced-billing:dotnet-client-initialization and maxio-advanced-billing:dotnet-authentication.
- Body envelopes, open enums and method inputs have generated shapes — MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
- Error bodies and transport failures have distinct exception types — MUST load maxio-advanced-billing:dotnet-error-handling.
- Timeout budget, retries, sensitive logging and page termination require explicit choices — MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Test at the HTTP seam and cover ambiguous writes — MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · errors
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; validate required configuration at startup. |
| Secret sourcing & rotation | Configuration/user-secrets or environment; singleton client snapshots settings; restart for rotation. |
| Total timeout | Disable SDK retries; 15 seconds per attempt, 30-second request budget, plus at most 15 seconds of independent recovery after an ambiguous write. |
| Write retry | Disable retries for all operations, including both creates. |
| Idempotency & ambiguity | Neither write has a request-record key. Database primary-key claim precedes each; reference lookup reconciles; unknown state remains blocked if lookup cannot prove success. |
| Observability | Log provider status and application trace identifier, no credentials or bodies. The scoped error models do not declare a provider correlation identifier. |
| Sensitive data | Customer personal data is sent; explicit logger factory, body logging disabled, redact form keys. |
| Environment | US Production server group is used against the configured sandbox site, or configured base URL override; Ebb unused. SDK offers US/EU regions, no separate sandbox environment. |
| Duplicate prevention | Primary-key claims in existing Catalog database, before provider writes. In-memory database is process-local only. |
| Partial results | Bounded plan paging fails closed if cap exceeded, never returns an incomplete set. |
| Unknown outcomes | Persist pending state and reconcile by stable reference; do not issue a second write when outcome cannot be proved. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database | Primary key | `SubscriptionBillingService.Claim` catches `DbUpdateException` / in-memory `ArgumentException` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.EnsureCustomer` (`Customers.CreateCustomer`) |
| CreateSubscription | Catalog database | Primary key | `SubscriptionBillingService.Claim` catches `DbUpdateException` / in-memory `ArgumentException` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.Subscribe` (`Subscriptions.CreateSubscription`) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages | explicit failure, never a partial list | `SubscriptionBillingService.Plans` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | site-and-identity-derived customer reference | `SubscriptionBillingService.EnsureCustomer` catch, with later attempts checking pending claim | `SubscriptionBillingTests.LostCreateResponsesAreReconciledWithoutAnotherWrite`; `UnresolvedCustomerCreationRemainsClaimed` |
| CreateSubscription | FindSubscription | site, identity and plan-derived subscription reference | `SubscriptionBillingService.Subscribe` catch, with later attempts checking pending claim | `SubscriptionBillingTests.LostCreateResponsesAreReconciledWithoutAnotherWrite` |

## 6. Assumptions & Blockers

- One subscription per user and product handle; repeat requests return the existing subscription.
- The identity profile has no name fields; provider-required names use `Shopper Account`.
- The site uses Relationship Invoicing and remittance collection; a legacy Statements site requires a different collection method.
- In-memory data does not survive restart; production requires a persistent SQL database and the migration.
- An unresolved claim requires operational investigation instead of an unsafe automatic retry.
