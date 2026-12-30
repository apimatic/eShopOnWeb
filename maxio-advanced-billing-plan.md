# Maxio Advanced Billing integration

## Scope & sequence

| Step | Operations and repository convention |
| --- | --- |
| Configure | Bind Maxio settings and register the plugin SDK in `src/PublicApi/Program.cs`. |
| Browse | `ReadSite` and `ListProducts`. Follow the individual endpoint pattern in `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`. |
| Subscribe | Validate against `ListProducts`. Claim customer creation and subscription creation in the existing catalog database, following `src/Infrastructure/Data/CatalogContext.cs`. Reconcile by `ReadCustomerByReference` and `FindSubscription`. |
| Account | Resolve the signed-in Identity user, look up their Maxio customer and call `ListCustomerSubscriptions`. |
| Verify | Exercise endpoint authorization, retry and ownership against a stub SDK transport and the supplied sandbox. |

## CONTRACT SHEET

Signatures are generated code, verbatim. Each operation taking input takes ONE request record first, built with an object initializer using the record's own property names. An operation with no inputs takes none.

Every SDK type uses the namespace its own declaring path implies. Names shortened in the table resolve through the namespace key below.

`M` = `MaxioAdvancedBilling.Models`. `R.{group}` = `MaxioAdvancedBilling.Requests.{group}`. `RequestOptions` = `MaxioAdvancedBilling.Core.RequestOptions`. `ApiException` = `MaxioAdvancedBilling.Core.Exceptions.ApiException`. `RawError` = `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. Typed error records are in `MaxioAdvancedBilling.Errors`. Case A accessors listed below have the additional `TryGetRawError(out RawError?)` fallback. SDK sources are under the plugin's `sdk/dotnet/`.

| Controller and signature | Request record and body | Response and fields read | Errors | Pagination | Source |
| --- | --- | --- | --- | --- | --- |
| Sites · `ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | None | `M.SiteResponse.Site (site)`, required `M.Site` with `Id (id): int?`, `Currency (currency): string?`, `Test (test): bool?` | B · `ApiException<RawError>` | None | `map/operations/Sites.md`, `Models/Site.cs` |
| Products · `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Products.ListProductsRequest`, optional `Page: int`, `PerPage: int`, `IncludeArchived: bool?` | `IReadOnlyList<M.ProductResponse>`. Required `Product (product): M.Product`, optional `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `ArchivedAt (archived_at): DateTimeOffset?`, `ProductFamily (product_family): M.ProductFamily?` with `Handle (handle): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): M.Enums.IntervalUnit?`, `RequireCreditCard (require_credit_card): bool?`, `RequireBillingAddress (require_billing_address): bool?`, `RequireShippingAddress (require_shipping_address): bool?` | B · `ApiException<RawError>` | Page starts at 1, size at most 200, manual | `map/operations/Products.md`, `Requests/Products/ListProductsRequest.cs`, `Models/Product.cs`, `Models/ProductFamily.cs` |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.ReadCustomerByReferenceRequest.Reference: string`, required | Required `M.CustomerResponse.Customer (customer): M.Customer`, `Id (id): int?`, `Reference (reference): string?` | B · `ApiException<RawError>`, 404 lookup miss | None | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/Customer.cs` |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.CreateCustomerOperationRequest.Body: M.CreateCustomerRequest?`; required `Customer (customer): M.CreateCustomer` with required `FirstName (first_name)`, `LastName (last_name)`, `Email (email)` strings and optional `Reference (reference): string?` | Same customer envelope | A · `ApiException<CreateCustomerError>`, 422 `TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?)` | None | `map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| Subscriptions · `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Subscriptions.FindSubscriptionRequest.Reference: string?`, optional in source, always supplied here | `M.SubscriptionResponse.Subscription (subscription): M.Subscription?` with optional `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): M.Customer?`, `Product (product): M.Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `State (state): M.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | A · `ApiException<FindSubscriptionError>`, 404 `TryGetNoContent(out RawError?)` | None | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/Subscription.cs` |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Subscriptions.CreateSubscriptionOperationRequest.Body: M.CreateSubscriptionRequest?`, with required `Subscription (subscription): M.CreateSubscription`. Optional in model, supplied here: `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): M.Enums.CollectionMethod?`. Omit alternate product and customer selectors, payment profile fields, component allocations and custom prices. | Same subscription envelope | A · `ApiException<CreateSubscriptionError>`, 422 `TryGetErrorListResponseModel(out M.ErrorListResponseModel?)` | None | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/CreateSubscription.cs` |
| Customers · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `R.Customers.ListCustomerSubscriptionsRequest.CustomerId: int`, required | `IReadOnlyList<M.SubscriptionResponse>` with the subscription fields above | B · `ApiException<RawError>` | None, documented as all subscriptions for the customer | `map/operations/Customers.md`, `Api/Customers.cs` |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The submitted handle belongs to the app's available plans | `CreateSubscription` ← `ListProducts` | `SubscriptionBilling.SubscribeAsync` matches the same family, active product and no-card criteria as the catalog endpoint. |
| Customer identity comes from the authenticated Identity user and the provider's matching reference | `CreateSubscription` and `ListCustomerSubscriptions` ← `ReadCustomerByReference` or `CreateCustomer` | `SubscriptionBilling.SubscribeAsync` and `ListMineAsync`. |

| Enum or server | Contract |
| --- | --- |
| `M.Enums.IntervalUnit` | Open strings `day`, `month`. Read `Value`. |
| `M.Enums.CollectionMethod` | Open strings `automatic`, `remittance`, `prepaid`, `invoice`. Send `Remittance` for invoice collection with no payment profile. |
| `M.Enums.SubscriptionState` | Read open string `Value`, including `active`, `pending`, `failed_to_create`, `trialing`, `assessing`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. |
| Client and authentication | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`, `BasicAuthCredentials` in `MaxioAdvancedBilling.Core.Authentication.Basic`. Username is the API key and password is the SDK-documented literal `x`. |
| Server nodes | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` uses `Server.Production.Us.Site` for `https://{site}.chargify.com`, with optional `Server.Production.Us.BaseUrl`. EU uses `https://{site}.ebilling.maxio.com` at the EU node. Ebb uses `https://events.chargify.com/{site}` in both regions and is outside this integration. |

## Trap notes

| Step | Hazard |
| --- | --- |
| DI and settings | A singleton HTTP connection pool can retain stale DNS. **MUST load dotnet-client-initialization** |
| Authentication | An absent credential can otherwise go undetected until the first call. **MUST load dotnet-authentication** |
| Requests | A generated header and a provider field can have different semantics. **MUST load dotnet-getting-started** |
| Responses | Envelopes and open-string enums can be misread. **MUST load dotnet-calling-endpoints** and **MUST load dotnet-models** |
| Writes | Transient failures can conceal a committed write. **MUST load dotnet-configuration-resilience** |
| Boundary | An unexpected provider body can bypass a typed catch. **MUST load dotnet-error-handling** |
| Verification | A transport stub must observe the actual outgoing SDK request. **MUST load dotnet-testing** |

## Required reading

| Skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | Contracts and idempotency |
| maxio-advanced-billing:dotnet-client-initialization | Client and transport |
| maxio-advanced-billing:dotnet-authentication | Authentication |
| maxio-advanced-billing:dotnet-calling-endpoints | Calls and envelopes |
| maxio-advanced-billing:dotnet-models | Models and enums |
| maxio-advanced-billing:dotnet-configuration-resilience | Budgets, write reconciliation and pagination |
| maxio-advanced-billing:dotnet-error-handling | Failure boundary |
| maxio-advanced-billing:dotnet-testing | SDK transport assertions |

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | An absent Maxio section leaves billing disabled. When enabled, startup validates `Maxio:ApiKey`, `Maxio:Subdomain` (when deriving a URL), `Maxio:ProductFamilyHandle` and an override URL if supplied. |
| Secret sourcing & rotation | Bind `Maxio:` from host configuration. The sandbox values live in development user-secrets. The singleton captures its settings at resolution. Restart to rotate. |
| Total timeout budget | A 20-second linked budget covers catalog and account requests and the enrollment's normal reads. A claimed write uses at most 4 seconds for the provider request and 8 seconds to reconcile, independent of a disconnect. The successful path has up to 4 seconds to persist completion. Each provider attempt is limited to 3 seconds. |
| Retries | One retry for eligible reads. Both write calls explicitly set `MaxRetries = 0`. |
| Idempotency | Neither create request has a caller-supplied idempotency header. Use local primary-key claims and deterministic provider references for reconciliation. |
| Observability | Log failed operation names and HTTP status at warning level. The documented error payloads provide no correlation field. Never log exception bodies, credentials or customer details. |
| Sensitive data | Explicit SDK logger factory with request body and headers off. Requests carry JSON and no form body. |
| Environment selection | Use the Production US node and the supplied sandbox site. In development verify the site reports test mode before enrolling. An explicit base URL takes precedence. The Ebb node is unused. |
| Concurrency | Insert a primary-key claim before each create. The existing SQL database is the durable store. Development uses the same claims with EF in-memory. |
| Partial results | Fail with a billing upstream error if the 20-page catalog cap is reached, so incomplete plans cannot authorize a write. |
| Unknown outcomes | Re-read by reference inside the create failure path. Leave the claim pending when reconciliation is inconclusive and refresh it when Maxio later reports the record. |
| Missing local records | Read Maxio via deterministic references, including when the claim store has been reset. Account results always come from Maxio. |

### Duplicate claims

| Write | Store | Duplicate rejection | Catch | Where in the code |
| --- | --- | --- | --- | --- |
| Create customer | Catalog database, keyed by Maxio site and Identity customer reference | Primary-key conflict | `BillingClaims.TryClaimAsync` | `BillingClaims.TryClaimAsync` → `SubscriptionBilling.CreateCustomerAsync` |
| Create subscription | Catalog database, keyed by Maxio site and the customer/plan reference | Primary-key conflict | `BillingClaims.TryClaimAsync` | `BillingClaims.TryClaimAsync` → `SubscriptionBilling.CreateSubscriptionAsync` |

### Paged reads

| Read | Bound | Caller signal | Where in the code |
| --- | --- | --- | --- |
| ListProducts | 20 pages of up to 200 | HTTP 502 Problem Details | `SubscriptionBilling.ListOfferedPlansAsync` |

### Unknown outcomes

| Write | Operation | Match | Where in the code | Failure test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Stable reference derived from Identity user ID | `SubscriptionBilling.CreateOnceAsync` and `ListMineAsync` | `EnrollmentRecoversWhenACommittedWriteLosesItsResponse`, customer row |
| CreateSubscription | FindSubscription | Stable reference derived from Identity user ID and selected product handle, checked against the resolved customer | `SubscriptionBilling.CreateOnceAsync` and `ListMineAsync` | `EnrollmentRecoversWhenACommittedWriteLosesItsResponse`, subscription row |

## Assumptions & blockers

| Item | Resolution |
| --- | --- |
| Enrollment policy | One subscription creation per user and plan. Multiple distinct plans are allowed. Existing subscriptions, including their current state, are returned on replay. |
| Customer names | The Identity model has no personal-name fields. Send the shopper's Identity email and generic required names. |
| Provider write behavior | Sandbox rejected the default payment collection method. With `CollectionMethod.Remittance`, both offered plans created active subscriptions with the catalog price and next assessment date. A concurrent replay returned the same provider ID during activation. |
