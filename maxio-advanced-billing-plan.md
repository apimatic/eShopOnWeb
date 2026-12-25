# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Resolve the configured product family by the stable family handle with `ProductFamilies.ListProductsForProductFamily`; page through its products under a hard cap. `GET /api/subscription-plans` returns product handle, name, recurring price in cents, interval and interval unit.
2. Resolve the caller from the authenticated JWT, read or create the caller's Maxio customer, then validate the submitted plan handle against the family product list before enrolling. `POST /api/subscriptions` uses `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Subscriptions.FindSubscription`, `Subscriptions.CreateSubscription`, and `ProductFamilies.ListProductsForProductFamily`.
3. Read the caller's Maxio customer by stable reference and list that customer's subscriptions. `GET /api/my-subscriptions` uses `Customers.ReadCustomerByReference` and `Customers.ListCustomerSubscriptions`.
4. Persist customer and per-user/per-plan write claims in the existing identity database. Add EF mappings and a SQL migration; the configured in-memory provider keeps claims only for the current process as the task describes.
5. Add Maxio configuration validation, SDK client registration, JWT authorization on all three routes, provider error translation, and a bounded request deadline. Build the solution and exercise the endpoints against the provided sandbox.

## 2. CONTRACT SHEET

⚠ These signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none); build it with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation · source | Method signature · request record | Request/body fields the app supplies | Response envelope and fields read | Error · pagination |
|---|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` · `map/operations/ProductFamilies.md` | `System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> MaxioAdvancedBilling.Api.ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `ProductFamilyId: string, required` (request docs allow an ID or `handle:` plus family handle); `Page: int = 1`; `PerPage: int = 20` (maximum 200); `IncludeArchived: bool?`. App sets `ProductFamilyId = "handle:" + Maxio:ProductFamilyHandle`, `Page`, `PerPage = 200`, and `IncludeArchived = false`. | Each `MaxioAdvancedBilling.Models.ProductResponse.Product (product): MaxioAdvancedBilling.Models.Product`; read `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, and `ArchivedAt (archived_at): System.DateTimeOffset?`. `MaxioAdvancedBilling.Models.Enums.IntervalUnit.Value` is the wire value. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` for 404, inherited `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. Plain list, no SDK pager; the app manually requests pages with a 50-page cap and returns an HTTP failure rather than a silently truncated list. |
| `Customers.ReadCustomerByReference` · `map/operations/Customers.md` | `System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.CustomerResponse> MaxioAdvancedBilling.Api.Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `Reference: string, required`; app derives it only from the authenticated eShop user ID. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer`; read `Id (id): int?` and `Reference (reference): string?`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsString()`, `ReadAsBytes()`, `ReadAsJson<T>()`. No pagination. |
| `Customers.CreateCustomer` · `map/operations/Customers.md` | `System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.CustomerResponse> MaxioAdvancedBilling.Api.Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | Request `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`; nested `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer` is required. App sets required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`, and `Reference (reference): string?` to the stable app reference. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer`; read `Id` and `Reference`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` for 422, inherited raw fallback. No pagination. |
| `Customers.ListCustomerSubscriptions` · `map/operations/Customers.md` | `System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> MaxioAdvancedBilling.Api.Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `CustomerId: int, required`; taken from the customer found by the authenticated user's reference. | Each `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`; read `Id (id): int?`, `Reference (reference): string?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?` (documented as the recurring amount currently subscribed), `CurrentPeriodEndsAt (current_period_ends_at): System.DateTimeOffset?` (next regularly scheduled attempted charge), `Currency (currency): string?`, and nested product `Handle`/`Name`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; raw accessors above. No pagination. |
| `Subscriptions.FindSubscription` · `map/operations/Subscriptions.md` | `System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.SubscriptionResponse> MaxioAdvancedBilling.Api.Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `Reference: string?`; app supplies a stable per-user/per-plan reference. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription`; same account fields as `ListCustomerSubscriptions`. | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` for 404 and inherited raw fallback. No pagination. |
| `Subscriptions.CreateSubscription` · `map/operations/Subscriptions.md` | `System.Threading.Tasks.Task<MaxioAdvancedBilling.Models.SubscriptionResponse> MaxioAdvancedBilling.Api.Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | Request `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; nested `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription` is required. Though its members are optional in the generated model, its documented acceptance semantics require either `ProductHandle` or `ProductId` and either `CustomerId`, `CustomerReference`, or customer attributes. App supplies `ProductHandle: string?`, `CustomerId: int?`, and `Reference: string?`; it does not accept customer IDs from the caller or use re-seedable numeric product IDs. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription`; read provider ID/reference, product name/handle, state, `ProductPriceInCents (product_price_in_cents): long?`, currency, and `CurrentPeriodEndsAt (current_period_ends_at): System.DateTimeOffset?` as above. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` for 422 and inherited raw fallback. No pagination. |

**CROSS-OPERATION INVARIANTS**

| Invariant | Operations | Enforced where |
|---|---|---|
| A requested plan handle must be one of the products returned for the configured family. | `Subscriptions.CreateSubscription` ← `ProductFamilies.ListProductsForProductFamily` | Before `CreateSubscription`, `SubscribeAsync` compares the request's exact handle with the currently listed, non-archived family handles. |
| The customer ID used for subscription creation must belong to the authenticated eShop identity. | `Subscriptions.CreateSubscription` ← `Customers.ReadCustomerByReference` / `Customers.CreateCustomer` | `SubscribeAsync` resolves the customer from the server-derived user reference; no customer ID is accepted in the HTTP body. |

**Enum value table:**

| Enum | Values needed by the integration | Use |
|---|---|---|
| None | No request enum is constructed. The response fields MaxioAdvancedBilling.Models.Enums.IntervalUnit and MaxioAdvancedBilling.Models.Enums.SubscriptionState are returned using .Value; unknown wire values remain intact. | dotnet-models |

**Client/auth/server facts:** `MaxioAdvancedBilling.MaxioAdvancedBillingClient(System.Net.Http.HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)` is singleton-lived. Operations use HTTP Basic `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth` with the API key as username and `x` as password. All scoped operations use server group `Production`; its US template is `https://{site}.chargify.com`, with `options.Server.Production.Us.Site` set from `Maxio:Subdomain`. The `MAXIO_ENVIRONMENT` root key selects `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` or `.Eu`. When `Maxio:BaseUrl` is nonblank it replaces the selected Production base URL verbatim. `Ebb` is not used. All operations have throwing and `…AsResult` forms; implementation uses throwing forms and catches typed errors plus the SDK's deserialization and transport exceptions.

## 3. Trap notes

- Client construction captures the options and credential once; a disposed or per-request client changes connection pooling and logging behavior. MUST load `maxio-advanced-billing:dotnet-client-initialization`.
- A blank half of Basic auth can look like a configured option but fail on the first provider call. MUST load `maxio-advanced-billing:dotnet-authentication`.
- Request records and body envelopes are different types, and SDK call arguments include request options before cancellation. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`.
- Subscription state and interval units are open enums; treating them as a closed C# enum can drop values returned by Maxio. MUST load `maxio-advanced-billing:dotnet-models`.
- A malformed or drifted 2xx or error body can escape a catch ladder that only handles the operation's typed `ApiException<TError>`. MUST load `maxio-advanced-billing:dotnet-error-handling`.
- A POST can be resent on selected status codes even when transport failures are not retried, and the SDK timeout bounds an attempt rather than the whole HTTP request. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.
- SDK test doubles observe serialized paths, headers, bodies and retries only through the supplied `HttpClient` transport. MUST load `maxio-advanced-billing:dotnet-testing`.

## 4. REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` · singleton client, HttpClient and server setup.
- `maxio-advanced-billing:dotnet-authentication` · Basic auth wiring and fail-fast credential checks.
- `maxio-advanced-billing:dotnet-calling-endpoints` · SDK request records, bodies and calls.
- `maxio-advanced-billing:dotnet-models` · response enums, dates and nested model shapes.
- `maxio-advanced-billing:dotnet-error-handling` · typed errors and transport/deserialization failures.
- `maxio-advanced-billing:dotnet-configuration-resilience` · retries, timeouts, logging and pagination.
- `maxio-advanced-billing:dotnet-testing` · build and endpoint verification.

⚠ A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optional `Maxio:BaseUrl` from `IConfiguration`; validate every required string for nonblank and validate a supplied base URL at host startup. The API key is the Basic username and password is `x`. |
| 2 | Secret sourcing & rotation | Local development uses PublicApi .NET user-secrets; deployment uses the normal configuration providers. The singleton registration reads/builds options once on first resolution and captures them; rotate the API key by restarting the process. |
| 3 | Total timeout budget | Set SDK per-attempt timeout to 5 seconds, one retry for reads, and a 30-second linked deadline for each incoming billing endpoint request. Writes use per-call `MaxRetries = 0`. The deadline also caps retry delays and multi-call flows. |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` are POST writes with `MaxRetries = 0`. Only safe reads use the SDK's bounded GET retry policy. |
| 5 | Idempotency & ambiguous writes | Neither create request has a real idempotency-key member; the SDK-injected `Idempotency-Key` is not relied on. Customer and per-plan subscription references are deterministic SHA-256-derived identifiers that do not expose eShop user IDs. The app claims a primary-key row before each write. On an unknown write outcome it re-reads by reference; it keeps a pending claim if no provider result can yet be established and never blindly repeats the POST. |
| 6 | Observability | Use the host `ILoggerFactory` explicitly and keep SDK request-body logging off. Log local trace ID, operation, HTTP status and exception category, never emails, request bodies or raw provider errors. The generated error shapes in scope do not declare a typed provider correlation ID; no provider error body correlation ID is extracted or logged. |
| 7 | Sensitive data | Customer creation carries first name, last name and email. Keep `Logging.LogRequestBody` false; use the host logger factory so the SDK's ambient log variable cannot enable body logging. Do not log customer/subscription bodies or raw error bodies. |
| 8 | Environment selection | All scoped calls use the `Production` group and the `Us` or `Eu` SDK environment selected by root `MAXIO_ENVIRONMENT`; no `Ebb` calls. Development/testing target the sandbox site selected by the configured subdomain. The default host is the SDK's US template; a supplied `Maxio:BaseUrl` is used verbatim for a different gateway/host. |
| 9 | Duplicate prevention under concurrency | Use primary keys in the EF identity database: user ID for the customer claim, and `(user ID, plan handle)` for the subscription claim. These keys are enforced by SQL in production and by the in-memory store's primary key during the requested local run. The duplicate insert is caught before any second SDK POST. |
| 10 | Partial results | `ListProductsForProductFamily` is manually paged at 200 products per page with a 50-page cap. At the cap, the endpoint fails with a provider-unavailable response and returns no partial list, so truncation cannot look complete. |
| 11 | Unknown outcomes | Customer POST: reconcile with `ReadCustomerByReference`, searching the deterministic customer reference. Subscription POST: reconcile with `FindSubscription`, searching the deterministic subscription reference. If the re-read cannot establish a result, keep the claim pending and return an unknown-outcome response without retrying the write. |

**DUPLICATE CLAIMS**

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `AppIdentityDbContext` customer-link primary key (`UserId`) | EF database primary-key violation | Claim insert exception path reloads the row and refuses the provider write | `SubscriptionBillingService.TryInsertCustomerClaimAsync` |
| `Subscriptions.CreateSubscription` | `AppIdentityDbContext` subscription-claim composite primary key (`UserId`, `PlanHandle`) | EF database primary-key violation | Claim insert exception path reloads the row and refuses the provider write | `SubscriptionBillingService.TryInsertSubscriptionClaimAsync` |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` | 50 calls of 200 products; stop on a short page | HTTP 503 failure at the cap, never a partial plan list | `SubscriptionBillingService.GetPlansCoreAsync` |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | SHA-256-derived customer reference | `SubscriptionBillingService.ReconcileCustomerOrUnknownAsync` | Ambiguous transport outcomes were not fault-injected. |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | SHA-256-derived user and plan reference | `SubscriptionBillingService.ReconcileSubscriptionOrUnknownAsync` | Ambiguous transport outcomes were not fault-injected. |

## 6. Assumptions & Blockers

- The supplied subdomain identifies the sandbox site; `MAXIO_ENVIRONMENT` identifies its US/EU region because the SDK exposes regional environments rather than separate sandbox/live environment constants. `Maxio:BaseUrl` provides the mandated verbatim override point.
- eShop's `ApplicationUser` has no first/last-name properties. Customer creation uses fixed `eShop` / `Shopper` values for Maxio's required name fields and the account email; no user name is misrepresented as a person's legal name.
- The task permits the in-memory store to lose identity-to-Maxio links on process restart. Production uses the existing SQL identity store and its primary-key constraints/migration.
- No SDK contract blocker found. The given seeded plans do not require payment method capture; no payment profile fields are sent.

## 7. Verification record

- `dotnet build eShopOnWeb.sln` succeeded with existing package-source, vulnerability, and analyzer warnings.
- Live sandbox smoke test returned 401 for anonymous subscription routes, listed the configured family plans, created an active `eshop-pro` subscription using invoice collection without a payment profile, returned the same subscription on a repeated POST, and listed it once from `GET /api/my-subscriptions`.
- Invalid plan handles returned 400. The in-memory claim mapping was verified within the same process; it resets on restart as the task notes.
- `dotnet test tests/PublicApiIntegrationTests` could not start its net8 test host because the installed Maxio SDK dependency requires `Microsoft.Extensions.DependencyInjection.Abstractions` 10.0.0 while that test output selects 8.0.0. The live HTTP smoke test exercised the new endpoints directly.

## 8. Source labels

- `ProductFamilies.ListProductsForProductFamily`, its request, and product response: `map/operations/ProductFamilies.md`, `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `src/MaxioAdvancedBilling/Models/ProductResponse.cs`, `src/MaxioAdvancedBilling/Models/Product.cs`.
- Customer create/read/list: `map/operations/Customers.md`, `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`, `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`, `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`, `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`, `src/MaxioAdvancedBilling/Models/Customer.cs`, `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs`, `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs`.
- Subscription create/reconcile: `map/operations/Subscriptions.md`, `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`, `src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs`, `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs`, `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs`.
- Client, server, auth and error contracts: `sdk-map.md`, `src/MaxioAdvancedBilling/MaxioAdvancedBillingClient.cs`, `src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs`, `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs`, `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs`, `src/MaxioAdvancedBilling/Core/Authentication/Basic/BasicAuthCredentials.cs`, `src/MaxioAdvancedBilling/Core/Exceptions/ResponseDeserializationException.cs`.
- API route and request semantics: `src/MaxioAdvancedBilling/Api/ProductFamilies.cs`, `src/MaxioAdvancedBilling/Api/Customers.cs`, `src/MaxioAdvancedBilling/Api/Subscriptions.cs`; plan-specific and configuration choices above are `YOUR CALL — not in the map`.
