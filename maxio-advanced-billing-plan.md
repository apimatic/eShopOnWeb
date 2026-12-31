# Maxio Advanced Billing integration

## Scope and sequence

| Step | Operations |
| --- | --- |
| Configure the bundled SDK and protect the PublicApi billing routes with JWT authentication | Client construction below |
| List the supported no-card plans in the configured family | `ListProductsForProductFamily` |
| Validate the selection, ensure the shopper has a customer, and return the enrollment | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `FindSubscription`, `CreateSubscription` |
| Read the shopper's current subscriptions | `ReadCustomerByReference`, `ListCustomerSubscriptions` |

## CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

`MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` follows the listed `request` argument in every signature. Source paths starting with `map/` are relative to `sdk/dotnet/` in the plugin. Code paths are relative to `sdk/dotnet/src/MaxioAdvancedBilling/`.

| Controller and signature | Request members used | Body and wire fields | Response and fields read | Error | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …)` | `ProductFamilyId: string` required, `handle:` prefix, `Page: int` default 1, `PerPage: int` default 20 and max 200, `IncludeArchived: bool?` optional | None | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`, required `Product` (`product`). Read nullable `Handle` (`handle`), `Name` (`name`), `Description` (`description`), `PriceInCents: long?` (`price_in_cents`), `Interval: int?` (`interval`), `IntervalUnit` (`interval_unit`), `ArchivedAt: DateTimeOffset?` (`archived_at`), `RequireCreditCard: bool?` (`require_credit_card`) | A `MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError`, `TryGetString(out string?)` for 404, `TryGetRawError` fallback | Manual page number | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …)` | `Reference: string` required | None | `MaxioAdvancedBilling.Models.CustomerResponse` with required `Customer` (`customer`), read `Id: int?` (`id`) and `Reference: string?` (`reference`) | B `MaxioAdvancedBilling.Core.ErrorResponse.RawError` | None | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …)` | Only `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` | Required `Customer` (`customer`), type `MaxioAdvancedBilling.Models.CreateCustomer`. Required strings `FirstName` (`first_name`), `LastName` (`last_name`), `Email` (`email`). Optional `Reference: string?` (`reference`) used for lookup. Optional address, tax and organization fields omitted. | `MaxioAdvancedBilling.Models.CustomerResponse`, as above | A `MaxioAdvancedBilling.Errors.CreateCustomerError`, `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` for 422 and `TryGetRawError` fallback | None | `map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerErrorResponseModel.cs` |
| `Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, …)` | `Reference: string?` optional, populated | None | `MaxioAdvancedBilling.Models.SubscriptionResponse` with nullable `Subscription` (`subscription`). `Id: int?` (`id`), `Reference: string?` (`reference`), `Customer` (`customer`), `Product` (`product`), `ProductPriceInCents: long?` (`product_price_in_cents`), `Currency: string?` (`currency`), `State` (`state`), `NextAssessmentAt: DateTimeOffset?` (`next_assessment_at`) | A `MaxioAdvancedBilling.Errors.FindSubscriptionError`, `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` for 404, `TryGetRawError` fallback | None | `map/operations/Subscriptions.md`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …)` | Only `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | Required `Subscription` (`subscription`), type `MaxioAdvancedBilling.Models.CreateSubscription`. Optional `ProductHandle: string?` (`product_handle`), `CustomerId: int?` (`customer_id`), `Reference: string?` (`reference`), and `PaymentCollectionMethod: MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (`payment_collection_method`) populated. The operation requires a product and customer. Sandbox automatic collection returned a payment validation error. Use `CollectionMethod.Remittance` (`remittance`) for relationship invoicing and omit payment profiles, components, price overrides, and coupons (`Models/Enums/CollectionMethod.cs`). | `MaxioAdvancedBilling.Models.SubscriptionResponse`, as above | A `MaxioAdvancedBilling.Errors.CreateSubscriptionError`, `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` for 422, `TryGetRawError` fallback | None | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/ErrorListResponseModel.cs` |
| `Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …)` | `CustomerId: int` required | None | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`, as above | B `MaxioAdvancedBilling.Core.ErrorResponse.RawError` | None | `map/operations/Customers.md`, `Api/Customers.cs`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted plan handle must be in the offered catalog | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBillingService.SubscribeAsync` before acquiring either create claim |
| Customer ID comes from the current account reference | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` or `CreateCustomer` | `SubscriptionBillingService.ReadCustomerAsync` and `GetOrCreateCustomerAsync` |

### SDK setup

| Contract | Source |
| --- | --- |
| `MaxioAdvancedBilling.ServiceCollectionExtensions.AddMaxioAdvancedBillingClient` registers a singleton and named HTTP client | `sdk-map.md`, `ServiceCollectionExtensions.cs` |
| `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` uses the API key as username and protocol password `x` | `sdk-map.md` |
| Both server groups have US/EU nodes. This scope uses only `Production.Us`, whose `Site` parameter builds `https://{site}.chargify.com` and whose `BaseUrl` accepts a literal override. `Ebb` is for other operations. | `sdk-map.md` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` is open (`day`, `month`). `SubscriptionState` is open (`pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`). Return wire values without restricting future values. | `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs` |

## Trap notes

- Client setup can keep stale DNS connections. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Partial credentials and an override on the wrong server node produce request-time errors. **MUST load maxio-advanced-billing:dotnet-authentication**
- Request records and bodies have separate types, and cancellation follows per-call options. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- SDK validation attributes are descriptive, and unknown response enum values can occur. **MUST load maxio-advanced-billing:dotnet-models**
- Write retries, dropped responses, the retry wait budget and request logging can create duplicate operations or expose personal data. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Typed error catches can miss malformed responses. **MUST load maxio-advanced-billing:dotnet-error-handling**
- A test must simulate a write that succeeds upstream before its response is lost. **MUST load maxio-advanced-billing:dotnet-testing**

## REQUIRED READING

- `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` · workflow
- `maxio-advanced-billing:dotnet-getting-started` · SDK and map
- `maxio-advanced-billing:dotnet-client-initialization` · DI and transport
- `maxio-advanced-billing:dotnet-authentication` · credential setup
- `maxio-advanced-billing:dotnet-calling-endpoints` · request records
- `maxio-advanced-billing:dotnet-models` · projections
- `maxio-advanced-billing:dotnet-configuration-resilience` · timeouts, retries, paging, logging and reconciliation
- `maxio-advanced-billing:dotnet-error-handling` · error boundary
- `maxio-advanced-billing:dotnet-testing` · SDK transport stubs
- A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate `Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, and the selected base address at startup for a configured integration. A deployment with the entire section absent keeps its existing commerce routes and returns 503 for billing. |
| Secret sourcing and rotation | PublicApi development user-secrets, deployment configuration in production. The SDK singleton takes a settings snapshot and a restart applies rotation. |
| Deadline | One 30-second budget per HTTP billing operation with a four-second SDK attempt ceiling. Writes continue within that budget after a shopper disconnects so the app can record or reconcile the outcome. |
| Retries | One read retry with short backoff, zero retries per create and redirects disabled. |
| Idempotency | Neither request record declares an idempotency header. Stable app references are lookup keys. A database primary key claim protects each create. |
| Observability | Log operation failure type and HTTP status with the ASP.NET request scope. The modeled write error bodies carry no correlation ID and their content stays private. |
| Sensitive data | Explicit null SDK logger and disabled request body and header logging. Remove named client default loggers. No form bodies. |
| Environment | Select `Production.Us` and point it at the supplied sandbox subdomain or literal `Maxio:BaseUrl`. Use the same build for deployment configuration. US/EU nodes and Ebb are documented above. |
| Concurrent duplicates | Commit an EF primary-key claim before each provider create. Keep the established provider ID or unresolved claim. |
| Partial results | Cap the products page walk at 20 pages of 200 and return a problem if the catalog cutoff is reached. |
| Unknown outcomes | Re-read immediately by reference and on later requests. Retain the claim while the result is unresolved. Release a claim following a definitive rejection when lookup confirms absence. |
| Missing local records | Read the provider by reference on a missing local claim. Subscription listing requires only the authenticated account ID. |

### Duplicate claims

| Write | Store | Rejection | Catch | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | EF catalog DB | Primary key scoped to site and customer reference | `BillingWriteClaims.TryAcquireAsync` | `SubscriptionBillingService.CreateOnceAsync` → `GetOrCreateCustomerAsync`'s create callback |
| `CreateSubscription` | EF catalog DB | Primary key scoped to site and subscription reference | `BillingWriteClaims.TryAcquireAsync` | `SubscriptionBillingService.CreateOnceAsync` → `SubscribeAsync`'s create callback |

### Paged reads

| Read | Cap | Client signal | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 20 pages or the operation deadline | HTTP problem response with no partial catalog | `SubscriptionBillingService.ReadPlansAsync` |

### Unknown outcomes

| Write | Re-read operation | Match | Where in the code | Test |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | Stable account reference | `SubscriptionBillingService.CreateOnceAsync` catches SDK failures and calls `ReadCustomerAsync` through its lookup callback | `LostWriteResponsesAreReconciledByReference` |
| `CreateSubscription` | `FindSubscription` | Stable account and plan reference plus customer ID | `SubscriptionBillingService.CreateOnceAsync` catches SDK failures and calls `FindSubscriptionAsync` through its lookup callback | `LostWriteResponsesAreReconciledByReference`, `PendingWriteIsNeverResentWhileTheProviderLookupIsEmpty` |

## Assumptions and blockers

- `SubscriptionBillingService.SubscribeAsync` makes enrollment idempotent per account and plan handle, so another offered plan can be purchased separately.
- `CustomerReference` derives from a stable Identity user ID. `AppIdentityDbContextSeed.EnsureUserAsync` assigns repeatable in-memory demo IDs so the demo can recover its provider records after a restart. `BillingConfiguration.AddPublicApiAuthentication` provides a billing JWT validator that uses a signing key private to the PublicApi deployment.
- Lookup visibility immediately after a successful write is `UNVERIFIED`. A missing result after an ambiguous write keeps the claim and produces a pending response. Later POSTs reconcile without re-sending the write.
- `ReadPlansAsync` returns the default catalog price in cents. `ToDetails` returns the subscription's recurring price and currency from Maxio.
