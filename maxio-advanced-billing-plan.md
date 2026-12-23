# Maxio Advanced Billing integration plan

## Scope & sequence

| Step | Operations and application entry point |
| --- | --- |
| Catalog | ReadSite for site currency, ListProductFamilies to resolve the configured handle, and ListProductsForProductFamily to offer eligible default plans. |
| Enrollment | Check current catalog membership. ReadCustomerByReference then CreateCustomer if needed. FindSubscription then CreateSubscription if needed. Claim each write in the Identity database. |
| Account | ReadCustomerByReference then ListCustomerSubscriptions. Show subscriptions associated with this integration's references. |
| Verify | Use the SDK's HTTP test seam and run the JWT flow against the supplied sandbox. |

Application precedents are the Ardalis endpoint in `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`, identity access in `src/Infrastructure/Identity/IdentityTokenClaimService.cs`, and database wiring in `src/Infrastructure/Dependencies.cs`. The existing Identity database supports SQL Server and the development in-memory provider.

## CONTRACT SHEET

Signatures are generated code, verbatim. Each operation that takes input takes ONE request record first. Build it with an object initializer using the record's own properties. An operation with no inputs takes no request record.

Every SDK type below uses the namespace of its declaration in the SDK source. The common trailing parameters are `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default`.

| Client property and method | Request and required fields | Response and fields used | Error and paging | Source under plugin `sdk/dotnet` |
| --- | --- | --- | --- | --- |
| `Sites.ReadSite` | No request record. | `MaxioAdvancedBilling.Models.SiteResponse.Site` (`site`, required). `MaxioAdvancedBilling.Models.Site.Currency` (`currency`, string?) and `Test` (`test`, bool? for verification). | Case B. Single response. | `map/operations/Sites.md`, `Api/Sites.cs`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `ProductFamilies.ListProductFamilies` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest`. All optional, no filters supplied. | List of `MaxioAdvancedBilling.Models.ProductFamilyResponse.ProductFamily` (`product_family`, nullable). `MaxioAdvancedBilling.Models.ProductFamily` uses `Id` (`id`, int?), `Handle` (`handle`, string?), `ArchivedAt` (`archived_at`, DateTimeOffset?). | Case B. Single list. | `map/operations/ProductFamilies.md`, `Api/ProductFamilies.cs`, `Models/ProductFamilyResponse.cs`, `Models/ProductFamily.cs` |
| `ProductFamilies.ListProductsForProductFamily` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`. `ProductFamilyId` (required string), `Page` (int, defaults to 1), `PerPage` (int, defaults to 20, max 200), `IncludeArchived` (bool?). | List of `MaxioAdvancedBilling.Models.ProductResponse.Product` (`product`, required). `MaxioAdvancedBilling.Models.Product` uses `Handle`, `Name`, `Description`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt`, `RequireCreditCard`, `RequireBillingAddress`, `RequireShippingAddress`. Wire names are the snake_case counterparts. All nullable, price long, interval int, requirements bool, date DateTimeOffset. | Case A `MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError`, `TryGetString` on 404. Manual page/per_page. | `map/operations/ProductFamilies.md`, `Api/ProductFamilies.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`, `Reference` (required string). Looks up a unique reference. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` (`customer`, required). `MaxioAdvancedBilling.Models.Customer.Id` (`id`, int?) and `Reference` (`reference`, string?). | Case B. Single response. | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body` (`MaxioAdvancedBilling.Models.CreateCustomerRequest?`) wraps required `MaxioAdvancedBilling.Models.CreateCustomer Customer` (`customer`). `FirstName` (`first_name`), `LastName` (`last_name`), `Email` (`email`) are required strings. `Reference` (`reference`, string?) supplied to reconcile. Other contact, address and tax fields omitted. | Same customer envelope as lookup. | Case A `MaxioAdvancedBilling.Errors.CreateCustomerError.TryGetCustomerErrorResponseModel` on 422, payload `MaxioAdvancedBilling.Models.CustomerErrorResponseModel`. Single response. | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerErrorResponseModel.cs` |
| `Subscriptions.FindSubscription` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference` (string?, supplied). | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` (`subscription`, nullable). `MaxioAdvancedBilling.Models.Subscription` uses `Id` (int?), `Reference` (string?), `Customer`, `Product`, `ProductPriceInCents` (long?), `State`, `NextAssessmentAt` (DateTimeOffset?), and `Currency` (string?). Wire names are the snake_case counterparts. Price is the subscribed recurring product amount. Next assessment represents the next billing attempt. | Case A `MaxioAdvancedBilling.Errors.FindSubscriptionError.TryGetNoContent` on 404, payload `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. Single response. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body` (`MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`) wraps required `MaxioAdvancedBilling.Models.CreateSubscription Subscription` (`subscription`). Supply `ProductHandle` (`product_handle`, string?), `CustomerId` (`customer_id`, int?), `Reference` (`reference`, string?), and `PaymentCollectionMethod` (`payment_collection_method`, nullable `MaxioAdvancedBilling.Models.Enums.CollectionMethod`). Use `Remittance` for invoice collection on the current billing architecture. Omit alternative product/customer selectors, custom pricing, payment details, and components. | Same subscription envelope as lookup. | Case A `MaxioAdvancedBilling.Errors.CreateSubscriptionError.TryGetErrorListResponseModel` on 422, payload `MaxioAdvancedBilling.Models.ErrorListResponseModel.Errors` (required string list). Single response. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`, `Models/ErrorListResponseModel.cs` |
| `Customers.ListCustomerSubscriptions` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId` (required int). | List of the subscription envelope from lookup. The SDK documents that a subscription without an associated product can have a null product. | Case B. Single list. | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/SubscriptionResponse.cs` |

Case B uses `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. Case A provides `TryGetRawError` for other statuses. The non-generic `MaxioAdvancedBilling.Core.Exceptions.ApiException` provides the HTTP status across both cases and deserialization failures.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Caller-supplied handle must be available in the configured family. | CreateSubscription ← ListProductsForProductFamily | `SubscriptionBillingService.SubscribeAsync` checks the same eligible catalog used by the plans endpoint on new enrollments. |
| Customer ID belongs to the caller. | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | `SubscriptionBillingService` derives the reference from the authenticated Identity user ID and checks provider ownership. |

| Client and enum contract | Source |
| --- | --- |
| Construct a singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient` via its SDK DI extension. Use `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with the API key as username and the provider's fixed password `x`. The `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` production node uses the configured `Site` or literal `BaseUrl`. | `sdk-map.md` and `MaxioAdvancedBillingClientOptions.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` has wire values `day` and `month`. `MaxioAdvancedBilling.Models.Enums.SubscriptionState` has `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, and `awaiting_signup`. Both are open string enums. Read wire values directly. | `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs` |

## Trap notes

- Client construction and Basic auth can defer a missing credential to the first request. **MUST load dotnet-client-initialization** and **MUST load dotnet-authentication**.
- The generated request record controls the input shape and default fields. **MUST load dotnet-calling-endpoints**.
- Open enum values can change independently of app releases. **MUST load dotnet-models**.
- Retry settings can cause a repeated POST, and timeout alone can leave the write outcome unknown. **MUST load dotnet-configuration-resilience**.
- Failed reads can surface as either typed errors or a response deserialization failure. **MUST load dotnet-error-handling**.
- Transport tests must capture the request payload while it is readable. **MUST load dotnet-testing**.

## REQUIRED READING

- `maxio-advanced-billing:dotnet-getting-started` for SDK and map selection.
- `maxio-advanced-billing:dotnet-client-initialization` for singleton client and transport.
- `maxio-advanced-billing:dotnet-authentication` for credentials.
- `maxio-advanced-billing:dotnet-calling-endpoints` for operation invocations.
- `maxio-advanced-billing:dotnet-models` for DTO mapping.
- `maxio-advanced-billing:dotnet-configuration-resilience` for bounded calls, write reconciliation and paging.
- `maxio-advanced-billing:dotnet-error-handling` for HTTP failures.
- `maxio-advanced-billing:dotnet-testing` for wire-level tests.

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | A deployment with no Maxio section serves existing features with billing unavailable. When the section is supplied, startup validates ApiKey, ProductFamilyHandle, and Subdomain or BaseUrl. |
| Secret sourcing & rotation | Development user-secrets outside the repository and standard configuration in deployment. The singleton captures credentials on first resolution. Restart after rotation. |
| Total timeout | Six seconds per provider attempt with a 25-second operation deadline. |
| Write retries | Disable retries on both create calls using per-call options. |
| Idempotency | Neither create record exposes a real idempotency key. Claim locally, then reconcile by app-assigned reference before sending and after ambiguous responses. |
| Observability | Log operation, outcome, status, and response request ID when supplied. The declared create error models have no dedicated correlation field. |
| Sensitive data | SDK request-body logging is disabled with an explicit logger factory. Transport logging avoids request URLs. Scope sends JSON only. |
| Environment | SDK group `Production` exposes US and EU site templates. `Ebb` exposes both regions and is out of scope. Use the US template and supplied sandbox site or literal override. Confirm sandbox via ReadSite for live verification. |
| Duplicate prevention | Identity database primary key protects across app instances on SQL Server and across requests on the same in-memory host. |
| Partial results | Catalog cap is treated as an upstream failure if reached. Other reads return a single provider list. |
| Unknown outcomes | Keep an unresolved claim when a request may have been accepted. A later lookup can settle it. Surface pending when the result cannot be confirmed. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database | Unique primary key derived from provider site and customer reference | `BillingWriteClaims.TryAddAsync` | `BillingWriteClaims.TryAddAsync` → `SubscriptionBillingService.CreateCustomerAsync` |
| CreateSubscription | Identity database | Unique primary key derived from provider site and subscription reference | `BillingWriteClaims.TryAddAsync` | `BillingWriteClaims.TryAddAsync` → `SubscriptionBillingService.CreateSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of 200 | HTTP 502 problem response when the catalog cannot be completely read | `SubscriptionBillingService.ListOfferedProductsAsync` |

### UNKNOWN OUTCOMES

| Write | Operation used to reconcile | Reference | Where in the code | Regression test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Stable reference derived from Identity user ID | `EnsureWriteAsync` catches the provider failure and calls `FindCustomerAsync`. An unresolved claim is preserved. | `AmbiguousWriteWaitsForReconciliationWithoutResending` loses the customer response after commit. |
| CreateSubscription | FindSubscription | Stable reference derived from the customer reference and selected handle | `EnsureWriteAsync` catches the provider failure and calls `FindSubscriptionAsync`. The next enrollment rechecks the same reference and settles the existing claim when Maxio exposes the result. | `AmbiguousWriteWaitsForReconciliationWithoutResending` tests a lost connection and an upstream 503. |

## Assumptions & blockers

- The API exposes one enrollment per user and plan handle, even when a prior enrollment has ended. Lifecycle management and re-enrollment are outside the requested flow.
- The identity model has no first and last names. Use the email local part and a generic surname for the required customer names.
- UNVERIFIED: the live site may differ from the generated model in optional fields and errors. Validate required provider values, handle errors by status, and reconcile ambiguous writes without resending.
- `BillingWriteClaims` persists claim state in the Identity database. `SubscriptionBillingRegistration` validates a dedicated billing JWT signing key. `ListMineAsync` returns subscriptions created through this integration. `SubscriptionRoutes` and `BillingEndpointFilter` shape HTTP responses.

## Source labels

Contract paths `Api/` and `Models/` are relative to `sdk/dotnet/src/MaxioAdvancedBilling/`. The contract table cites the operation map and the files defining the wire shape. Deployment and application behavior above are application decisions.
