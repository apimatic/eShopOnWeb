# Maxio Advanced Billing integration plan

## Scope and sequence

1. Configure the plugin SDK client in PublicApi. Resolve the configured family with `ListProductsForProductFamily`.
2. Resolve the authenticated identity and reconcile or create its customer with `ReadCustomerByReference` and `CreateCustomer`.
3. Validate the requested handle against the family catalog. Reconcile or create enrollment with `FindSubscription` and `CreateSubscription`.
4. Read current account subscriptions with `ReadCustomerByReference` and `ListCustomerSubscriptions`. Verify race and unknown-outcome paths and exercise the authenticated sandbox flow.

| Repository convention | Exemplar |
| --- | --- |
| MinimalApi.Endpoint discovery and explicit bearer authorization | `src/PublicApi/CatalogItemEndpoints/DeleteCatalogItemEndpoint.cs` |
| Identity claim issuing and identity lookup | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| EF store and startup migration | `src/Infrastructure/Data/CatalogContextSeed.cs` |
| PublicApi host integration tests | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

## Contract sheet

Warning: Signatures are generated code, verbatim. An operation with input takes ONE request record as its first parameter, built with an initializer using its own members. An operation without input takes none.

Warning: Fully qualify SDK types with the namespace from the declaring source path in the map. In the table, `M` means `MaxioAdvancedBilling.Models`, `R` means `MaxioAdvancedBilling.Requests`, `E` means `MaxioAdvancedBilling.Errors`, and `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`. All signatures take `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` after the request. The map paths are relative to the plugin's `sdk/dotnet`.

| Controller and generated method | Request record and fields used | Response and fields used | Errors and pagination | Source |
| --- | --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily | `R.ProductFamilies.ListProductsForProductFamilyRequest`. Required `string ProductFamilyId` accepts `handle:{handle}`. `int Page` and `int PerPage` default to 1 and 20, with 200 maximum. `bool? IncludeArchived`. Date, filter and include options omitted. | `Task<IReadOnlyList<M.ProductResponse>>`. Required `Product (product)`. Optional `Name (name)`, `Handle (handle)`, `Description (description)`, `IntervalUnit (interval_unit)`, `Interval (interval)`, `PriceInCents (price_in_cents)`, `ArchivedAt (archived_at)`, `RequireCreditCard (require_credit_card)`. | A `E.ListProductsForProductFamilyError`. `TryGetString` (404), `TryGetRawError` fallback. Manual pages until empty, capped. | `map/operations/ProductFamilies.md`, request and `Models/ProductResponse.cs`, `Models/Product.cs` |
| Customers.ReadCustomerByReference | `R.Customers.ReadCustomerByReferenceRequest`. Required `string Reference` (unique customer reference). | `Task<M.CustomerResponse>`. Required `Customer (customer)`, optional `int? Id (id)`, `string? Reference (reference)`. | B `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. No pagination. Treat 404 as missing. | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/Customer.cs` |
| Customers.CreateCustomer | `R.Customers.CreateCustomerOperationRequest`. `M.CreateCustomerRequest? Body` wraps required `M.CreateCustomer Customer (customer)`. Required strings `FirstName (first_name)`, `LastName (last_name)`, `Email (email)`. Optional `string? Reference (reference)` sent. Address and tax fields omitted. | `Task<M.CustomerResponse>`, same shape as the reference lookup. | A `E.CreateCustomerError`. `TryGetCustomerErrorResponseModel` (422, `M.CustomerErrorResponseModel`) and `TryGetRawError` fallback. No pagination. | `map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| Subscriptions.FindSubscription | `R.Subscriptions.FindSubscriptionRequest`. `string? Reference` supplied. | `Task<M.SubscriptionResponse>`. Optional `Subscription (subscription)`, and optional `int? Id (id)`, `string? Reference (reference)`, `M.Customer? Customer (customer)`, `M.Product? Product (product)`, `long? ProductPriceInCents (product_price_in_cents)`, `DateTimeOffset? NextAssessmentAt (next_assessment_at)`, `string? Currency (currency)`, `M.Enums.SubscriptionState? State (state)`. | A `E.FindSubscriptionError`. `TryGetNoContent` (404, `RawError`), `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/Subscription.cs` |
| Subscriptions.CreateSubscription | `R.Subscriptions.CreateSubscriptionOperationRequest`. `M.CreateSubscriptionRequest? Body` wraps required `M.CreateSubscription Subscription (subscription)`. Send optional `string? ProductHandle (product_handle)`, `int? CustomerId (customer_id)`, `string? Reference (reference)`, and `M.Enums.CollectionMethod? PaymentCollectionMethod (payment_collection_method)`. Product ID, new-customer attributes, payment profiles, price overrides and components omitted. | `Task<M.SubscriptionResponse>`, same shape as the reference lookup. | A `E.CreateSubscriptionError`. `TryGetErrorListResponseModel` (422, `M.ErrorListResponseModel` containing required `IReadOnlyList<string> Errors`) and `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs` |
| Customers.ListCustomerSubscriptions | `R.Customers.ListCustomerSubscriptionsRequest`. Required `int CustomerId`. | `Task<IReadOnlyList<M.SubscriptionResponse>>`, same inner shape as the reference lookup. Catalog-independent subscriptions can have a null product. | B `RawError`. No page parameters. | `map/operations/Customers.md`, `Api/Customers.cs`, request and response source named there |

### Cross-operation invariants

| Invariant | Operations | Enforcement |
| --- | --- | --- |
| Enrollment can create only a plan offered by the configured family and supported by cardless signup. | CreateSubscription ← ListProductsForProductFamily | Match the exact handle against the same catalog pages used for browsing. |
| Each operation must remain scoped to the authenticated customer. | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference/CreateCustomer. FindSubscription ← same customer. | Use the app-generated customer reference and the returned customer ID. Check recovered enrollment ownership before returning it. |

| Enum or client detail | Contract |
| --- | --- |
| `M.Enums.IntervalUnit` | `day`, `month`. Emit the wire value. |
| `M.Enums.CollectionMethod` | `automatic`, `remittance`, `prepaid`, `invoice`. Use `Remittance` for the cardless invoice flow. Source `Models/Enums/CollectionMethod.cs` and `Models/CreateSubscription.cs`. |
| `M.Enums.SubscriptionState` | `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. Emit the wire value. |
| Client and server | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`. `BasicAuthCredentials` under `Core.Authentication.Basic`, API key as username and `x` as password. Operations use Production. US template `https://{site}.chargify.com`, EU template `https://{site}.ebilling.maxio.com`. Ebb uses `https://events.chargify.com/{site}` and is outside this flow. Set `Server.Production.Us.Site` and verbatim optional `BaseUrl`. Source `sdk-map.md`. |

### Trap notes

- Client lifetime and default handler options affect connection reuse. MUST load dotnet-client-initialization.
- A missing auth option can otherwise surface on the first billing request. MUST load dotnet-authentication.
- An endpoint's request record and JSON body have different roles. MUST load dotnet-calling-endpoints.
- Wire enums can gain values and optional nested members can be absent. MUST load dotnet-models.
- Retries and caller cancellation have distinct consequences for writes. MUST load dotnet-configuration-resilience.
- Provider payloads can be incompatible or contain personal data. MUST load dotnet-error-handling.
- A stub needs to exercise actual SDK serialization and transport behavior. MUST load dotnet-testing.

### Required reading

- maxio-advanced-billing:dotnet-client-initialization · client registration
- maxio-advanced-billing:dotnet-authentication · credential wiring
- maxio-advanced-billing:dotnet-calling-endpoints · provider operations
- maxio-advanced-billing:dotnet-models · response projection
- maxio-advanced-billing:dotnet-configuration-resilience · timeout, retries and reconciliation
- maxio-advanced-billing:dotnet-error-handling · failure boundary
- maxio-advanced-billing:dotnet-testing · integration tests

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | PublicApi can run with billing disabled when the section is absent. Enable billing with the section and validate its required settings at startup. |
| Secret sourcing and rotation | Use PublicApi user-secrets locally and standard .NET configuration in deployment. Restart the host to rotate client options. |
| Total timeout | 25 seconds for billing work in `SubscriptionBilling.RunAsync`, with 4 seconds per SDK attempt. |
| Retries | Allow one read retry. Set MaxRetries to zero for both creates. |
| Idempotency and ambiguous writes | Neither create request record exposes a provider idempotency key. Use deterministic references and read-after-error reconciliation with a persistent app-owned claim. |
| Observability | Log verb, path and status at Debug through the SDK response hook. Log status and exception type at the app boundary without provider payloads. No correlation field is documented in the used error bodies. |
| Sensitive data | SDK body and header logging disabled, explicit logger factory, response DTOs omit payment and identity data. JSON only. |
| Environment | Use the sandbox site from configuration through Production.Us. Support a verbatim configured base URL override. |
| Duplicate prevention | Use the catalog EF store with a primary-key claim per site and provider reference. |
| Partial results | A capped plan response exposes `hasMore`. An unverified handle from a truncated catalog cannot be enrolled. |
| Unknown outcomes | Immediately re-read using the deterministic reference and preserve the claim if the outcome remains unknown. A repeated POST reconciles again and never resends the unresolved write. |
| Missing local records | Account reads resolve the customer reference with Maxio every time. Subscription enrollment checks the provider reference even on a fresh store. |

### Duplicate claims

| Write | Store | Rejection | Catch | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog EF store | Primary key collision | SQL duplicate or in-memory duplicate at claim save | `BillingWriteClaims.TryClaimAsync` via `SubscriptionBilling.ResolveOrCreateAsync`, then `SubscriptionBilling.CreateCustomerAsync` |
| CreateSubscription | Catalog EF store | Primary key collision | SQL duplicate or in-memory duplicate at claim save | `BillingWriteClaims.TryClaimAsync` via `SubscriptionBilling.ResolveOrCreateAsync`, then `SubscriptionBilling.CreateSubscriptionAsync` |

### Paged reads

| Read | Cap | Caller indicator | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 10 pages of 200, then probe for more | `hasMore` on the plans response | `SubscriptionBilling.ReadPlansAsync` |

### Unknown outcomes

| Write | Re-read | Reference | Where in code | Test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Stable per eShop identity | `SubscriptionBilling.ResolveOrCreateAsync` calls `ReconcileAsync` with `FindCustomerAsync` | `LostWriteResponsesAreReconciledByProviderReference` |
| CreateSubscription | FindSubscription | Stable per eShop identity and plan handle | `SubscriptionBilling.ResolveOrCreateAsync` calls `ReconcileAsync` with `FindSubscriptionAsync` | `LostWriteResponsesAreReconciledByProviderReference`, `UnresolvedWriteStaysPendingUntilProviderCanConfirmIt` |

## Assumptions and blockers

- `SubscriptionBilling.SubscribeAsync` uses a stable reference per eShop identity and plan handle. A repeat for an offered plan returns the same enrollment and its current state. Distinct offered plans can be subscribed to separately.
- The sandbox verified handle-based catalog lookup and returned active enrollments with next assessment dates for both plans. The SDK's typed HTTP 422 error showed that default collection required a payment method for the initial balance. `SubscriptionBilling.CreateSubscriptionAsync` therefore selects Maxio remittance collection for cardless enrollment.
