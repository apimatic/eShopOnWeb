# Maxio Advanced Billing integration plan

## 1. Scope and sequence

| Step | Work |
| --- | --- |
| 1 | Register the plugin SDK in PublicApi, bind the Maxio section and establish the JWT identity. |
| 2 | Browse with `Sites.ReadSite` and `ProductFamilies.ListProductsForProductFamily`. |
| 3 | Claim customer creation in the Identity database, look up by reference with `Customers.ReadCustomerByReference`, then call `Customers.CreateCustomer` on a miss. |
| 4 | Claim enrollment per shopper and plan, look up with `Subscriptions.FindSubscription`, then call `Subscriptions.CreateSubscription` on a miss. |
| 5 | Resolve the authenticated shopper's customer and read `Customers.ListCustomerSubscriptions`. |
| 6 | Exercise each route and verify duplicate and unknown-outcome behavior. |

PublicApi route conventions follow `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`. JWT issuance follows `src/Infrastructure/Identity/IdentityTokenClaimService.cs`. The claim table lives in the existing context at `src/Infrastructure/Identity/AppIdentityDbContext.cs`.

## 2. Contract sheet

Warning: signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Warning: every SDK type is fully qualified by the declaring file's namespace. To keep the table readable, expand `M` to `MaxioAdvancedBilling.Models`, `R` to `MaxioAdvancedBilling.Requests`, `E` to `MaxioAdvancedBilling.Errors`, `RequestOptions` to `MaxioAdvancedBilling.Core.RequestOptions`, and `RawError` to `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. All signatures end in `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Controller and signature before common arguments | Request and body members used | Response and fields used | Errors and pagination | Source inside plugin sdk/dotnet |
| --- | --- | --- | --- | --- |
| Sites · ReadSite() | No request record | M.SiteResponse.Site (site, required), M.Site.Currency (currency, string?) and Test (test, bool?) | B, RawError, unpaged | map/operations/Sites.md, Models/SiteResponse.cs, Models/Site.cs |
| ProductFamilies · ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request) | ProductFamilyId required string accepts `handle:` prefix. Page int default 1. PerPage int default 20, max 200. IncludeArchived bool? | IReadOnlyList of M.ProductResponse.Product (product, required). M.Product.Handle, Name, Description (strings), PriceInCents (price_in_cents, long?), Interval (int?), IntervalUnit (interval_unit, M.Enums.IntervalUnit?), ArchivedAt (archived_at, DateTimeOffset?), RequireCreditCard (require_credit_card, bool?) | A, E.ListProductsForProductFamilyError.TryGetString [404], RawError fallback. Page until short. | map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs, Models/ProductResponse.cs, Models/Product.cs |
| Customers · ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request) | Reference required string | M.CustomerResponse.Customer (customer, required). M.Customer.Id (id, int?), Reference (reference, string?) | B, RawError. Treat actual 404 as absence. Unpaged. | map/operations/Customers.md, Api/Customers.cs, Models/CustomerResponse.cs, Models/Customer.cs |
| Customers · CreateCustomer(R.Customers.CreateCustomerOperationRequest request) | Body M.CreateCustomerRequest?, Customer (customer, required M.CreateCustomer), FirstName, LastName, Email (first_name, last_name, email, required strings), Reference (reference, string?). Optional address and tax fields omitted. | Same customer envelope as lookup | A, E.CreateCustomerError.TryGetCustomerErrorResponseModel [422], M.CustomerErrorResponseModel with Errors, RawError fallback. Unpaged. | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/CreateCustomerOperationRequest.cs, Models/CreateCustomerRequest.cs, Models/CreateCustomer.cs |
| Subscriptions · CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request) | Body M.CreateSubscriptionRequest?, Subscription (subscription, required M.CreateSubscription), ProductHandle (product_handle, string?), CustomerId (customer_id, int?), PaymentCollectionMethod (payment_collection_method, M.Enums.CollectionMethod?), Reference (reference, string?). Product ID, price-point overrides, embedded customer, and payment profile omitted. | M.SubscriptionResponse.Subscription (subscription, optional). M.Subscription.Id (int?), Customer (M.Customer?), Product (M.Product?), ProductPriceInCents (product_price_in_cents, long?), State (M.Enums.SubscriptionState?), NextAssessmentAt (next_assessment_at, DateTimeOffset?), Currency (string?), Reference (string?) | A, E.CreateSubscriptionError.TryGetErrorListResponseModel [422], M.ErrorListResponseModel.Errors required list of strings, RawError fallback. Unpaged. | map/operations/Subscriptions.md, Api/Subscriptions.cs, Requests/Subscriptions/CreateSubscriptionOperationRequest.cs, Models/CreateSubscriptionRequest.cs, Models/CreateSubscription.cs, Models/SubscriptionResponse.cs, Models/Subscription.cs |
| Subscriptions · FindSubscription(R.Subscriptions.FindSubscriptionRequest request) | Reference string? supplied | Same subscription envelope as create | A, E.FindSubscriptionError.TryGetNoContent [404] yields RawError, RawError fallback. Unpaged. | map/operations/Subscriptions.md, Api/Subscriptions.cs, Requests/Subscriptions/FindSubscriptionRequest.cs |
| Customers · ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request) | CustomerId required int | IReadOnlyList of M.SubscriptionResponse. Product can be null for productless subscriptions. | B, RawError, unpaged | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/ListCustomerSubscriptionsRequest.cs |

`M.Enums.IntervalUnit` declares Day and Month. The integration projects the wire values for interval and all subscription states via `Value`, including SDK-preserved future states.
`M.Enums.CollectionMethod.Remittance` sends `remittance` on Relationship Invoicing sites. The sandbox requires this collection method for paid subscriptions without a payment method.
The plugin's `sdk-map.md` documents `Production` and `Ebb` server groups with US and EU nodes. The calls above use the US `Production` server node. Set `Server.Production.Us.Site` for the site template and set `Server.Production.Us.BaseUrl` when configured. HTTP Basic username is the API key and the password is `x`.

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted handle must appear in the offered plans of the configured family | CreateSubscription ← ListProductsForProductFamily | Validate the selection before any provider write |
| Enrollment is for the authenticated shopper's customer | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | Derive the reference from the Identity user ID and use the validated customer ID |

## 3. Trap notes

- SDK client lifetime affects connection refresh. **MUST load dotnet-client-initialization**
- A missing credential can otherwise fail on the first request. **MUST load dotnet-authentication**
- One request record carries the operation input and body. **MUST load dotnet-calling-endpoints**
- Open enum values and nullable nested fields affect mapping. **MUST load dotnet-models**
- Typed exceptions miss some malformed responses. **MUST load dotnet-error-handling**
- Retry budgets and ambiguous writes affect duplicate prevention. **MUST load dotnet-configuration-resilience**
- Simulated connection failures need an SDK transport seam. **MUST load dotnet-testing**

## 4. Required reading

| Skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | Locate generated SDK and map |
| maxio-advanced-billing:dotnet-client-initialization | Resolve and configure the client |
| maxio-advanced-billing:dotnet-authentication | Bind Basic auth |
| maxio-advanced-billing:dotnet-calling-endpoints | Construct operation records |
| maxio-advanced-billing:dotnet-models | Project returned models and enums |
| maxio-advanced-billing:dotnet-error-handling | Map upstream errors |
| maxio-advanced-billing:dotnet-configuration-resilience | Bound calls and reconcile writes |
| maxio-advanced-billing:dotnet-testing | Verify through the SDK transport |

> a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate enabled Maxio configuration at host startup. An unconfigured demo leaves billing unavailable. |
| Secret sourcing and rotation | Development uses .NET user-secrets. Deployments can use configuration providers. Restart to pick up a rotated API key captured by the singleton. |
| Total timeout budget | Bound reads and enrollment end to end. Set a shorter per-attempt timeout and reserve time for an immediate reconciliation lookup after a failed write. |
| Write-retry ownership | Turn off SDK retries for both writes. |
| Idempotency and ambiguous writes | Neither operation takes an idempotency key. Reconcile using the deterministic reference. Keep a durable claim through ambiguous outcomes. |
| Observability | Log operation, failure type and upstream status. The documented validation payloads have no dedicated correlation ID and can contain shopper data. |
| Sensitive data | Disable SDK and named HTTP client logging. Return sanitized errors. |
| Environment | Sandbox site for smoke testing. The US Production node uses the supplied site, and BaseUrl replaces the template when set. The Ebb group is unused. |
| Duplicate prevention | Primary keys in the Identity database arbitrate contenders before upstream writes. |
| Partial results | Reject an over-limit catalog walk as unavailable. |
| Unknown outcomes | Re-read by reference immediately, then recheck unresolved claims on later requests. Retain the claim until a provider record or a definitive rejection is established. |

### Duplicate claims

| Write | Claim store | Refusal | Catch | Code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database | Primary key | Claim insertion | `SubscriptionBilling.ReadOrCreateAsync` → `Customers.CreateCustomer` in `SubscribeAsync` |
| CreateSubscription | Identity database | Primary key | Claim insertion | `SubscriptionBilling.ReadOrCreateAsync` → `Subscriptions.CreateSubscription` in `SubscribeAsync` |

### Paged reads

| Read | Cap | Result when exceeded | Code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 50 pages of up to 200 | HTTP 503 | `SubscriptionBilling.ListOfferedProductsAsync` |

### Unknown outcomes

| Write | Re-read | Reference | Code | Regression scenario |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Identity user ID derived reference | `SubscriptionBilling.ReadOrCreateAsync` → `FindCustomerAsync` | `SubscriptionBillingTest.RecoversBothWritesWhenTheConnectionDropsAfterMaxioCommits` |
| CreateSubscription | FindSubscription | Identity user ID and plan derived reference | `SubscriptionBilling.ReadOrCreateAsync` → `FindSubscriptionAsync` | `SubscriptionBillingTest.RecoversBothWritesWhenTheConnectionDropsAfterMaxioCommits` |

## 6. Assumptions and blockers

One enrollment per shopper and plan handle. Only plans available without a card are offered by this flow. Identity and claims persist with the existing SQL Server configuration. The in-memory development provider resets Identity and claims on restart.

## 7. Source labels

Contract rows cite the bundled operation map and named source files. Application choices in the production table are eShopOnWeb decisions. Provider reference lookup behavior and card-free enrollment will also be checked in the sandbox.
