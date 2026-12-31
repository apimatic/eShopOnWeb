# Maxio Advanced Billing integration plan

## Scope & sequence

1. Configure the plugin SDK client and add JWT-protected PublicApi endpoint classes following `AuthEndpoints/AuthenticateEndpoint.cs`.
2. Discover plans by family handle through ProductFamilies.ListProductsForProductFamily and use Sites.ReadSite for their pricing currency.
3. Resolve a customer through Customers.ReadCustomerByReference. Claim and call Customers.CreateCustomer only when lookup finds no customer.
4. Resolve a signup through Subscriptions.FindSubscription. Claim and call Subscriptions.CreateSubscription only for an offered plan.
5. Resolve the account via Customers.ReadCustomerByReference and Customers.ListCustomerSubscriptions.

## Contract sheet

Signatures are generated code, verbatim. An operation that takes input takes one request record, initialized with its own property names. An operation without input takes no record.
SDK types use their own source namespace. The prefixes in this table are aliases: `M` = `MaxioAdvancedBilling.Models`, `C/S` = `MaxioAdvancedBilling.Requests.Customers/Subscriptions`, `E` = `MaxioAdvancedBilling.Errors`, and `RequestOptions` = `MaxioAdvancedBilling.Core.RequestOptions`.

Every signature ends with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. Listed body and field declarations cover the members used.

| Controller and method | Request and body | Response | Error | Paging and source under sdk/dotnet |
| --- | --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest with required string ProductFamilyId (supports the `handle:` prefix), Page (int, 1), PerPage (int, 20, max 200), IncludeArchived (bool?) | IReadOnlyList<M.ProductResponse> wraps required Product (product). M.Product reads Handle (handle), Name (name), Description (description), ArchivedAt (archived_at), PriceInCents (price_in_cents), Interval (interval), IntervalUnit (interval_unit), RequireCreditCard (require_credit_card), ProductFamily (product_family). M.ProductFamily reads Handle (handle), ArchivedAt (archived_at). Fields are nullable. | A, E.ListProductsForProductFamilyError.TryGetString (404, string), TryGetRawError fallback | Page/per_page. map/operations/ProductFamilies.md and its named files |
| Sites.ReadSite | No input record | M.SiteResponse wraps required Site (site). M.Site.Currency (currency) is nullable string. M.Site.RelationshipInvoicingEnabled (relationship_invoicing_enabled) and M.Site.Test (test) are nullable bool. | B | None. map/operations/Sites.md and its named files |
| Customers.ReadCustomerByReference | C.ReadCustomerByReferenceRequest with required string Reference | M.CustomerResponse wraps required Customer (customer). M.Customer.Id (id) and Reference (reference) are nullable. | B. Treat HTTP 404 as absent. | None. map/operations/Customers.md and Api/Customers.cs |
| Customers.CreateCustomer | C.CreateCustomerOperationRequest with Body (M.CreateCustomerRequest?). Required Customer (customer) wraps M.CreateCustomer. Required strings FirstName (first_name), LastName (last_name), Email (email), optional string Reference (reference) | M.CustomerResponse as above | A, E.CreateCustomerError.TryGetCustomerErrorResponseModel (422, M.CustomerErrorResponseModel), TryGetRawError fallback | None. map/operations/Customers.md and its named files |
| Subscriptions.FindSubscription | S.FindSubscriptionRequest with string? Reference, supplied | M.SubscriptionResponse wraps nullable Subscription (subscription). M.Subscription reads Id (id), Reference (reference), Customer (customer), Product (product), State (state), CurrentPeriodEndsAt (current_period_ends_at), NextAssessmentAt (next_assessment_at), Currency (currency), all nullable. | A, E.FindSubscriptionError.TryGetNoContent (404, RawError), TryGetRawError fallback | None. map/operations/Subscriptions.md and its named files |
| Subscriptions.CreateSubscription | S.CreateSubscriptionOperationRequest with Body (M.CreateSubscriptionRequest?). Required Subscription (subscription) wraps M.CreateSubscription. Supply ProductHandle (product_handle, string?), CustomerId (customer_id, int?), Reference (reference, string?) and PaymentCollectionMethod (payment_collection_method, M.Enums.CollectionMethod?). Product and customer selectors have documented alternatives. Omit payment profiles, price override and import fields. | M.SubscriptionResponse as above | A, E.CreateSubscriptionError.TryGetErrorListResponseModel (422, M.ErrorListResponseModel), TryGetRawError fallback | None. map/operations/Subscriptions.md, Api/Subscriptions.cs and Models/CreateSubscription.cs |
| Customers.ListCustomerSubscriptions | C.ListCustomerSubscriptionsRequest with required int CustomerId | IReadOnlyList<M.SubscriptionResponse> for the supplied customer | B | None. map/operations/Customers.md and Api/Customers.cs |

Case B is `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`, with StatusCode and RawError.ReadAsBytes/ReadAsString/ReadAsJson. Case A adds the named typed accessors. The customer and subscription validation payloads expose errors and carry no documented correlation field.

`MaxioAdvancedBilling.Models.Enums.IntervalUnit` exposes Day (`day`) and Month (`month`). `MaxioAdvancedBilling.Models.Enums.SubscriptionState` exposes pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold and awaiting_signup. Both are open enums. Use Value for the wire string, including future values.

`MaxioAdvancedBilling.Models.Enums.CollectionMethod` exposes Automatic (`automatic`), Remittance (`remittance`), Prepaid (`prepaid`), and Invoice (`invoice`). Use Remittance when Sites.ReadSite indicates relationship invoicing and Invoice for legacy statements. The sandbox rejected automatic collection without a payment method.

`MaxioAdvancedBilling.MaxioAdvancedBillingClient` takes HttpClient and MaxioAdvancedBillingClientOptions and can be registered with AddMaxioAdvancedBillingClient. All calls use BasicAuthCredentials with API key as Username and `x` as Password. All use the Production server group. The SDK's Us default uses `https://{site}.chargify.com`; Eu uses `https://{site}.ebilling.maxio.com`. The Ebb group is outside this flow. Set Production.Us.Site or Production.Us.BaseUrl.

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested handle is a current cardless plan in the configured, unarchived family | CreateSubscription ← ListProductsForProductFamily | SubscribeAsync uses the same catalog selection as ListPlansAsync before creating a claim |
| Billing customer belongs to the signed-in Identity account | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | Billing derives the reference from the Identity ID and checks it on lookup |

## Trap notes

- Client setup owns the default HTTP lifetime and server-node choice. MUST load maxio-advanced-billing:dotnet-client-initialization.
- Empty credentials can defer a configuration fault to signup. MUST load maxio-advanced-billing:dotnet-authentication.
- Retry behavior can send a write twice. MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Request records and envelope types occupy different namespaces. MUST load maxio-advanced-billing:dotnet-calling-endpoints.
- Null and future state values must survive projection. MUST load maxio-advanced-billing:dotnet-models.
- Typed validation failures and unusable responses require different recovery. MUST load maxio-advanced-billing:dotnet-error-handling.
- Testing an ambiguous write requires a failure after the handler records it. MUST load maxio-advanced-billing:dotnet-testing.

## Required reading

- maxio-advanced-billing:dotnet-getting-started for SDK map provenance and write references.
- maxio-advanced-billing:dotnet-client-initialization for registration.
- maxio-advanced-billing:dotnet-authentication for Basic credentials and validation.
- maxio-advanced-billing:dotnet-configuration-resilience for retries, deadlines and paging.
- maxio-advanced-billing:dotnet-calling-endpoints for request and response records.
- maxio-advanced-billing:dotnet-models for enums, amounts and dates.
- maxio-advanced-billing:dotnet-error-handling for provider failures.
- maxio-advanced-billing:dotnet-testing for transport tests.

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Any Maxio configuration enables the integration and is validated at startup. A host without Maxio configuration can serve one-time commerce. Outside Development, a configured integration requires a private JWT signing key. |
| Secret sourcing & rotation | Bind Maxio configuration. Use development user-secrets or deployment configuration providers. Restart to rotate the singleton client's credentials. |
| Total timeout budget | 40 seconds per API request with a linked deadline. Bound each SDK attempt to 6 seconds. |
| Retry decision | One SDK retry per read and zero per write. |
| Idempotency | Neither create operation has a request-record key. Use a durable unique claim and deterministic references for reconciliation. |
| Observability | Log route-level status and ASP.NET trace ID. Log the stable claim key for ambiguous writes. No documented provider correlation field in these error models. |
| Sensitive data | Disable SDK body logging and assign NullLoggerFactory explicitly. SDK payloads carry customer contact data. No request is form encoded. |
| Environment | Use the configured sandbox subdomain for live testing. US Production group only. An explicit BaseUrl replaces the template. |
| Duplicate prevention | Use the identity database primary key and serialize same-customer writes inside a host. |
| Partial results | Return 503 if the catalog cannot be read completely within its cap or deadline. |
| Unknown outcomes | Reconcile inside the write and preserve unresolved claims for subsequent lookup. A definitive validation rejection can release its claim after lookup. |
| Missing local records | Read current records directly by remote customer and subscription reference. |

### Duplicate claims

| Write | Claim store | Duplicate guard | Caught where | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database BillingWriteClaims | Primary key and per-customer lock | TryAddAsync handles a SQL primary key collision | BillingWriteClaims.TryAddAsync → SubscriptionBilling.CreateCustomerAsync |
| CreateSubscription | Identity database BillingWriteClaims | Primary key and per-customer lock | TryAddAsync handles a SQL primary key collision | BillingWriteClaims.TryAddAsync → SubscriptionBilling.CreateSubscriptionAsync |

### Paged reads

| Read | Cap | What the caller sees if incomplete | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of up to 200 and the overall deadline | HTTP 503 with a Problem Details body | SubscriptionBilling.ReadCatalogAsync and BillingRequest.RunAsync |

### Unknown outcomes

| Write | Reconcile with | Reference | Where in code | Test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Stable hash of the account ID | SubscriptionBilling.GetOrCreateAsync calls FindCustomerAsync | LostCreateResponsesAreRecoveredByReference |
| CreateSubscription | FindSubscription | Stable hash of account, family and plan identity | SubscriptionBilling.GetOrCreateAsync calls FindSubscriptionAsync | LostCreateResponsesAreRecoveredByReference and UnresolvedWriteIsNeverReplayed |

## Assumptions & blockers

- Signup takes an explicit plan handle and grants one enrollment per account and plan. Repeat POSTs return the original subscription and its current state. Cancellation, re-enrollment and metered usage are outside the requested flow.
- The Identity model has no name fields. Supply neutral customer names and the account's email. Billing claims last only for the lifetime of the in-memory database in development.
- The SDK does not document the subscription reference as unique. The database claim prevents a duplicate write even when provider lookup is temporarily inconclusive.
- A missing item on the customer lookup returns 404, verified in the sandbox.

## Source labels

Operation rows cite SDK map pages and their declaring source files. Application decisions are recorded in the readiness and implementation tables.
