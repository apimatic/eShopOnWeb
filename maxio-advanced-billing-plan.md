# Maxio Advanced Billing integration plan — eShopOnWeb

## 1. Scope & sequence

| Step | Implementation and acceptance |
| --- | --- |
| 1. Client and store | PublicApi references the bundled SDK and hosts the gateway, coordination and worker; Infrastructure adds the `BillingWriteClaims` table to the existing Catalog store. |
| 2. Identity and discovery | Protect all three new PublicApi routes explicitly with JWT bearer. Add `sub` with the immutable Identity user ID to the existing shared token issuer, preserving existing name/role claims. Explicitly align bearer claim mapping and extract one validated subject (mapped to `ClaimTypes.NameIdentifier` if inbound mapping stays enabled); do not fall back to the mutable name claim. Resolve it through `UserManager<ApplicationUser>` for the user ID and current account email; reject missing/deleted/invalid identities and require re-authentication for old tokens without a subject. `GET /api/subscription-plans`: `Sites.ReadSite` verifies site/mode and supplies currency; `ProductFamilies.ListProductsForProductFamily` lists the configured family by handle. Return unarchived, eligible no-card products with a valid handle, name, price in integer cents, currency and cadence. No component enrollment, catalog creation, hard-coded product IDs/amounts, custom pricing, or payment UI. |
| 3. Enroll | Accept only `planHandle`. Check the same available offers before either create. Use the Identity email and a bounded display label for a new customer. Resolve and, if necessary, claim and create the customer, then the enrollment. Explicitly select cardless invoice collection by site architecture. Return `201` for a confirmed create, `200` for replay/recovery, `202` for pending enrollment, or `503` when the customer is still being verified and no enrollment was submitted. |
| 4. Recover and display | Read the caller’s managed subscriptions from Maxio and attach pending claim handles. The worker uses GET-only reconciliation for both writes. |


**Repo patterns — one exemplar each**

| Pattern | Exemplar |
| --- | --- |
| Discovered `IEndpoint` with explicit bearer authorization and route metadata | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Signed token claims from Identity | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| PublicApi credential-to-bearer endpoint | `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` |
| EF sets and configuration in the existing app store | `src/Infrastructure/Data/CatalogContext.cs` |
| InMemory vs SQL provider switch | `src/Infrastructure/Dependencies.cs` |
| Existing account/order experience to regression-test without editing | `src/Web/Controllers/OrderController.cs` |
| PublicApi MSTest integration assertions | `tests/PublicApiIntegrationTests/AuthEndpoints/AuthenticateEndpointTest.cs` |

## 2. CONTRACT SHEET

**WARNING: Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
**WARNING: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Generated signatures below are namespace-expanded, with parameter order/defaults unchanged. R = C# `required`; O = not `required` (nullability/default shown separately). All use Basic auth and the map's `Production` server group. Sources are relative to `sdk/dotnet/` in the plugin; `Models/`, `Requests/` and `Api/` references in this sheet are under `src/MaxioAdvancedBilling/`.

| Controller property | Method signature | Request members used and omitted | JSON body model and used fields | Response envelope/fields (shape keys below) | Error case/accessors and payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `Sites` | `Task<MaxioAdvancedBilling.Models.SiteResponse> ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request record | None | `MaxioAdvancedBilling.Models.SiteResponse` → Site | B; raw contract below | None | `map/operations/Sites.md`; `Api/Sites.cs`, `GET /site.json` |
| `ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` R (accepts `handle:<familyHandle>` or ID); `Page: int` O (`1`); `PerPage: int` O (`20`, max `200`); `IncludeArchived: bool?` O (send false). Leave `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?`, `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime: DateTimeOffset?` each, `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?`, all O, unset. | None | Array of `MaxioAdvancedBilling.Models.ProductResponse` → Product | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string? value)` 404; `TryGetRawError` fallback | Manual `page`/`per_page`; empty when no more; returns one list per call, no SDK helper. The operation block omits a pagination bullet but its named request explicitly documents paging. | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Api/ProductFamilies.cs`, `GET /product_families/{product_family_id}/products.json` |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` R; query `reference` | None | `MaxioAdvancedBilling.Models.CustomerResponse` → Customer; docs say single match by unique reference | B; distinguish a genuine lookup miss from unusable data (§6) | None | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Api/Customers.cs`, `GET /customers/lookup.json` |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` O; supply it. No caller idempotency-key member. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer` (`customer`): `MaxioAdvancedBilling.Models.CreateCustomer` R. `FirstName` (`first_name`), `LastName` (`last_name`), `Email` (`email`): each `string` R. `Reference` (`reference`): `string?` O; supply app reference, documented unique. Omit organization, CC emails, address/country/state, tax IDs, phone, locale and other unused optional fields. | `MaxioAdvancedBilling.Models.CustomerResponse` → Customer | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` 422; `TryGetRawError` fallback. Payload `Errors` (`errors`): `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` O (object/list/unknown; don't classify errors by free text). | None | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerErrorResponseModel.cs`, `Models/AnyOf/ErrorsCustomerErrorResponse.cs`; `Api/Customers.cs`, `POST /customers.json` |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` O; always supply the exact saved reference in query `reference`. | None | `MaxioAdvancedBilling.Models.SubscriptionResponse` → Subscription; docs explicitly say lookup by subscription reference | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` 404; `TryGetRawError` fallback. | None | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs`; `Api/Subscriptions.cs`, `GET /subscriptions/lookup.json` |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` O; supply it. No caller idempotency-key member. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription` (`subscription`): `MaxioAdvancedBilling.Models.CreateSubscription` R. `ProductHandle` (`product_handle`): `string?` O; supplies required product alternative. `CustomerId` (`customer_id`): `int?` O; supplies required existing-customer alternative. `Reference` (`reference`): `string?` O; supply the app's subscription reference, **not** `Ref` (`ref` is a referral code). `PaymentCollectionMethod` (`payment_collection_method`): `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` O; explicitly set by the site architecture. Leave out `ProductId`, `ProductPricePointHandle` / `ProductPricePointId` (no override; use product default), custom price, `CustomerReference` and `CustomerAttributes`, payment profile/bank/card attributes, components/offers/coupons, currency override, billing dates, expiration, and agreements (no Maxio Payments capture). Do not request deferred signup (`DeferSignup` (`defer_signup`): `bool?` O, false by default). | `MaxioAdvancedBilling.Models.SubscriptionResponse` → Subscription | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` 422; `TryGetRawError` fallback. Payload `Errors` (`errors`): `IReadOnlyList<string>` R; don't log its contents. | None | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`, `Models/ErrorListResponseModel.cs`; `Api/Subscriptions.cs`, `POST /subscriptions.json` |
| `Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` R; provider ID from the owned customer | None | Array of `MaxioAdvancedBilling.Models.SubscriptionResponse` → Subscription. XML says all subscriptions for a customer and product can be null for component-only subscriptions. | B; raw contract below | None; request has no page parameters | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `Api/Customers.cs`, `GET /customers/{customer_id}/subscriptions.json` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Caller `planHandle` used for a new enrollment must be an exact canonical handle in the complete, eligible configured-family offer list returned by the same discovery path used for browse. Finding a product by handle alone is not proof it is offered. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBilling.EnrollAsync`, before claiming/creating a customer or sending a subscription create. |
| Provider customer ID used for enrollment/account must come from a verified owner-bound customer result, never from caller input. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` or `CreateCustomer` | `MaxioGateway.CustomerId`, checks exact server-derived reference and positive ID before storing or returning the ID. |
| A lookup must use the exact reference allocated before the write, not an email, display name, referral code, or arbitrary caller value. | `ReadCustomerByReference` ↔ `CreateCustomer`; `FindSubscription` ↔ `CreateSubscription` | `SubscriptionBilling.Reference` and `MaxioGateway`; compare returned reference, owner and (before confirming a new enrollment) intended family/product against the saved intent. |

### Response shapes and enums

| Shape | Members consumed (C# name, wire name, type, required?) | Source |
| --- | --- | --- |
| Site | `MaxioAdvancedBilling.Models.SiteResponse.Site` (`site`): `MaxioAdvancedBilling.Models.Site` R. `Id` (`id`): `int?`; `Subdomain` (`subdomain`), `Currency` (`currency`): `string?` each; `Test` (`test`), `RelationshipInvoicingEnabled` (`relationship_invoicing_enabled`): `bool?` each; all inner fields O. | `Models/SiteResponse.cs`, `Models/Site.cs` |
| Product | `MaxioAdvancedBilling.Models.ProductResponse.Product` (`product`): `MaxioAdvancedBilling.Models.Product` R. `Id` (`id`), `Interval` (`interval`): `int?` each; `Handle` (`handle`), `Name` (`name`): `string?` each; `PriceInCents` (`price_in_cents`): `long?`; `IntervalUnit` (`interval_unit`): `MaxioAdvancedBilling.Models.Enums.IntervalUnit?`; `ArchivedAt` (`archived_at`): `DateTimeOffset?`; `RequireCreditCard` (`require_credit_card`): `bool?`; `ProductFamily` (`product_family`): `MaxioAdvancedBilling.Models.ProductFamily?`, whose `Handle` (`handle`) is `string?`. All inner fields O. The list route itself is family-scoped; reject a contradictory embedded family. Treat unknown payment requirements as not eligible, not false. | `Models/ProductResponse.cs`, `Models/Product.cs`, `Models/ProductFamily.cs` |
| Customer | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` (`customer`): `MaxioAdvancedBilling.Models.Customer` R. `Id` (`id`): `int?`; `Reference` (`reference`): `string?`; both O. Same model when nested in subscription. | `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| Subscription | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` (`subscription`): `MaxioAdvancedBilling.Models.Subscription?` O. `Id` (`id`): `int?`; `Reference` (`reference`), `Currency` (`currency`): `string?` each; `Customer` (`customer`): `MaxioAdvancedBilling.Models.Customer?`; `Product` (`product`): `MaxioAdvancedBilling.Models.Product?`; `State` (`state`): `MaxioAdvancedBilling.Models.Enums.SubscriptionState?`; `ProductPriceInCents` (`product_price_in_cents`): `long?` (recurring enrolled price, **not** today's list price); `NextAssessmentAt` (`next_assessment_at`): `DateTimeOffset?` (attempt/retry time); all O. A null/invalid success envelope cannot confirm creation. | `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| Open enum values | `MaxioAdvancedBilling.Models.Enums.IntervalUnit`: `Day` → `day`, `Month` → `month`. `MaxioAdvancedBilling.Models.Enums.SubscriptionState`: `Active` → `active` is the seeded happy-path assertion; pass through the raw `.Value` for other or future states without treating them as active or interpreting them as entitlement decisions. `MaxioAdvancedBilling.Models.Enums.CollectionMethod`: `Invoice` → `invoice` or `Remittance` → `remittance`, selected by `MaxioGateway.ReadSiteAsync`. | `Models/Enums/CollectionMethod.cs`, `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs` |
| Raw and typed errors | B: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; raw has `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Case A `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` is the undeclared-status fallback, not a substitute for the listed typed arms. Reference-type accessors narrow their `out` on success. No typed payload in scope declares a provider correlation ID. | `sdk-map.md` (Error-handling model); `Models/CustomerErrorResponseModel.cs`, `Models/ErrorListResponseModel.cs` |

### Client, auth and server nodes

| Fact | Source |
| --- | --- |
| Generated API spec version `1.0` (not a NuGet package version). SDK targets `net10.0` and `netstandard2.0`, builds its own C# 14 source. Use a local project reference to `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in the installed plugin, not a NuGet guess or a source copy. Keep app `net8.0` on the compatible SDK target; confirm restore/compiler/runtime selection in implementation. CI/teammates need the same generated plugin source and a re-pointable build-time path. | `sdk-map.md`; `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` |
| `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)`; `MaxioAdvancedBilling.ServiceCollectionExtensions.AddMaxioAdvancedBillingClient` returns the named `IHttpClientBuilder`; options captured at first resolution, client singleton. | `sdk-map.md`; `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| `BasicAuth` uses `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`, `Username` and `Password` are required `string`; username = bound API key, password = protocol literal `x`. Set both explicitly (no SDK credential env fallback). | `sdk-map.md` (Servers & auth); `src/MaxioAdvancedBilling/Core/Authentication/Basic/BasicAuthCredentials.cs` |
| `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) and `.Eu` are region selectors, **not** sandbox modes. `Production`: US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; `Ebb`: both `https://events.chargify.com/{site}`. Both groups' site defaults are `subdomain`. All seven calls use `Production` only. Select `Us` for this integration, set `options.Server.Production.Us.Site` from `Maxio:Subdomain` in derived mode or `options.Server.Production.Us.BaseUrl` to configured `Maxio:BaseUrl` verbatim in override mode (no appended `/api`, path rewrite or environment switch). Override may select an approved different regional API address; do not configure `Ebb`. | `sdk-map.md` (Servers & auth); `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs` |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 1 | Package identity and target compatibility: a guessed package or copied SDK disconnects the build from this contract. **MUST load maxio-advanced-billing:dotnet-getting-started** |
| 1 | Singleton transport ownership and DNS refresh: wrong lifetime can strand traffic after a provider failover. **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| 1 | Credential binding precedence and validation timing: a blank credential can appear healthy until signup. **MUST load maxio-advanced-billing:dotnet-authentication** |
| 2–4 | Scope of the selected server node, total time budget, retries, paging and sensitive logging: mistakes can target the wrong site, resend a POST, truncate offers or expose PII. **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 2–4 | Generated operation arguments and envelope shapes: flat calls fail compilation; a misread response can misreport success. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| 2–4 | Open enums, optional nesting, currency amounts and timestamp types: coercion can lie about price/state/date. **MUST load maxio-advanced-billing:dotnet-models** |
| 3–4 | Different error shapes and failure timing: treating an unreadable write response as a refusal can create a duplicate. **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 6 | Test stub placement and request-body lifetime: a fake above the SDK or a late inspection misses actual sends or wire errors. **MUST load maxio-advanced-billing:dotnet-testing** |

## 4. REQUIRED READING

Load before implementation; these installed plugin skills were loaded for this plan. No SDK upgrade is in scope.

- `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` · plan-first workflow and implementation gate.
- `maxio-advanced-billing:dotnet-getting-started` · SDK reference and contracts.
- `maxio-advanced-billing:dotnet-client-initialization` · client DI and lifetime.
- `maxio-advanced-billing:dotnet-authentication` · startup validation and Basic auth.
- `maxio-advanced-billing:dotnet-calling-endpoints` · browse, enroll, lookup and account reads.
- `maxio-advanced-billing:dotnet-models` · request bodies and response mapping.
- `maxio-advanced-billing:dotnet-configuration-resilience` · server, retry guards, deadlines, reconciliation, pagination and logging.
- `maxio-advanced-billing:dotnet-error-handling` · centralized error translation and outcome classification.
- `maxio-advanced-billing:dotnet-testing` · recording transport and fault injection.

- a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision | Source |
| --- | --- | --- | --- |
| 1 | Credential fail-fast | Exact configuration keys are validated before listening. No settings disables billing; partial settings fail. Require key/family and subdomain unless an override is supplied. | `BillingRegistration.Bind` |
| 2 | Secret sourcing & rotation | PublicApi user-secrets locally; protected deployment configuration elsewhere. SDK options and credential are captured by the singleton at first resolution; restart to rotate. | `BillingRegistration.AddSubscriptionBilling` |
| 3 | Total timeout budget | 20-second linked HTTP workflow deadline, 4-second SDK attempts and infinite HTTP transport timeout; one GET retry and a 50-second worker pass budget. No redirects; pooled DNS refresh. | `BillingHttp.RunAsync`, `BillingRegistration.AddSubscriptionBilling`, `BillingReconciliationWorker.ExecuteAsync` |
| 4 | Write-retry ownership | Both writes disable retries; a logical-write handler rejects a second send. | `MaxioGateway.CreateCustomerAsync`, `MaxioGateway.CreateSubscriptionAsync`, `MaxioSingleSend.Handler` |
| 5 | Idempotency & ambiguous writes | The generated header is not a replay key; coordinate both creates with a database claim and only reconcile by exact reference. | `Api/Customers.cs`, `Api/Subscriptions.cs`, `SubscriptionBilling.SettleWriteAsync` |
| 6 | Observability | Log safe operation names, status and latency; warn on pending age. No typed provider error contains a documented correlation ID. Map provider and transport failures to sanitized outcomes. | `MaxioGateway.CallAsync`, `BillingHttp.RunAsync`, `SubscriptionBilling.ReconcileAsync` |
| 7 | Sensitive data | SDK and default named HTTP transport logging disabled, headers/bodies omitted; only sanitized application telemetry. No form payloads. | `BillingRegistration.AddSubscriptionBilling` |
| 8 | Environment selection | Use the `Production.Us` SDK server node for these operations; `ReadSiteAsync` requires a test site in Development/Testing. Assign the override verbatim if configured. | `BillingRegistration.AddSubscriptionBilling`, `MaxioGateway.ReadSiteAsync` |
| 9 | Duplicate prevention | Existing SQL Catalog store with an additive table and primary key enforced by SQL and InMemory. Production rejects InMemory. | `CatalogContext.OnModelCreating`, `SubscriptionBilling.TryInsertClaimAsync` |
| 10 | Partial results | Browse exposes `isComplete: false`; enrollment fails closed when the offer scan is incomplete. | `MaxioGateway.ListPlansAsync`, `SubscriptionBilling.EnrollAsync` |
| 11 | Unknown outcomes | Persist the potentially-sent marker before dispatch. Recover through a matching lookup or leave the claim pending for the worker; an ambiguous write is never automatically retried. | `SubscriptionBilling.SettleWriteAsync`, `SubscriptionBilling.ReconcileAsync` |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | Catalog `BillingWriteClaims`, key derived from site and Identity user | Primary-key conflict before POST | `TryInsertClaimAsync` catches the relevant SQL/InMemory duplicate, detaches and confirms the winning row | `SubscriptionBilling.EnsureCustomerAsync` → `TryInsertClaimAsync` → `MaxioGateway.CreateCustomerAsync` |
| `CreateSubscription` | Same table, separate key derived from customer reference, family and plan | Primary-key conflict before POST | Same insertion catch | `SubscriptionBilling.EnrollAsync` → `TryInsertClaimAsync` → `MaxioGateway.CreateSubscriptionAsync` |

An unset provider ID means potentially sent. The dispatch version and provider ID are concurrency tokens. Only a definite rejection with a usable negative lookup releases a claim. A pending customer means no enrollment was sent; the caller can submit after verification. The worker never sends creates.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 20 per page up to 10 pages; repeated IDs and shared deadline | `isComplete: false` or explicit problem response; enrollment fails closed | `MaxioGateway.ListPlansAsync`, `SubscriptionBilling.EnrollAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | Exact customer reference from the claim | `EnsureCustomerAsync` → `SettleWriteAsync` → `ReadCustomerAsync` or `ReconcileAsync` | `CommittedWriteWithDroppedConnectionIsRecoveredByExactReferenceWithoutResend` (customer case) |
| `CreateSubscription` | `Subscriptions.FindSubscription` | Exact subscription reference from the claim | `EnrollAsync` → `SettleWriteAsync` → `ReadEnrollmentAsync` or `ReconcileAsync` | `CommittedWriteWithDroppedConnectionIsRecoveredByExactReferenceWithoutResend` (subscription case) |

The worker checks ten due rows per pass, warns when uncertainty lasts an hour and retains unresolved claims. Investigate at the provider before any administrative release.

## 6. Assumptions & Blockers

- One enrollment per app user and plan in the configured site/family; different plans are allowed. Cancellation, re-enrollment, payment collection and metered usage are not part of this change. The provider owns plan terms, state and schedule; the local store owns only identity links and workflow coordination.
- Eligibility is driven by the configured family and the provider's unarchived, no-card product data, not a sandbox ID/handle allow-list. This first release displays the default recurring price in the site's primary currency; it does not promise price locking or define a multi-currency/custom-price flow. Missing required offer data is not a valid offer.
- Sandbox verified site and offer lookup, cardless enrollments on both seeded plans, exact-reference replay and account price/state/next assessment. The default payment collection rejected cardless signup; the SDK’s documented invoice/remittance setting resolved it.
- `UNVERIFIED` — the source does not promise subscription-reference uniqueness or read-after-write visibility. Do not depend on either. A post-write miss remains pending under the durable claim; keep polling with bounded reads and escalate stale cases rather than reissuing the POST.
- No SDK contract blocker identified for planning. Deployment gates: install the matching generated SDK on the build runner, verify the sandbox contracts above, and use the existing durable SQL store in production. InMemory does not preserve pending/confirmed claims across restart; preflight reference reads help rediscovery but do not prove absence of an ambiguous in-flight write after a reset. Never claim production durability from the in-memory run.

## 7. Source labels

The SDK contract cells cite the bundled SDK map and named source. Application decisions cite their implementing members. Unknown provider guarantees remain labelled `UNVERIFIED`.

## 8. Verification

See `src/PublicApi/README.md` for the sandbox walkthrough and deployment configuration. The stubbed API tests exercise JWT, ownership, pagination, concurrent submits and post-commit connection drops. The live storefront smoke also verified cookie login, adding an item to the basket, checkout and My Orders. Local SQL Server was unavailable; the additive migration was generated for SQL Server and the runnable tests use EF InMemory.
