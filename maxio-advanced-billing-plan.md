# Maxio Advanced Billing: subscription billing plan (`src/PublicApi`)

SDK root: `sdk/dotnet/` inside the `maxio-advanced-billing` plugin. `Api/`, `Models/`, `Requests/`, `Errors/`, `Core/`, `Servers/` paths below are under `sdk/dotnet/src/MaxioAdvancedBilling/`; `map/` paths are under `sdk/dotnet/`. No credential value belongs in this file or anywhere in the repository.

## 1. Scope & sequence

| # | Step | SDK operations |
| --- | --- | --- |
| 1 | `global.json` roll-forward to `latestMajor`; `dotnet add reference` to the plugin's `MaxioAdvancedBilling.csproj`; restore and build | none |
| 2 | Settings type bound to section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated at host start; load real values into user-secrets, dummy values into the test hosts | none |
| 3 | Client DI registration (server, auth, timeout, retry, logging, transport) | `AddMaxioAdvancedBillingClient` |
| 4 | Claim entity + `IEntityTypeConfiguration` + EF migration in `CatalogContext` | none |
| 5 | Gateway: the one class that touches SDK types; error translation; total budget | all below |
| 6 | `GET /api/subscription-plans` | `ProductFamilies.ListProductsForProductFamily`, `Sites.ReadSite` (best effort: currency) |
| 7 | `POST /api/subscriptions`: validate handle against the offered plans → find/create customer → live-subscription check → claim → create → record | `ProductFamilies.ListProductsForProductFamily`, `Sites.ReadSite`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` |
| 8 | Reconciler (`BackgroundService`) that settles unknown and abandoned claims | `Subscriptions.FindSubscription`, `Customers.ReadCustomerByReference` |
| 9 | `GET /api/my-subscriptions` | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 10 | Exception mapping in `ExceptionMiddleware`; unit + integration tests; live sandbox run | all |

Repo exemplars: endpoint `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (scoped services arrive as route-lambda parameters, the constructor takes singletons only; `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` must be explicit, as there); service `src/ApplicationCore/Services/OrderService.cs`; EF config `src/Infrastructure/Data/Config/CatalogItemConfiguration.cs`; error mapping `src/PublicApi/Middleware/ExceptionMiddleware.cs`; test host `tests/PublicApiIntegrationTests/ProgramTest.cs`.

## 2. CONTRACT SHEET

> ⚠ Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
>
> ⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Trailing parameters on every operation: `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. No operation in scope returns a `Pageable`. All use server group `Production` and `options.BasicAuth`.

### Operations

| Operation | Signature → return | Request record members | Body model fields | Response fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` (GET `/product_families/{product_family_id}/products.json`) | `(ListProductsForProductFamilyRequest request, …)` → `Task<IReadOnlyList<ProductResponse>>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string`, **required**, "either the product family's id or its handle prefixed with `handle:`" → send `$"handle:{ProductFamilyHandle}"`; `Page: int = 1`; `PerPage: int = 20` (max 200, larger is clamped to 200); `IncludeArchived: bool?` (send `false`). Left unset: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `Include` | none | item → `Product` (required) → *Product fields* below | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` [fallback]. The 404 body is parsed as a JSON *string* | manual `page`/`per_page`; an empty page means past the end | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Errors/ListProductsForProductFamilyError.cs |
| `client.Customers.ReadCustomerByReference` (GET `/customers/lookup.json`) | `(ReadCustomerByReferenceRequest request, …)` → `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string`, **required** | none | `Customer` (required) → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>` | none; "It will return a single match" | map/operations/Customers.md; Api/Customers.cs |
| `client.Customers.CreateCustomer` (POST `/customers.json`) | `(CreateCustomerOperationRequest request, …)` → `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (always set it) | `MaxioAdvancedBilling.Models.CreateCustomerRequest` → `Customer (customer): CreateCustomer`, **required** → `FirstName (first_name): string` **required**; `LastName (last_name): string` **required**; `Email (email): string` **required**; `Reference (reference): string?` (always send). Left out: `Organization`, address fields, `Phone`, `Locale`, tax/VAT fields | as above | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422], `TryGetRawError` [fallback]. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` → `TryGetCustomerError(out CustomerError?)` (`.Customer: string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | map/operations/Customers.md; Models/CreateCustomer.cs; Models/CustomerErrorResponseModel.cs |
| `client.Customers.ListCustomerSubscriptions` (GET `/customers/{customer_id}/subscriptions.json`) | `(ListCustomerSubscriptionsRequest request, …)` → `Task<IReadOnlyList<SubscriptionResponse>>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int`, **required** | none | item → `Subscription?` (**nullable**) → *Subscription fields* below | **B** `ApiException<RawError>` | none offered: "Lists all subscriptions that belong to a customer" | map/operations/Customers.md; Api/Customers.cs |
| `client.Subscriptions.CreateSubscription` (POST `/subscriptions.json`) | `(CreateSubscriptionOperationRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (always set it) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest` → `Subscription (subscription): CreateSubscription`, **required** → see *CreateSubscription fields* below | `Subscription?` (**nullable**) → *Subscription fields* below | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] (`Errors (errors): IReadOnlyList<string>`, required), `TryGetRawError` [fallback] | none | map/operations/Subscriptions.md; Models/CreateSubscription.cs; Models/SubscriptionResponse.cs |
| `client.Subscriptions.FindSubscription` (GET `/subscriptions/lookup.json`) | `(FindSubscriptionRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (nothing marks it required: always set it) | none | `Subscription?` (**nullable**) | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = no such reference], `TryGetRawError` [fallback] | none | map/operations/Subscriptions.md; Errors/FindSubscriptionError.cs |
| `client.Sites.ReadSite` (GET `/site.json`) | `(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` → `Task<SiteResponse>` | takes no request record | none | `Site` (required) → `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`, `Test (test): bool?` | **B** `ApiException<RawError>` | none | map/operations/Sites.md; Models/Site.cs |

Considered and rejected:
- `Products.ReadProductByHandle` (`ApiHandle: string` required, Case B): it is site-wide, so it proves the product exists, not that this application's family offers it.
- `ProductFamilies.ReadProductFamily`: its remarks allow `handle:my-family`, but the record declares `Id` as `int` (Requests/ProductFamilies/ReadProductFamilyRequest.cs). The two generated definitions disagree and a handle cannot be passed. Not needed: the list call takes the handle.
- `Subscriptions.ListSubscriptions`: its `Product` filter "Accepts product ID or exact product name. Product handle is not supported", and it pages at 20 by default. The per-customer list has no such limits.

### CreateSubscription fields (`MaxioAdvancedBilling.Models.CreateSubscription`; the model marks nothing required)

| Field (wire): type | Send? | What the prose says |
| --- | --- | --- |
| `ProductHandle` (`product_handle`): `string?` | yes | "Required, unless a `product_id` is given instead." Handle or id may be passed; the docs recommend the handle |
| `CustomerId` (`customer_id`): `int?` | yes | "Required, unless a `customer_reference` or a set of `customer_attributes` is given." |
| `Reference` (`reference`): `string?` | yes | "The reference value (provided by your app) for the subscription itself." Uniqueness is documented nowhere but is enforced (verified live) |
| `PaymentCollectionMethod` (`payment_collection_method`): `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | yes | Legacy Statements: `invoice`, `automatic`. Relationship Invoicing: `remittance`, `automatic`, `prepaid`. This app holds no payment profile, so send `Remittance` when the site's `RelationshipInvoicingEnabled` is `true` or unknown and `Invoice` when it is `false`. Verified live: `remittance` is accepted with no payment profile |
| Doc-named fields left out | no | `product_id`, `customer_reference`, `customer_attributes`, `payment_profile_id`, `payment_profile_attributes`, `credit_card_attributes`, `bank_account_attributes` (no payment capture in scope: "Payment information may be required … depending on the options for the Product"); `product_price_point_handle`/`_id` (default price point intended); `next_billing_at`, `initial_billing_at`, `calendar_billing` (they change when billing starts); `agreement_acceptance` ("Required when creating a subscription with Maxio Payments", card flows only); `currency`; `components` (metered usage is out of scope) |

`DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and are sent as such; leave them.

### Response fields

`MaxioAdvancedBilling.Models.Product` (Models/Product.cs; every member nullable): `Id (id): int?`; `Name (name): string?`; `Handle (handle): string?`; `Description (description): string?`; `PriceInCents (price_in_cents): long?`; `Interval (interval): int?`; `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`; `TrialInterval (trial_interval): int?`; `TrialIntervalUnit (trial_interval_unit): IntervalUnit?`; `InitialChargeInCents (initial_charge_in_cents): long?`; `RequireCreditCard (require_credit_card): bool?` ("whether a payment profile is required to be entered for customers wishing to sign up"); `ArchivedAt (archived_at): DateTimeOffset?`; `ProductFamily (product_family): ProductFamily?` → `Handle (handle): string?`. Product carries **no currency**.

`MaxioAdvancedBilling.Models.Subscription` (Models/Subscription.cs; every member nullable):

| Need | Field (wire): type | Rule |
| --- | --- | --- |
| id / reference | `Id (id): int?`, `Reference (reference): string?` | after a create, a null `Id` is an unreadable success, i.e. an unknown outcome |
| plan | `Product (product): Product?` | null for subscriptions without a product (new catalog experience), so never dereference it blindly |
| price | `ProductPriceInCents (product_price_in_cents): long?` | "The recurring amount of the product … currently subscribed", may differ from the product's current price. Fall back to `Product.PriceInCents` |
| currency | `Currency (currency): string?` | fall back to `Site.Currency`, else null. Never hard-code a currency |
| state | `State (state): SubscriptionState?` | return the wire value |
| next billing | `NextAssessmentAt (next_assessment_at): DateTimeOffset?`; `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` | `next_assessment_at` is "when capture of payment will be tried or retried" and diverges from the period end after a failed renewal; `current_period_ends_at` is "when the next regularly scheduled attempted charge will occur". Return `NextAssessmentAt ?? CurrentPeriodEndsAt`; return null for an ended state or when `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` is true |
| also shown | `CreatedAt (created_at)`, `CanceledAt (canceled_at)`: `DateTimeOffset?`; `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` | optional |

### Enum values

| Type (namespace `MaxioAdvancedBilling.Models.Enums`) | Members (wire) |
| --- | --- |
| `SubscriptionState`, documented **live** | `Active` (`active`), `Assessing` (`assessing`), `Pending` (`pending`), `Trialing` (`trialing`), `Paused` (`paused`) |
| `SubscriptionState`, documented **problem** | `PastDue` (`past_due`), `SoftFailure` (`soft_failure`), `Unpaid` (`unpaid`) |
| `SubscriptionState`, documented **end of life** | `Canceled` (`canceled`), `Expired` (`expired`), `FailedToCreate` (`failed_to_create`), `OnHold` (`on_hold`), `Suspended` (`suspended`), `TrialEnded` (`trial_ended`) |
| `SubscriptionState`, in no documented group | `AwaitingSignup` (`awaiting_signup`) |
| `CollectionMethod` | `Automatic` (`automatic`), `Remittance` (`remittance`), `Prepaid` (`prepaid`), `Invoice` (`invoice`) |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) |

**"Ended" for the duplicate check** = `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` only. `OnHold` and `Suspended` are documented as able to return to active, so a second subscription would double-bill later: treat them as existing. `AwaitingSignup`, any undeclared value and a null state also count as existing (the safe direction). Sources: Models/Enums/SubscriptionState.cs, CollectionMethod.cs, IntervalUnit.cs.

### Client construction, auth, server

| Fact | Value | Source |
| --- | --- | --- |
| Client / options | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`; DI: `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` → `IHttpClientBuilder` (registers a singleton with `TryAddSingleton`; `using MaxioAdvancedBilling;`) | ServiceCollectionExtensions.cs |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. The password is the documented literal `x`, not a secret | sdk-map.md *Servers & auth* |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default; the other member is `Eu`) | Servers/ServerEnvironment.cs |
| Host from subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>`; template `https://{site}.chargify.com`; the SDK default for `Site` is the literal `"subdomain"` | Servers/ProductionOptions.cs |
| `Maxio:BaseUrl` override | when set: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. A URL without `{site}` is used as given; the SDK trims a trailing `/` and appends the operation path, so a path prefix survives | Servers/ProductionOptions.cs; Core/Models/UrlTemplate.cs; Core/UriFactory.cs |
| Escaping | path and query values are `Uri.EscapeDataString`-escaped by the SDK: pass the raw reference and `handle:…`, never pre-encoded | Core/TemplateParamsFactory.cs; Core/QueryParameterFactory.cs |
| Retry | `MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries` 3, `Delay` 1 s, `BackoffFactor` 2, `MaxJitter` 500 ms); per call `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout }` | sdk-map.md; Core/RequestOptions.cs |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` ← `ApiException` (`StatusCode`, `Headers`, `ContentType`) ← `ApiException<TError>` (`Error`), `ResponseDeserializationException` (`TargetType`); `SdkConnectionException` ← `SdkTimeoutException`; `AuthSchemeException`. `RawError` is in `MaxioAdvancedBilling.Core.ErrorResponse`; `{Operation}Error` types are in `MaxioAdvancedBilling.Errors` | sdk-map.md *Error-handling model* |
| Build | the SDK targets `net10.0;netstandard2.0`, so a `net8.0` project resolves the `netstandard2.0` build. C# `LangVersion` 14 needs the .NET 10 SDK, hence step 1's roll-forward. It brings `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8 transitively. `ApplicationCore` pins `System.Text.Json` 8.0.3 directly, so never reference the SDK from `ApplicationCore` (package downgrade error) | SDK csproj; SDK `Directory.Packages.props`; repo `Directory.Packages.props` |

### References and other `UNVERIFIED` directives

| Point | Directive | Source |
| --- | --- | --- |
| Customer reference | "you can only create one customer for a given reference value"; "the `reference` value must be unique". A duplicate surfaces on the 422 arm. The wording is not modelled, so never match error text: on any 422, re-read by reference and use what is found | Api/Customers.cs `CreateCustomer` remarks |
| What the reference derives from | The name claim is echoed from the login request (`AuthenticateEndpoint` → `GetTokenAsync(request.Username)`) while Identity matches names case-insensitively: the same user can carry differently cased claims. Normalise (trim + invariant lower-case) before deriving anything. `ApplicationUser.Id` is regenerated whenever the in-memory store restarts, so it is not a stable key here | repo: `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`, `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Reference format | Recommended: customer `eshopweb:{normalised user name}`; subscription `eshopweb:{first 32 hex of SHA-256(normalised user name)}:{plan handle}:{attempt}`. The provider's length limit is documented nowhere (`UNVERIFIED`), so keep it short. Decided: exactly this, with `{attempt}` = the id of the last ended subscription to the plan, or 0 (`SubscriptionService.CustomerReference`, `SubscriptionReference`) | application decision |
| Subscription reference uniqueness | Verified live on the sandbox: a second create with the same reference is refused with 422 "Reference: must be unique - that value has been taken." The customer reference behaves the same. A re-subscribe after an ended subscription uses a new `{attempt}`, never the old reference | live sandbox call |
| Customer lookup miss | No status is declared for a miss. Treat **only** HTTP 404 as "no customer"; every other status, an unreadable body and a transport failure are errors, never absence | `UNVERIFIED` |
| Completeness of `ListCustomerSubscriptions` | Documented as "all", with no paging inputs. If a response ever holds a suspiciously round count, that is not evidence of a page: change nothing without live proof | `UNVERIFIED` |
| 422 on `CreateSubscription` | May mean the reference is already held by an earlier attempt that landed. Before releasing the claim, call `FindSubscription` once; found → adopt it | `UNVERIFIED` |
| Archived products | Send `IncludeArchived = false` and also drop items whose `ArchivedAt` is non-null | `UNVERIFIED` server default |
| Products without a handle | `Handle` is nullable. A plan with no handle cannot be selected through this API: leave it out of the listing | Models/Product.cs |
| `ReadSite` failure | Never fails a request: currency becomes null, collection method `Remittance`. Cache successes only (`IMemoryCache` is already registered) | design |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller submits must be one the configured family currently offers (non-archived, non-null handle, exact ordinal match) | `CreateSubscription` ← `ListProductsForProductFamily` | the subscribe service member that loads the offered plans through the same method `GET /api/subscription-plans` uses, before any claim or write. Unknown handle → 4xx naming the field. If the listing stopped at its page cap and the handle was not seen → 5xx "could not verify", never "unknown plan" |
| The chosen plan must be one that can be bought without a payment profile (`RequireCreditCard != true`), because this app captures none | `CreateSubscription` ← `ListProductsForProductFamily` | same member, before the write → 422 "plan requires a payment method". The listing exposes the flag per plan |
| The customer id sent must be the one held under the caller's own reference; it never comes from the request | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | the ensure-customer member; the request DTO has no customer, user or price field |
| Subscriptions shown must belong to the caller | `ListCustomerSubscriptions` ← `ReadCustomerByReference` | the my-subscriptions member: the id comes only from the lookup by the token's identity |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 2-3 | An absent credential is not noticed by the client constructor; it surfaces on the first shopper's request. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 3 | An unset `Site` is not an error: the API key would be sent to whatever site is literally named by the SDK's placeholder. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3 | The DI extension's client lifetime against transport/DNS freshness, and when the configure callback runs. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 3, 5 | What `Timeout` actually bounds; assuming it is the caller's wait costs minutes. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | Which failures cause a POST to be resent with default options; a wrong assumption costs a second subscription. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | Skipping the `requestOptions` slot when passing the token, and where each request record's namespace comes from. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 6 | The list call fetches one page and says nothing about a next one. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6-9 | States and interval units are not C# enums, and a value the SDK does not know still arrives; the 422 customer payload is a union. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6-9 | The family 404 is typed as a JSON string, so an HTML or empty 404 takes a different exception path than the typed one. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 7 | A dropped connection, or a 2xx body that cannot be read, on either POST is not a failure; reporting it as one produces duplicates. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 7 | A double-click often aborts the first HTTP request; tying the write to the caller's own cancellation manufactures unknown outcomes. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 10 | `ExceptionMiddleware` writes `exception.Message` for anything unmapped, and SDK messages name provider URLs and types. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 3, 10 | What the SDK logs once it is in a host's container, and what happens to JSON bodies when body logging is on. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 10 | Reading a captured request body after the call; retries hidden inside a stubbed test; the credential needed even against a stub. **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 3 |
| `maxio-advanced-billing:dotnet-authentication` | steps 2-3 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 3, 5-9 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 5-9 |
| `maxio-advanced-billing:dotnet-models` | steps 5-9 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 5-10 |
| `maxio-advanced-billing:dotnet-testing` | step 10 |

Hazard row for `dotnet-error-handling`: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio` into a settings type with `ValidateOnStart()`. The host refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when `Maxio:Subdomain` is missing or blank **and** `Maxio:BaseUrl` is not set, or when `Maxio:BaseUrl` is set but is not an absolute http(s) URI. Messages name the key, never the value. The Basic password is the documented constant `x`, supplied in code, so it cannot be blank. `BasicAuth` is always set in code, so the SDK's own environment-variable fallback never applies |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets of `src/PublicApi` (the `UserSecretsId` exists). Deployment: any `IConfiguration` provider (`Maxio__ApiKey` form). Options are built once, when the client is first resolved, and captured in the singleton: a rotated key takes effect after a restart. No restart-free rotation is required |
| 3 | **Total timeout budget** | Reads: 25 s for all provider reads of one request, one linked token in `SubscriptionService.WithinBudgetAsync`; per attempt `options.Timeout` = 8 s, 1 retry. Writes: 15 s for the single attempt (`MaxioBillingGateway.WriteOptions`), detached from the caller's disconnect; the lookup after an unclear write gets 8 s. An uncached `ReadSite` before a write adds at most 5 s. Worst case the caller sees: about 53 s. A request waits at most 10 s for another one that is making the same write |
| 4 | **Retry decision, reads and writes** | Client-wide `MaxRetries = 1`, `Delay = 500 ms` for reads. `CreateCustomer` and `CreateSubscription` pass `RequestOptions { MaxRetries = 0 }`. `ReadSite`: `MaxRetries = 0`, `Timeout` 5 s (best effort) |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: real key = `CreateCustomer.Reference` (documented unique); reconcile with `ReadCustomerByReference`. `CreateSubscription`: `CreateSubscription.Reference` (undocumented, enforced live); protected by the local claim, reconciled with `FindSubscription`. The generated `Idempotency-Key` header is a fresh GUID per call and is not relied on |
| 6 | **Observability** | `Information`: customer created, subscription created/adopted, claim settled (local reference hash, Maxio subscription id, plan handle, state) and `Site.Test` once. `Warning`: provider 4xx with status and the `errors` list, claim rejected, page cap hit. `Error`: transport, unreadable body, 401/403, unknown outcome recorded. The modelled error bodies carry no correlation id, so log the operation, the status and the `errors` list together with ASP.NET Core's trace id |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries name and email, and the customer reference embeds the user name. `LogRequestBody` stays off, `LogRequestHeaders` off, and `LoggerFactory` is assigned explicitly from the container so `MAXIO_ADVANCED_BILLING_LOG` cannot arm body logging. No form bodies in scope, so the deny-list is unchanged. Own logs use the hashed reference, never the email. No card data is accepted anywhere |
| 8 | **Environment selection** | Two server groups exist: `Production` (used by every operation here) and `Ebb` (events; not used, left at defaults). Two environments: `Us` (used) and `Eu`. Each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl` for an EU-hosted site, a proxy or a mock. The SDK declares no sandbox environment: test traffic is kept apart only by the site and key each deployment is given. Automated tests replace the primary handler or point `Maxio:BaseUrl` at a local stub, so they reach no real site even on a machine whose user-secrets hold real values |
| 9 | **Duplicate prevention under concurrency** | See DUPLICATE CLAIMS: a claim row in `CatalogContext` keyed by primary key, inserted before each POST |
| 10 | **Partial results** | Plan listing: `per_page` 200, cap 10 pages; the response carries a boolean saying it was cut short (PAGED READS). `ListCustomerSubscriptions` is not paged |
| 11 | **Unknown outcomes** | See UNKNOWN OUTCOMES. Covers `SdkConnectionException` (incl. `SdkTimeoutException`), `ResponseDeserializationException` with a 2xx status, `ApiException` with 408 or 5xx, cancellation after the send began, and a 2xx with a null `Subscription` or `Id`. A 4xx other than 408 is a definite refusal: release the claim |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never starts from a local row: it looks the customer up at Maxio by reference (404 → empty list) and lists there, so an in-memory restart loses nothing. When `POST` meets an existing claim, it re-reads Maxio by the claim's reference. A missing claim is covered by the live-subscription check through `ListCustomerSubscriptions` before claiming |

### DUPLICATE CLAIMS

Order per row: **claim → SDK call → record the result**.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` claim table, string primary key `customer:{customer reference}`, inserted and saved before the call | the primary key: SQL Server refuses the insert, and so does the EF in-memory store | the `catch` around the claim's save: `DbUpdateException` (SQL Server duplicate key) and `ArgumentException` (what the in-memory store is expected to raise; pin it with a test). It then waits for the other caller by re-reading `ReadCustomerByReference` within budget | `BillingClaimStore.TryClaimAsync`, called by `SubscriptionService.WriteOnceAsync` → `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | same table, primary key = the subscription reference, i.e. user + plan + attempt, inserted and saved before the call | the same primary key | the `catch` around that claim's save, same exception pair. It then re-reads the claim: completed → return the provider's subscription (200); in progress or unknown → poll within budget, then answer "pending", never a second create | `BillingClaimStore.TryClaimAsync`, called by `SubscriptionService.WriteOnceAsync` → `MaxioBillingGateway.CreateSubscriptionAsync` |

Claim rules:
- `{attempt}` = the id of the latest *ended* subscription the provider lists for this customer and plan, or 0. Two racing callers compute the same value, so they collide on the key.
- Row fields: state (`InProgress`, `Unknown`, `Completed`), Maxio id, the user's customer reference, plan handle, created/updated UTC. Record `Completed` after success. Delete the row on a definite refusal, so a later correct attempt is not blocked.
- Use a fresh `DbContext` scope for each claim write: after a refused save the rejected entity is still tracked and would poison the next save.
- `BaseEntity.Id` is `int`: this entity declares its own string key and implements `IAggregateRoot`. Keep the key within SQL Server's 900-byte index limit (`nvarchar(450)`). Add the EF migration; SQL Server applies migrations in `CatalogContextSeed`.
- A row left `InProgress` past the budget (process died) is settled by the reconciler exactly like `Unknown`.
- A `Completed` customer claim whose customer is 404 at Maxio is deleted and re-claimed; the delete has one winner (`DbUpdateConcurrencyException` for the loser).

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop when a page holds fewer than 200 items) | 10 pages, plus the 40 s budget (budget expiry is an error, not a partial list) | boolean `IsTruncated` on the plan-catalog result and on the `GET /api/subscription-plans` response; `POST` treats a truncated catalogue without the handle as "could not verify" (5xx) | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` returns it |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateSubscription` | `Subscriptions.FindSubscription`. Found → `Completed`, return it. 404 or a failed re-read → claim becomes `Unknown`, the caller gets "pending", and the reconciler re-reads until found; it deletes the claim on a definite 404 once the claim is 2 minutes old (`SubscriptionService.SettlingWindow`, longer than any write can run; Maxio also refuses a reused reference, verified live) | `CreateSubscription.Reference` | the `catch` in `SubscriptionService.WriteClaimedAsync`; `Unknown` rows are settled by `SubscriptionService.SettleOpenClaimsAsync`, run every minute by `BillingClaimSettlementService` | `SubscriptionEndpointsTest.AWriteWhoseAnswerIsLostIsLookedUpInsteadOfRepeated` and `AWriteWithAnUnknownOutcomeIsPendingAndNotSentAgain` (`/subscriptions.json`); `BillingClaimTests.AnOpenClaimIs…` |
| `CreateCustomer` | `Customers.ReadCustomerByReference`. Found → `Completed`, continue to the subscription. 404 or failed → `Unknown`, "pending", settled by the same reconciler. The documented uniqueness of the reference makes a later re-create safe | `CreateCustomer.Reference` | the same `catch` in `SubscriptionService.WriteClaimedAsync` and the same settlement run | the same two endpoint tests (`/customers.json`) |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**
1. **One live subscription per user and plan.** A repeat subscribe to the same plan returns the existing subscription (200; a new one is 201). Subscribing to a *different* plan while one is live is allowed and creates a second subscription; plan switching is out of scope. Decided: yes, `SubscriptionService.SubscribeAsync`. While another request is still creating the subscription, this one waits for that claim, because Maxio lists a half-created subscription as `pending` without billing dates (seen live).
2. **The plan handle is required in the `POST` body.** The request names a "default subscribe target", but the build must work against another catalogue, so there is no default in code; a missing handle is a 400.
3. **Collection method.** With no payment profile on file, subscriptions are created as `remittance` (or `invoice` on a legacy site) instead of leaving the default. The SDK documents which values suit which site type but not whether a create without a payment profile is accepted; live creates on both plans were.
4. **Customer name and email.** `first_name`, `last_name` and `email` are required, but `ApplicationUser` stores no names. Recommended: email from Identity by user name, falling back to the user name when it is an email; first name = the email's local part; last name = a fixed neutral label. Decided: exactly this, last name `eShopOnWeb` (`SubscriptionService.EnsureCustomerAsync`, `ShopperEmailLookup`).
5. **Where the SDK reference lives.** Decided: `PublicApi` only. The reference is a machine-local path, so this keeps `Web`, `Infrastructure` and their tests buildable without the plugin. Interfaces and the workflow are in `ApplicationCore`, the claim store in `Infrastructure`, the gateway (`MaxioBillingGateway`) and registration in `src/PublicApi/Billing`.
6. **The SDK reference is local to this machine.** The SDK is not on NuGet, so the `ProjectReference` points into the plugin's install directory. Any other clone, CI runner or the existing `src/PublicApi/Dockerfile` needs the plugin present and the path re-pointed. State this in the hand-over, and never copy the SDK into the repository.
7. **Fail-fast affects existing tests.** `tests/PublicApiIntegrationTests` gets fake values in `appsettings.test.json` and a stubbed transport in `ApiFactory`. `tests/FunctionalTests/PublicApi` has a host fixture but no active test that uses it, so it is unchanged.
8. **`MAXIO_ENVIRONMENT` is not bound.** The request supplies the variable but lists exactly four `Maxio:` keys, none for an environment. `Us` is used; an EU site is reached through `Maxio:BaseUrl`.
9. **Pending response.** When another request holds the claim or the outcome is unknown, `POST` answers 202 with a pending status and the caller sees the result in `GET /api/my-subscriptions`. Decided: 202 (`CreateSubscriptionEndpoint.HandleAsync`).
10. **`GET /api/my-subscriptions` returns every subscription of the customer**, ended ones included, with their state, and is not filtered to the configured family. Decided: exactly this (`SubscriptionService.ListSubscriptionsAsync`).
11. **Error mapping to callers.** Decided in `MaxioBillingGateway.TranslateAnswer` and `ExceptionMiddleware`: unknown plan, missing handle or unreadable body → 400; plan needs a payment method, or a provider 422 → 422 with the provider's `errors` text; provider 401/403, a family 404, other 4xx, 5xx on a read and unreadable answers → 502 with a neutral message; transport failure, provider 429 or budget exhausted → 503. An unclear write → 202 pending.
12. **Prices** are integer cents. Return the raw cents beside a decimal of cents / 100; the SDK documents no zero-decimal-currency rule.
13. **In-memory store.** Claims vanish on restart in this environment. The provider-side live-subscription check and the enforced unique references still prevent a duplicate after a restart (verified live).

## 7. Source labels

Every source cell is a map page or a map-named file, `UNVERIFIED` (only live traffic can settle it), or an application decision, stated with the member that implements it.
