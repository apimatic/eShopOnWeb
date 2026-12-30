# Maxio Advanced Billing integration plan

## Scope and sequence

| Step | Operations and application entry point |
| --- | --- |
| 1 | Register the bundled client in PublicApi, which already composes infrastructure services in `src/PublicApi/Program.cs`. |
| 2 | List eligible products using `ListProductsForProductFamily` and price currency using `ReadSite`. Follow the route and Swagger conventions in `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`. |
| 3 | Enroll using `ReadCustomerByReference`, `CreateCustomer`, `FindSubscription`, and `CreateSubscription`. Define the write claims on the EF Identity store in `src/Infrastructure/Identity/AppIdentityDbContext.cs`. |
| 4 | Read current account subscriptions using `ReadCustomerByReference` and `ListCustomerSubscriptions`. |
| 5 | Verify JWT authorization, validation, concurrent enrollment and recovery with the real SDK transport and the assigned sandbox. Use the test host pattern in `tests/PublicApiIntegrationTests/ProgramTest.cs`. |

## CONTRACT SHEET

Warning: Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Warning: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All paths below are relative to the plugin's `sdk/dotnet/`. The signature convention across rows is `(request where present, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` with a `System.Threading.Tasks.Task<T>` return.

| Client property and method | Request record and used members | Body fields | Response read | Errors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest. ProductFamilyId: required string (handle prefixed by `handle:`), Page: int = 1, PerPage: int = 20 (maximum 200), IncludeArchived: optional bool?. Omit date filters, Filter, Include. | None | IReadOnlyList of MaxioAdvancedBilling.Models.ProductResponse. Product (product): required MaxioAdvancedBilling.Models.Product. Handle, Name, Description: string?, PriceInCents: long?, Interval: int?, IntervalUnit: MaxioAdvancedBilling.Models.Enums.IntervalUnit?, ArchivedAt: DateTimeOffset?, RequireCreditCard: bool?. | A. MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError.TryGetString (404) and TryGetRawError (fallback). | Explicit page and page size, stop at short page. | map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs, Api/ProductFamilies.cs, Models/ProductResponse.cs, Models/Product.cs |
| Sites.ReadSite | No request record | None | MaxioAdvancedBilling.Models.SiteResponse.Site (site): required MaxioAdvancedBilling.Models.Site. Id (id): int?, Currency (currency): string?, Test (test): bool?. | B. MaxioAdvancedBilling.Core.ErrorResponse.RawError. | None | map/operations/Sites.md, Api/Sites.cs, Models/SiteResponse.cs, Models/Site.cs |
| Customers.ReadCustomerByReference | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: required string | None | MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): required MaxioAdvancedBilling.Models.Customer. Id (id): int?, Reference (reference): string?. | B. MaxioAdvancedBilling.Core.ErrorResponse.RawError. Treat 404 as absent. | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/ReadCustomerByReferenceRequest.cs, Models/CustomerResponse.cs, Models/Customer.cs |
| Customers.CreateCustomer | MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: optional MaxioAdvancedBilling.Models.CreateCustomerRequest | Customer (customer): required MaxioAdvancedBilling.Models.CreateCustomer. FirstName (first_name), LastName (last_name), Email (email): required string. Reference (reference): optional string, supplied for reconciliation. Omit contact, address, organization, hierarchy, branding, tax and locale inputs. | MaxioAdvancedBilling.Models.CustomerResponse as above. | A. MaxioAdvancedBilling.Errors.CreateCustomerError.TryGetCustomerErrorResponseModel (422, MaxioAdvancedBilling.Models.CustomerErrorResponseModel) and TryGetRawError (fallback). | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/CreateCustomerOperationRequest.cs, Models/CreateCustomerRequest.cs, Models/CreateCustomer.cs, Models/CustomerErrorResponseModel.cs |
| Subscriptions.FindSubscription | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: optional string, supplied for lookup | None | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): optional MaxioAdvancedBilling.Models.Subscription. Id: int?, Reference and Currency: string?, State: MaxioAdvancedBilling.Models.Enums.SubscriptionState?, NextAssessmentAt: DateTimeOffset?, ProductPriceInCents: long?, Customer: MaxioAdvancedBilling.Models.Customer?, Product: MaxioAdvancedBilling.Models.Product?. | A. MaxioAdvancedBilling.Errors.FindSubscriptionError.TryGetNoContent (404, MaxioAdvancedBilling.Core.ErrorResponse.RawError) and TryGetRawError (fallback). | None | map/operations/Subscriptions.md, Api/Subscriptions.cs, Requests/Subscriptions/FindSubscriptionRequest.cs, Models/SubscriptionResponse.cs, Models/Subscription.cs |
| Subscriptions.CreateSubscription | MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: optional MaxioAdvancedBilling.Models.CreateSubscriptionRequest | Subscription (subscription): required MaxioAdvancedBilling.Models.CreateSubscription. ProductHandle (product_handle): optional string and alternative to ProductId. CustomerId (customer_id): optional int? and alternative to CustomerReference or CustomerAttributes. Reference (reference): optional string, supplied for reconciliation. PaymentCollectionMethod (payment_collection_method): optional MaxioAdvancedBilling.Models.Enums.CollectionMethod?, supplied for invoice collection. Product price point, payment profile, card, bank, billing dates and overrides omitted. | MaxioAdvancedBilling.Models.SubscriptionResponse as above. | A. MaxioAdvancedBilling.Errors.CreateSubscriptionError.TryGetErrorListResponseModel (422, MaxioAdvancedBilling.Models.ErrorListResponseModel) and TryGetRawError (fallback). | None | map/operations/Subscriptions.md, Api/Subscriptions.cs, Requests/Subscriptions/CreateSubscriptionOperationRequest.cs, Models/CreateSubscriptionRequest.cs, Models/CreateSubscription.cs, Models/ErrorListResponseModel.cs |
| Customers.ListCustomerSubscriptions | MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: required int | None | IReadOnlyList of MaxioAdvancedBilling.Models.SubscriptionResponse as above, with provider-owned current subscription terms. | B. MaxioAdvancedBilling.Core.ErrorResponse.RawError. | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/ListCustomerSubscriptionsRequest.cs, Models/SubscriptionResponse.cs |

| Enum | Wire values and usage | Source |
| --- | --- | --- |
| MaxioAdvancedBilling.Models.Enums.IntervalUnit | Day = day, Month = month. Project the provider's open value. | Models/Enums/IntervalUnit.cs |
| MaxioAdvancedBilling.Models.Enums.SubscriptionState | pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup. Project the provider's open value. | Models/Enums/SubscriptionState.cs |
| MaxioAdvancedBilling.Servers.ServerEnvironment | Us by default, also Eu. | sdk-map.md Servers & auth |

Construct the singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient` with a named factory HTTP client and `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`. `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` uses API key as username and `x` as password. All operations resolve through Production. Its Us and Eu nodes default to `https://{site}.chargify.com` and `https://{site}.ebilling.maxio.com`. Ebb's Us and Eu nodes use `https://events.chargify.com/{site}` and are outside this flow. Use `Server.Production.Us.Site` for the default site and `Server.Production.Us.BaseUrl` for a configured override. Source: sdk-map.md Servers & auth.

`CreateSubscription.PaymentCollectionMethod` (payment_collection_method) is an optional `MaxioAdvancedBilling.Models.Enums.CollectionMethod?`. Use `Remittance` (remittance) for Relationship Invoicing and `Invoice` (invoice) for legacy Statements Architecture. The other generated values are `Automatic` (automatic) and `Prepaid` (prepaid). `Site.RelationshipInvoicingEnabled` (relationship_invoicing_enabled) is a nullable bool. Live traffic verified that invoice collection on the sandbox avoids reliance on its automatic collection default. Source: Models/CreateSubscription.cs, Models/Enums/CollectionMethod.cs, Models/Site.cs.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The requested plan must be a subscribable product returned from the configured family. | CreateSubscription ← ListProductsForProductFamily | SubscribeAsync validates against the same filtered catalog as GET before any write. |
| A customer association comes from the authenticated user's deterministic reference. | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference / CreateCustomer | Billing service verifies the reference against the returned customer before using its ID. |

## Trap notes

- Client construction and lifetime affect service resource use. MUST load dotnet-client-initialization
- Missing credentials can fail at request time. MUST load dotnet-authentication
- Operation inputs and body wrappers differ across controllers. MUST load dotnet-calling-endpoints
- Open enums and optional fields must map safely to public DTOs. MUST load dotnet-models
- Error decoding may fail even after receiving a status. MUST load dotnet-error-handling
- Attempt limits, POST retries, server overrides and page limits affect correctness. MUST load dotnet-configuration-resilience
- Transport mocks must operate at the SDK's supported seam. MUST load dotnet-testing

## REQUIRED READING

| Skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-client-initialization | Registration |
| maxio-advanced-billing:dotnet-authentication | Credentials |
| maxio-advanced-billing:dotnet-calling-endpoints | Operations |
| maxio-advanced-billing:dotnet-models | Projection |
| maxio-advanced-billing:dotnet-error-handling | Boundary and recovery |
| maxio-advanced-billing:dotnet-configuration-resilience | Transport and paging |
| maxio-advanced-billing:dotnet-testing | Transport assertions |

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind the four Maxio settings from configuration. Reject incomplete configuration at startup. With the section absent, preserve the existing app with billing unavailable. |
| Secret sourcing and rotation | Import provided values to user-secrets outside the repository. Read options once per process and rotate by restarting. |
| Total timeout budget | 25-second linked request budget, including retries, paging and reconciliation. SDK caps each attempt at four seconds. |
| Retries | One retry on reads. Override MaxRetries to zero on both creates. |
| Idempotency | Both POST records lack a caller-provided idempotency key. Claim before sending and reconcile by the deterministic references. |
| Observability | Log upstream status and exception category with application trace ID. Neither error shape used here specifies a correlation ID. |
| Sensitive data | Explicit no-op SDK logger and body logging disabled. Both writes send JSON, without sensitive form keys. |
| Environment selection | Only Production Us node is used. Sandbox is the supplied test site, and Development verifies the site flag before writes. |
| Duplicate prevention | The Identity store primary key makes a simultaneous claim fail before the write. |
| Partial results | Bound catalog reads to 10 pages of 200. Fail the request if the cap is reached without seeing the last page. Account listing has no paging input. |
| Unknown outcomes | On a lost or malformed response or ambiguous HTTP status, look up the deterministic reference. Hold unresolved claims for later reconciliation. |
| Missing local records | Every read goes to Maxio by customer reference. Enrollment also looks up a subscription by reference directly. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity store by site ID and user reference | EF primary key | BillingWriteClaims.TryAcquireAsync | BillingService.RunCreateAsync claims, sends, then records the provider ID. |
| CreateSubscription | Identity store by site ID and user/plan reference | EF primary key | BillingWriteClaims.TryAcquireAsync | BillingService.RunCreateAsync claims, sends, then records the provider ID. |

### PAGED READS

| Read | Cap | Response at the cap | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | Ten pages of 200 products | HTTP 502 problem response if the final fetched page is full | BillingService.ListPlansAsync and BillingEndpoint.RunAsync |

### UNKNOWN OUTCOMES

| Write | Reconciliation | Reference | Where in the code | Test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Deterministic Identity account reference | BillingService.RunCreateAsync invokes FindCustomerAsync, then completes the claim when the record appears. | ReconcilesBothWritesWhenMaxioCommitsBeforeTheConnectionDrops |
| CreateSubscription | FindSubscription | Deterministic account and plan reference | BillingService.RunCreateAsync invokes FindSubscriptionAsync, then completes the claim when the record appears. | ReconcilesBothWritesWhenMaxioCommitsBeforeTheConnectionDrops |

## Assumptions and blockers

- One enrollment per Identity account and plan. A different plan can be enrolled independently. A terminal subscription under the same reference is returned as provider history.
- The Identity user ID provides the stable account identity. In-memory account IDs and write claims last for one host run.
- The app stores no payment details. A Maxio site can supply only plans this no-card flow can enroll.
- A malformed provider response remains possible. Validate identifiers and ownership before treating a write as confirmed.
