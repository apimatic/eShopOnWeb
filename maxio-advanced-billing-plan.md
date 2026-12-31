# Maxio Advanced Billing integration plan

## Scope and sequence

| Step | Work |
| --- | --- |
| 1 | Register the bundled SDK and bind the PublicApi configuration. |
| 2 | Browse the configured product family with `ListProductsForProductFamily`. |
| 3 | Resolve or create the shopper through `ReadCustomerByReference` and `CreateCustomer`. |
| 4 | Enroll or recover the subscription through `FindSubscription` and `CreateSubscription`. |
| 5 | Read the shopper’s account through `ReadCustomerByReference` and `ListCustomerSubscriptions`. |
| 6 | Build, exercise failure cases with the SDK transport seam, and run the authenticated sandbox flow. |

## Contract sheet

Signatures are generated code, verbatim. Each operation that takes input takes one request record as its first parameter, built with an object initializer using the record’s own property names.
Every SDK type is qualified below by its own namespace. `M` denotes `MaxioAdvancedBilling.Models`, `R` denotes `MaxioAdvancedBilling.Requests`, and `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`.

| Controller and signature | Request and body used | Response fields used | Errors and pagination | Source under plugin `sdk/dotnet/` |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.ProductFamilies.ListProductsForProductFamilyRequest` with required `ProductFamilyId: string` accepting `handle:<handle>`, `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` | `IReadOnlyList<M.ProductResponse>` with required `Product (product): M.Product`. Uses `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): M.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | A, `MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError.TryGetString` (404, string) and `TryGetRawError` fallback. Page and page size. | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.ReadCustomerByReferenceRequest`, required `Reference: string` | `M.CustomerResponse`, required `Customer (customer): M.Customer` with `Id (id): int?` and `Reference (reference): string?` | B, `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. No pagination. | `map/operations/Customers.md`, `Requests/Customers/ReadCustomerByReferenceRequest.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.CreateCustomerOperationRequest` with `Body: M.CreateCustomerRequest?` containing required `Customer (customer): M.CreateCustomer` with required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` and unique `Reference (reference): string?` | `M.CustomerResponse` as above | A, `MaxioAdvancedBilling.Errors.CreateCustomerError.TryGetCustomerErrorResponseModel` (422, `M.CustomerErrorResponseModel`) and `TryGetRawError` fallback. No pagination. | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/CreateCustomerOperationRequest.cs`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerErrorResponseModel.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Subscriptions.FindSubscriptionRequest` with `Reference: string?`, populated for each lookup | `M.SubscriptionResponse` with `Subscription (subscription): M.Subscription?`. Uses `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): M.Customer?`, `Product (product): M.Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `State (state): M.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | A, `MaxioAdvancedBilling.Errors.FindSubscriptionError.TryGetNoContent` (404, RawError) and `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Subscriptions.CreateSubscriptionOperationRequest` with `Body: M.CreateSubscriptionRequest?` containing required `Subscription (subscription): M.CreateSubscription`. Supplies `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?` and `PaymentCollectionMethod (payment_collection_method): M.Enums.CollectionMethod?`. Omits alternate product and customer selectors, price overrides, billing schedule overrides, and payment data. | `M.SubscriptionResponse` as above | A, `MaxioAdvancedBilling.Errors.CreateSubscriptionError.TryGetErrorListResponseModel` (422, `M.ErrorListResponseModel` with required `Errors (errors): IReadOnlyList<string>`) and `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/ErrorListResponseModel.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.ListCustomerSubscriptionsRequest`, required `CustomerId: int` | `IReadOnlyList<M.SubscriptionResponse>` as above, product may be null | B, RawError. Operation documents all subscriptions for the customer. | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |

| Enum | Values used |
| --- | --- |
| `M.Enums.IntervalUnit` | `Day = day`, `Month = month`. Return the provider’s wire value. |
| `M.Enums.SubscriptionState` | Return wire values, including `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. |
| `M.Enums.CollectionMethod` | `Remittance = remittance` for cardless enrollment. Source is `Models/Enums/CollectionMethod.cs` and `Models/CreateSubscription.cs`. |

The SDK registers `MaxioAdvancedBilling.MaxioAdvancedBillingClient` via `AddMaxioAdvancedBillingClient` and accepts `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with the API key as username and the documented protocol password `x`. All operations here use the Production group. US uses `https://{site}.chargify.com` and EU uses `https://{site}.ebilling.maxio.com`. Ebb uses `https://events.chargify.com/{site}` in both regions and is unused. Source is `sdk-map.md`, Servers & auth.

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The requested plan handle must be an offered plan in the configured family. | `CreateSubscription` ← `ListProductsForProductFamily` | Before any write, using the same listing as the plans endpoint. |
| Enrollment and account reads identify the Maxio customer through the authenticated Identity user’s stable reference. | `CreateSubscription` and `ListCustomerSubscriptions` ← `ReadCustomerByReference` or `CreateCustomer` | In the billing service before passing a provider customer ID. |

## Trap notes

- Credentials and configuration can be captured for the singleton lifetime. **MUST load maxio-advanced-billing:dotnet-client-initialization**.
- Missing or blank Basic credentials cause calls to fail. **MUST load maxio-advanced-billing:dotnet-authentication**.
- Record parameters, envelope nesting and nullable SDK models affect request and response handling. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** and **MUST load maxio-advanced-billing:dotnet-models**.
- A retry or concurrent request can duplicate an ambiguous enrollment. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- Provider failure shapes and leaked error data affect clients. **MUST load maxio-advanced-billing:dotnet-error-handling**.
- SDK transport tests must exercise committed writes followed by a lost response. **MUST load maxio-advanced-billing:dotnet-testing**.

## Required reading

| Skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | SDK reference and map |
| maxio-advanced-billing:dotnet-client-initialization | Client lifetime |
| maxio-advanced-billing:dotnet-authentication | Basic credentials |
| maxio-advanced-billing:dotnet-calling-endpoints | Request records |
| maxio-advanced-billing:dotnet-models | DTOs and enums |
| maxio-advanced-billing:dotnet-configuration-resilience | Budget, retries, paging and logging |
| maxio-advanced-billing:dotnet-error-handling | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |
| maxio-advanced-billing:dotnet-testing | SDK transport and live verification |

## Production readiness

| Concern | Decision | Source |
| --- | --- | --- |
| Credential fail-fast and rotation | Require ApiKey, Subdomain and ProductFamilyHandle at startup when Maxio is configured. An entirely absent section leaves the existing app available with billing endpoints returning 503. Load development secrets into the PublicApi user-secrets store. Restart after rotation. | Application decision |
| Total timeout and retry | Use a 25-second endpoint budget, a 4-second attempt timeout, one read retry and zero write retries. | SDK resilience skill and application decision |
| Idempotency | Neither write exposes a caller-supplied idempotency key. Both have a lookup by app reference. Customer reference uniqueness is documented. Subscription reference uniqueness is unverified, so a database claim prevents concurrent writes without relying on provider uniqueness. | `Api/Customers.cs`, `Models/CreateSubscription.cs`, `map/operations/Subscriptions.md` |
| Observability and sensitive data | Log operation/type, status and a provider request ID when present. The selected error models document no request ID field. Disable SDK body and header logging, avoid raw payloads, and send the account email and required names only. | SDK resilience skill |
| Environment selection | All calls use the configured sandbox site for live tests. An explicit BaseUrl takes precedence over subdomain-derived addressing. The SDK has US and EU hosting and Production and Ebb groups. Only Production routing is used. | `sdk-map.md` and application decision |
| Partial results | Return a provider error if a product catalog exceeds the page cap to avoid accepting a partial catalog as complete. | Application decision |
| Unknown outcomes | Re-read the stored reference before returning. A preserved claim prevents a second write if the first write remains unconfirmed. Later requests reconcile from Maxio. | Application decision |
| Missing local records | Customer and account discovery use provider references, so a missing local claim does not suppress provider data. | Application decision |

### Duplicate claims

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Primary key in the existing Identity DB | Duplicate primary key | `MaxioBillingWriteClaims.TryAcquireAsync` | `MaxioBillingWriteClaims.TryAcquireAsync` → `MaxioBillingService.CreateCustomerAsync` through `WriteOnceAsync` |
| CreateSubscription | Primary key in the existing Identity DB | Duplicate primary key | `MaxioBillingWriteClaims.TryAcquireAsync` | `MaxioBillingWriteClaims.TryAcquireAsync` → `MaxioBillingService.CreateSubscriptionAsync` through `WriteOnceAsync` |

### Paged reads

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | Ten pages of 200 | 502 Problem Details if the provider catalog exceeds the supported bound | `MaxioBillingService.ListPlansAsync` |

### Unknown outcomes

| Write | Re-read | Reference | Where in the code | Test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Identity user reference | `MaxioBillingService.WriteOnceAsync` re-reads in the catch through `FindCustomerAsync` | `RecoversBothCommittedWritesAfterConnectionLoss` |
| CreateSubscription | FindSubscription | Identity user and plan reference | `MaxioBillingService.WriteOnceAsync` re-reads in the catch through `FindSubscriptionAsync` | `RecoversBothCommittedWritesAfterConnectionLoss` and `DoesNotResendAnUnconfirmedSubscriptionWrite` |

## Assumptions and blockers

- One enrollment per Identity user and plan handle. The alternate plan can be enrolled separately. The account has no first-name or last-name fields, so Maxio receives generic names and the Identity account email.
- Only currently offered products that support enrollment without payment data appear in the plans list. The account read reflects Maxio subscription state and pricing. The sandbox required remittance collection to enroll without charging a stored payment method.
- Use MinimalApi.Endpoint classes patterned after `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`, and the Identity database configuration in `src/Infrastructure/Identity/AppIdentityDbContext.cs`.
- The bundled SDK project reference depends on installing the plugin in each build environment. A configurable MSBuild property locates the SDK without embedding a machine-specific absolute path.
