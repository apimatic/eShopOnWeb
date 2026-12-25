# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Add Maxio settings and a typed Maxio client registration for the Production server group. Set the site from Maxio:Subdomain, Basic auth from Maxio:ApiKey, and Maxio:BaseUrl only when present. Use the SDK operations below; do not create or seed provider catalog entities.
2. Implement GET /api/subscription-plans: resolve Maxio:ProductFamilyHandle with ListProductFamilies, then enumerate that family's products with ListProductsForProductFamily, using bounded manual pagination. Return product handles and current name/price/cadence.
3. Add app-owned customer and subscription claim records to AppIdentityDbContext. Claims are keyed by the current site and authenticated app user. Persist a customer reference equal to the app user's Identity ID and a deterministic site/user/plan subscription reference before outbound writes.
4. Implement POST /api/subscriptions: authenticate with JWT, take the user ID only from the token, validate the submitted plan handle against the live list of products for the configured family, acquire the user/site/plan claim, find-or-create the Maxio customer, and create the subscription by product handle/customer ID with invoice collection so the no-card sandbox plan does not attempt automatic collection. Reconcile uncertain writes by lookup before returning.
5. Implement GET /api/my-subscriptions: authenticate, resolve the caller's Maxio customer, use ListCustomerSubscriptions, and return Maxio's plan, price, state and next assessment date (falling back to current-period end). Never infer provider state from the local claim.
6. Document local sandbox configuration, credentials-to-user-secrets setup, startup, token acquisition and endpoint verification. Build and exercise the flows after implementation.

## 2. CONTRACT SHEET

The following signatures are generated code verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation / accessor | Signature; request record and members | Body model and fields used | Response envelope and fields read | Error | Source |
|---|---|---|---|---|
| client.ProductFamilies.ListProductFamilies | System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductFamilyResponse>> ListProductFamilies(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest: no required members. | none | System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductFamilyResponse>; each optional ProductFamily envelope has Id and Handle. Match the configured family handle exactly. | Case B MaxioAdvancedBilling.Core.ErrorResponse.RawError; StatusCode, ReadAsString(), ReadAsJson<T>(), ReadAsBytes(). No pagination. | map/operations/ProductFamilies.md |
| client.ProductFamilies.ListProductsForProductFamily | System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: ProductFamilyId: string, required; Page: int default 1; PerPage: int default 20, max 200. | none | System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>; required Product envelope. Read product Id, Handle, Name, PriceInCents, Interval, IntervalUnit, RequireCreditCard, and ProductPricePointHandle where present. The application lists only non-archived products. | Case A MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError; TryGetString(out string?) [404], fallback TryGetRawError. Page/per_page pagination. | map/operations/ProductFamilies.md |
| client.Customers.ReadCustomerByReference | System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest: Reference: string, required. | none | MaxioAdvancedBilling.Models.CustomerResponse.Customer is required; read Id and Reference. The reference is the app user's Identity ID. | Case B MaxioAdvancedBilling.Core.ErrorResponse.RawError. | map/operations/Customers.md |
| client.Customers.CreateCustomer | System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: MaxioAdvancedBilling.Models.CreateCustomerRequest? is optional at operation level. | MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer: MaxioAdvancedBilling.Models.CreateCustomer, required; CreateCustomer.FirstName (first_name): string, required; LastName (last_name): string, required; Email (email): string, required; Reference (reference): string?. Populate names from the authenticated subscription request and email from the Identity user. | MaxioAdvancedBilling.Models.CustomerResponse.Customer required; read Id, Reference. | Case A MaxioAdvancedBilling.Errors.CreateCustomerError; TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?) [422], fallback TryGetRawError. | map/operations/Customers.md |
| client.Subscriptions.FindSubscription | System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string? (not marked required). | none | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription?; read Id, Reference, State, NextAssessmentAt, CurrentPeriodEndsAt, ProductPriceInCents, Product, and Currency. | Case A MaxioAdvancedBilling.Errors.FindSubscriptionError; TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?) [404], fallback TryGetRawError. Lookup by reference. | map/operations/Subscriptions.md |
| client.Subscriptions.CreateSubscription | System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest? is optional at operation level. | MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription: MaxioAdvancedBilling.Models.CreateSubscription, required; use ProductHandle (product_handle): string?, CustomerId (customer_id): int?, Reference (reference): string?, PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?. Product handle is required unless product ID is supplied; customer ID is required unless customer reference or attributes are supplied. Supply the validated handle, customer ID and persisted subscription reference; use CollectionMethod.Invoice so signup does not attempt automatic card collection. Leave payment-profile and card fields unset. | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription?; read Id, Reference, State, NextAssessmentAt, CurrentPeriodEndsAt, ProductPriceInCents, Product, and Currency. | Case A MaxioAdvancedBilling.Errors.CreateSubscriptionError; TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?) [422], fallback TryGetRawError. | map/operations/Subscriptions.md |
| client.Customers.ListCustomerSubscriptions | System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default). MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int, required. | none | System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>; each response has an optional Subscription envelope. Read the same state/price/period/product fields listed above. | Case B MaxioAdvancedBilling.Core.ErrorResponse.RawError. No pagination. | map/operations/Customers.md |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A submitted plan handle must be one of the products returned from the configured family. | CreateSubscription ← ListProductsForProductFamily after family resolution by ListProductFamilies | Before CreateSubscription; reject missing, archived, or unlisted handles. Pass only the server-resolved product handle. |


### Type sources

| Contract row | Map and declaring sources |
|---|---|
| ListProductFamilies | map/operations/ProductFamilies.md; src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductFamiliesRequest.cs; src/MaxioAdvancedBilling/Models/ProductFamilyResponse.cs; src/MaxioAdvancedBilling/Models/ProductFamily.cs |
| ListProductsForProductFamily | map/operations/ProductFamilies.md; src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; src/MaxioAdvancedBilling/Models/ProductResponse.cs; src/MaxioAdvancedBilling/Models/Product.cs; src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs; src/MaxioAdvancedBilling/Errors/ListProductsForProductFamilyError.cs |
| ReadCustomerByReference, CreateCustomer, ListCustomerSubscriptions | map/operations/Customers.md; src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs; src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs; src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs; src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs; src/MaxioAdvancedBilling/Models/CreateCustomer.cs; src/MaxioAdvancedBilling/Models/CustomerResponse.cs; src/MaxioAdvancedBilling/Models/Customer.cs; src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs; src/MaxioAdvancedBilling/Models/Subscription.cs; src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs; src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs |
| FindSubscription, CreateSubscription | map/operations/Subscriptions.md; src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs; src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs; src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs; src/MaxioAdvancedBilling/Models/CreateSubscription.cs; src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs; src/MaxioAdvancedBilling/Models/Subscription.cs; src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs; src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs; src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs; src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs; src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs |
### Enum and client facts

Required enum values, read from the declaring source files: MaxioAdvancedBilling.Models.Enums.IntervalUnit has Day (day) and Month (month). MaxioAdvancedBilling.Models.Enums.SubscriptionState has Pending (pending), FailedToCreate (failed_to_create), Trialing (trialing), Assessing (assessing), Active (active), SoftFailure (soft_failure), PastDue (past_due), Suspended (suspended), Canceled (canceled), Expired (expired), Paused (paused), Unpaid (unpaid), TrialEnded (trial_ended), OnHold (on_hold), and AwaitingSignup (awaiting_signup). Preserve unknown open-string values when serializing state.

- Client: MaxioAdvancedBilling.MaxioAdvancedBillingClient with MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions; the project reference points into this plugin installation and must be re-pointed for a machine with the plugin installed elsewhere; use a singleton HttpClient with Timeout = Timeout.InfiniteTimeSpan, and explicit SDK timeout/retry options.
- Auth: MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = Maxio:ApiKey, Password = "x" }. Maxio:ApiKey wins over the SDK environment lookup.
- Server: all operations are in Production; use MaxioAdvancedBilling.Servers.ServerEnvironment.Us for this sandbox site's US-hosted account. Set Server.Production.Us.Site = Maxio:Subdomain. If Maxio:BaseUrl is nonempty, use its value verbatim as Server.Production.Us.BaseUrl.
- SDK environment enum members are Us and Eu; there is no Sandbox environment. The supplied sandbox site/subdomain and sandbox API key select sandbox traffic. Do not use live credentials in development or verification.

### REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — singleton client and base URL.
- maxio-advanced-billing:dotnet-authentication — Basic authentication.
- maxio-advanced-billing:dotnet-calling-endpoints — generated requests and handles.
- maxio-advanced-billing:dotnet-models — envelopes and model fields.
- maxio-advanced-billing:dotnet-error-handling — typed errors and deserialization failures.
- maxio-advanced-billing:dotnet-configuration-resilience — retries, timeouts, logging, pagination.
- maxio-advanced-billing:dotnet-testing — HTTP handler stubs.
- A body that does not match its declared type — a drifted or malformed **2xx** response (a missing **required** member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 3. Trap notes

- Client lifetime, SDK options and BaseUrl override affect all calls; MUST load maxio-advanced-billing:dotnet-client-initialization and MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Basic auth maps the API key as the username and "x" as the password; a wrong credential reaches the provider as a 401; MUST load maxio-advanced-billing:dotnet-authentication.
- Product family and product IDs change on re-seed; using either as configuration or the caller's plan identifier can silently enroll the wrong product; MUST load maxio-advanced-billing:dotnet-calling-endpoints.
- Operation request records wrap JSON models, and the responses wrap payloads; reading the wrong level or inventing model field names breaks builds or returns empty fields; MUST load maxio-advanced-billing:dotnet-models.
- Customer/subscription POSTs have typed validation errors while lookups/list reads use RawError; flattening them loses useful status and correlation evidence; MUST load maxio-advanced-billing:dotnet-error-handling.
- Product listing has manual page-number pagination and no total or SDK paging helper; truncating can hide a valid plan or accept an unlisted one; MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Create calls have no request-record idempotency key; the injected Idempotency-Key header is freshly generated and does not deduplicate; MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Customer JSON carries personal data, and SDK request body logging is verbatim when enabled; MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- SDK stubs must verify generated request bodies and recoverable write paths; MUST load maxio-advanced-billing:dotnet-testing.

## 4. Repository survey

| Pattern | Exemplar |
|---|---|
| PublicApi minimal endpoint registration and response mapping | src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs |
| PublicApi POST endpoint with JWT authorization | src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| PublicApi paging request/response pattern | src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs |
| PublicApi JWT token issuance and ClaimTypes.Name claim | src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs |
| PublicApi auth middleware/DI setup | src/PublicApi/Program.cs |
| Identity persistence extension point | src/Infrastructure/Identity/AppIdentityDbContext.cs |
| SQL Server vs in-memory database switch | src/Infrastructure/Dependencies.cs |
| User lookup and token creation | src/Infrastructure/Identity/IdentityTokenClaimService.cs |

Repo survey findings: PublicApi uses MinimalApi.Endpoint classes with IEndpoint, maps routes under api/, and registers them with app.MapEndpoints(). Existing catalog listing endpoints are anonymous; the new endpoints need explicit JWT authorization and UseAuthentication() before UseAuthorization(). IdentityTokenClaimService places the username in ClaimTypes.Name; use that token identity to resolve ApplicationUser.Id and never accept a user ID from the POST body. ApplicationUser has email but no name fields, so the subscription request must carry required first/last names. SQL Server is the normal durable provider; UseOnlyInMemoryDatabase=true is process-local.

## 5. Assumptions & Blockers

- Assumption: one active app-owned claim per site/user/product handle is sufficient to make a double-click on the same plan return the existing provisioning/subscription outcome. A user may still choose a different listed plan.
- Assumption: subscription request carries first/last name, while email and stable customer reference come from the Identity account. Caller identity is never request data.
- Assumption: the configured Maxio site is a sandbox site. SDK has only Us/Eu server environments; no SDK Sandbox selector exists.
- No provider catalog setup is needed. The app reads the current configured family and plans at request time and stores only references/IDs returned by Maxio.
- No blocker for production persistence: the app has a SQL-backed Identity context. The requested UseOnlyInMemoryDatabase=true local run loses the mapping at process restart, as the environment brief states.

## 6. DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| Create Maxio customer | `AppIdentityDbContext` customer mapping keyed by site subdomain and app user ID; first read an existing mapping, otherwise insert Provisioning before the call. | Pre-read stops sequential duplicates; a concurrent primary-key conflict can occur on Add/SaveChanges. | Catch `DbUpdateException`, `InvalidOperationException`, or `ArgumentException`; clear the tracker, read the winning mapping, and return/wait without another provider write. | `EnsureCustomerAsync`: `GetOrCreateCustomerClaimAsync` → `Customers.CreateCustomer`. |
| Create Maxio subscription | `AppIdentityDbContext` subscription mapping keyed by site subdomain, app user ID, and product handle; first read an existing mapping, otherwise persist a deterministic subscription reference and Provisioning before the call. | Pre-read stops sequential duplicates; a concurrent primary-key conflict can occur on Add/SaveChanges. | Catch `DbUpdateException`, `InvalidOperationException`, or `ArgumentException`; clear the tracker, read the winning mapping, and return the existing result or 202 without another provider write. | `CreateOrRecoverSubscriptionAsync`: `GetOrCreateSubscriptionClaimAsync` → `Subscriptions.CreateSubscription`. |

Every claim follows claim → SDK call → record provider result. Release only after a definite provider refusal; preserve and reconcile ambiguous outcomes.

## 7. PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProductsForProductFamily | Application cap: 10 pages × 200 products per page. Stop early on a short page. | `SubscriptionPlansResponse.IsTruncated`; `SubscribeCoreAsync` returns a service error at the cap so a missing plan is never mistakenly treated as invalid. | `LoadCatalogAsync` |

## 8. UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | `ApplicationUser.Id` stored as customer reference | `EnsureCustomerAsync` catches connection/timeouts; `ReconcileCustomerWriteAsync` looks up and records the provider ID; the worker sweeps Unknown claims. | `MaxioSubscriptionServiceTests.RepeatedSubscribeReconcilesLostCreateResponsesWithoutDuplicateWrites` drops the POST response after provider processing and asserts one customer POST. |
| CreateSubscription | FindSubscription | Deterministic site/user/plan reference sent in `CreateSubscription.Reference` | `CreateOrRecoverSubscriptionAsync` catches connection/timeouts; `ReconcileSubscriptionWriteAsync` looks up and records the provider ID; the worker sweeps Unknown claims. | `MaxioSubscriptionServiceTests.RepeatedSubscribeReconcilesLostCreateResponsesWithoutDuplicateWrites` drops the POST response after provider processing and asserts one subscription POST. |

## 9. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | `MaxioBillingOptions` binds the `Maxio` section and requires `ApiKey`, `Subdomain`, and `ProductFamilyHandle`; `ValidateOnStart` rejects missing or blank values. `BaseUrl` is optional. |
| 2 | Secret sourcing & rotation | Locally, `Maxio:ApiKey` comes from .NET user-secrets; production uses protected deployment configuration. The singleton SDK client resolves options once, on first resolution; rotating the key requires restarting PublicApi. |
| 3 | Total timeout budget | SDK `Timeout` is 10 seconds per attempt; reads allow two retries and writes allow none. A linked request token enforces a 60-second total budget across each public endpoint. |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` pass `RequestOptions.MaxRetries = 0`; read operations use a 10-second per-attempt timeout and at most two retries. |
| 5 | Idempotency & ambiguous writes | Neither create record has a real idempotency member; the SDK's generated `Idempotency-Key` is not used for deduplication. Customer creation uses the Identity ID reference; subscription creation uses a deterministic site/user/plan reference. Claims precede writes; uncertain outcomes are looked up and periodically swept. |
| 6 | Observability | Endpoint log scopes carry the HTTP request trace ID and authenticated app user ID; provider operation duration is Information and provider errors are Warning/Error with HTTP status. No provider request ID is extracted because the used SDK contract has no documented correlation field for these operations. |
| 7 | Sensitive data | Customer JSON includes names and email. SDK body logging stays off and `LoggerFactory` is assigned explicitly; application logs omit customer names, email, request bodies, API keys, and raw PII. Subscription validation errors contain no customer name/email fields. Form-body deny-list is N/A because writes are JSON. |
| 8 | Environment selection | All operations use the Production server group. `MAXIO_ENVIRONMENT` selects `Us` or `Eu`; sandbox site credentials keep development traffic in sandbox. Optional `Maxio:BaseUrl` overrides the chosen regional base URL verbatim. |
| 9 | Duplicate prevention under concurrency | Customer and subscription writes use composite-key claims in `AppIdentityDbContext`. SQL persistence survives restarts. The requested in-memory mode keeps claims only within one run. |
| 10 | Partial results | `GET /api/subscription-plans` returns `IsTruncated`; subscription validation cannot accept a missing handle if catalog enumeration hit its cap. |
| 11 | Unknown outcomes | Connection failures, timeouts, unreadable write responses, and transient statuses (`408`, `425`, `429`, `503`, and `5xx`) retain the claim and reconcile by reference before returning. A periodic worker repeats unknown lookups. |

## 10. Observability

Log request correlation ID and authenticated app user ID at Information level, provider call category and duration at Information, and provider status / ApiException status at Warning or Error. Include provider correlation/request ID from response headers or error payload only when surfaced by the documented SDK result/error path; never log API keys, request/response bodies, names, email, or raw PII. The local plan-list truncation is a Warning and is exposed as IsTruncated to callers.

## 11. Sensitive data

Customer creation sends first_name, last_name, email, and reference in JSON. Set SDK Logging.LogRequestBody = false and set Logging.LoggerFactory explicitly so MAXIO_ADVANCED_BILLING_LOG cannot unexpectedly enable body logging. These operations use JSON bodies, so form-body deny-list keys do not apply. Keep API credentials in user-secrets or environment configuration only.

## 12. Environment selection

| Deployment | SDK group / environment | Configuration |
|---|---|---|
| Development / verification | Production / Us | Sandbox credentials and site through Maxio:ApiKey and Maxio:Subdomain; optional Maxio:BaseUrl overrides the endpoint base verbatim. |
| Production | Production / Us or Eu only when the account is hosted in EU | Set the respective deployment's site-scoped credentials, subdomain and optional base URL through the same Maxio: keys. SDK has no Sandbox environment value; sandbox isolation comes from using the sandbox site and credentials. |

Only Production operations are in scope; Ebb is unused.

## 13. Build and verification

After each implementation step, build the solution. Then run PublicApi against UseOnlyInMemoryDatabase=true, obtain a JWT from /api/authenticate, verify anonymous requests are rejected, list plans and confirm the configured family/price values, subscribe twice to the same plan and confirm one Maxio subscription/customer, read /api/my-subscriptions and confirm price/state/next bill, then verify an unlisted handle fails before any write. Exercise ambiguous create outcomes with SDK-stubbed connection-failure tests. Use only the assigned application port block and stop the process after verification.

