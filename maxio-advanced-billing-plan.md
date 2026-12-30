# eShopOnWeb subscription integration

## Scope and sequence

1. Bind Maxio settings and register the plugin SDK in PublicApi. Use the route and JWT conventions in `CatalogItemEndpoints/DeleteCatalogItemEndpoint.cs`.
2. Browse and validate plans with `ListProductsForProductFamily`. Use `ReadSite` for catalog currency.
3. Claim each write in the catalog database. Use `ReadCustomerByReference` and `CreateCustomer` for account linkage, and `FindSubscription` and `CreateSubscription` for enrollment.
4. Read current account subscriptions with `ListCustomerSubscriptions`. Exercise the PublicApi routes against the sandbox and test ambiguous writes with an SDK transport stub.

## Contract sheet

Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer using that record's own property names. Operations with no input take no record.

SDK types use the namespaces declared at their own source paths. In the signature table, `M` means `MaxioAdvancedBilling.Models`, `E` means `MaxioAdvancedBilling.Errors`, `R` means `MaxioAdvancedBilling.Requests`, and `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`. Each operation ends with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` after any record parameter.

| Controller and operation | Request members used | Response members read | Error and pagination | Source under plugin `sdk/dotnet/` |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request, …)` | `ProductFamilyId: string` required, accepts `handle:` prefix. `Page: int`, `PerPage: int` (max 200), `IncludeArchived: bool?` | `IReadOnlyList<M.ProductResponse>`, required `Product (product): M.Product`. Optional `Handle (handle)`, `Name (name)`, `Description (description)`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | A `E.ListProductsForProductFamilyError.TryGetString` (404), raw fallback. Page numbers until a short page. | `map/operations/ProductFamilies.md` and its request record |
| `Sites.ReadSite(…)` | No request record | `M.SiteResponse.Site (site): M.Site` required, `Id (id): int?`, `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?` | B `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. Single record. | `map/operations/Sites.md` and `Models/Site.cs` |
| `Customers.ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, …)` | `Reference: string` required | `M.CustomerResponse.Customer (customer): M.Customer` required, `Id (id): int?`, `Reference (reference): string?` | B RawError, handle 404 as a lookup miss. Single record. | `map/operations/Customers.md`, `Api/Customers.cs` |
| `Customers.CreateCustomer(R.Customers.CreateCustomerOperationRequest request, …)` | `Body: M.CreateCustomerRequest?`; `Customer (customer): M.CreateCustomer` required. Required strings `FirstName (first_name)`, `LastName (last_name)`, `Email (email)`. Optional `Reference (reference): string?` is unique by the operation's remarks. Address, tax and organization fields are omitted. | Same customer envelope as lookup | A `E.CreateCustomerError.TryGetCustomerErrorResponseModel` (422, `M.CustomerErrorResponseModel`), raw fallback. Single record. | `map/operations/Customers.md`, `Api/Customers.cs` |
| `Subscriptions.FindSubscription(R.Subscriptions.FindSubscriptionRequest request, …)` | `Reference: string?`, always supplied | `M.SubscriptionResponse.Subscription (subscription): M.Subscription?`; optional `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): M.Customer?`, `Product (product): M.Product?`, `State (state): Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`. | A `E.FindSubscriptionError.TryGetNoContent` (404, RawError), raw fallback. Single record. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs` |
| `Subscriptions.CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, …)` | `Body: M.CreateSubscriptionRequest?`; `Subscription (subscription): M.CreateSubscription` required. Set `ProductHandle (product_handle): string?` and `CustomerId (customer_id): int?` to meet alternate required field rules, plus `Reference (reference): string?` and `PaymentCollectionMethod (payment_collection_method): Enums.CollectionMethod?`. Omit alternative product/customer fields, payment details, components and price overrides. | Same subscription envelope as lookup | A `E.CreateSubscriptionError.TryGetErrorListResponseModel` (422, `M.ErrorListResponseModel`), raw fallback. Single record. | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs` |
| `Customers.ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, …)` | `CustomerId: int` required | `IReadOnlyList<M.SubscriptionResponse>`, same subscription fields | B RawError. Returns all subscriptions for the customer. | `map/operations/Customers.md`, `Api/Customers.cs` |

The SDK enums are open strings under `MaxioAdvancedBilling.Models.Enums`. Intervals are `Day` (`day`) and `Month` (`month`). Use `CollectionMethod.Remittance` (`remittance`) for Relationship Invoicing and `CollectionMethod.Invoice` (`invoice`) for legacy Statements. Enrollment briefly rechecks `SubscriptionState.Pending` (`pending`) and `Assessing` (`assessing`). `FailedToCreate` (`failed_to_create`) indicates failed signup. `Active` (`active`) and `Trialing` (`trialing`) can use the current period end when the next assessment date is absent. Future states pass through as sent.

Construct `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` once over a named factory client. Select `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` and configure `options.Server.Production.Us.Site` or `BaseUrl`. The Production group US template is `https://{site}.chargify.com`. Supply `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with the API key as username and the protocol password `x`. The Ebb group is outside this flow. Source is `sdk-map.md` and `dotnet-client-initialization`.

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A submitted plan handle belongs to the available products in the configured family. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBilling.SubscribeAsync` before either write |
| A subscription write uses the current JWT account's referenced Maxio customer. | `CreateSubscription` ← `ReadCustomerByReference` or `CreateCustomer` | `SubscriptionBilling.SubscribeAsync` |
| The payment collection method matches the site's invoicing architecture. | `CreateSubscription` ← `ReadSite` | `SubscriptionBilling.SubscribeAsync` before either write |

## Trap notes

- Client and credentials. Server-node selection and secret lifetime can point requests at the wrong site. MUST load `dotnet-client-initialization` and `dotnet-authentication`.
- Contract and mapping. Nested envelopes and open enums can hide missing required billing details. MUST load `dotnet-calling-endpoints` and `dotnet-models`.
- Failure and reconciliation. A failed response can follow a committed write. MUST load `dotnet-error-handling` and `dotnet-configuration-resilience`.
- Verification. The SDK transport seam exercises request serialization and dropped responses. MUST load `dotnet-testing`.

## Required reading

- `maxio-advanced-billing:dotnet-client-initialization` · SDK DI
- `maxio-advanced-billing:dotnet-authentication` · Basic auth
- `maxio-advanced-billing:dotnet-calling-endpoints` · SDK requests
- `maxio-advanced-billing:dotnet-models` · SDK envelopes and open enums
- `maxio-advanced-billing:dotnet-error-handling` · API boundary
- `maxio-advanced-billing:dotnet-configuration-resilience` · Deadline, retry and reconciliation
- `maxio-advanced-billing:dotnet-testing` · Failure injection

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credentials and rotation | Bind the four `Maxio:` settings. An absent section leaves billing disabled. Partial configuration fails startup. The singleton captures settings and rotation requires a restart. |
| Timeout | Use a shared 35-second deadline and 6-second SDK attempts. |
| Retries | Allow one read retry. Set zero retries on each write. |
| Idempotency | Derive references from Identity user ID, and from user ID, family and plan handle for enrollment. The customer reference is unique per site. Subscription reference uniqueness at the provider is unverified, so enforce it in the local database. No caller key is required. |
| Observability and sensitivity | Log failure type, HTTP status, operation, app trace ID and write reference when available. These error models carry no documented provider correlation ID. Disable SDK logging and suppress the transport logger. Requests contain customer email and the HTTP header carries credentials. |
| Environment | Use the sandbox site supplied for verification. Any deployment can supply a different site and catalog via configuration. BaseUrl overrides the SDK node verbatim. |
| Duplicate prevention | Claim before each provider write using a primary key in the existing database. |
| Partial lists | A catalog beyond the page ceiling yields an explicit upstream error, without a partial success. |
| Unknown outcomes | Read by reference immediately and on subsequent requests. Keep an unresolved claim when the provider has not confirmed a result. |
| Missing local records | Reads start with provider references derived from the Identity account. A missing claim does not affect an account read. |

### Duplicate claims

| Write | Store | Rejection | Catch | Code |
| --- | --- | --- | --- | --- |
| Create customer | Catalog database, site ID and customer reference | Primary key collision | `BillingWriteClaims.TryClaimAsync` confirms the competing claim after the save exception | `BillingWriteClaims.TryClaimAsync` → `SubscriptionBilling.SubscribeAsync` customer create |
| Create subscription | Catalog database, site ID and subscription reference | Primary key collision | `BillingWriteClaims.TryClaimAsync` confirms the competing claim after the save exception | `BillingWriteClaims.TryClaimAsync` → `SubscriptionBilling.SubscribeAsync` subscription create |

### Paged reads

| Read | Cap | Caller outcome | Code |
| --- | --- | --- | --- |
| Plan catalog | 50 pages of up to 200 | HTTP 502 Problem Details if exhausted | `SubscriptionBilling.ReadAvailableProductsAsync` |

### Unknown outcomes

| Write | Read | Reference | Code | Test |
| --- | --- | --- | --- | --- |
| Create customer | `ReadCustomerByReference` | Account reference | `SubscriptionBilling.GetOrCreateAsync` reconciles via `FindCustomerAsync` | `SubscriptionFlowTests.RecoversBothWritesWhenConnectionsDropAfterCommit` |
| Create subscription | `FindSubscription` | Account, family and plan reference | `SubscriptionBilling.GetOrCreateAsync` reconciles via `FindSubscriptionAsync` | `SubscriptionFlowTests.RecoversBothWritesWhenConnectionsDropAfterCommit`, `SubscriptionFlowTests.DoesNotResendWriteWhileItsOutcomeIsUnknown` |

## Assumptions and blockers

- A shopper can enroll once per plan. Repeating enrollment returns the same record, including its current state. Cancellation and re-enrollment are outside this flow.
- The public API offers the configured family's cardless plans at their default prices. The account view reports plan-bearing subscriptions on the linked customer record.
- Identity supplies email and an account ID, with no first or last name fields. Maxio's required names use a generic shopper label.
- Production uses the existing SQL Server catalog database for durable claims. In-memory Identity and claims are scoped to a single development run.
- Billing resolves the Identity ID from the signed JWT. A configured Production host requires a private JWT signing key.
