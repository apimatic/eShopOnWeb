# Maxio Advanced Billing: plan and contract sheet (eShopOnWeb `src/PublicApi`)

SDK source: plugin-relative `sdk/dotnet/` (`map/...` and `src/MaxioAdvancedBilling/...` paths below are relative to it; `MAB/` = `src/MaxioAdvancedBilling/`). Repo paths are relative to the repo root.

## 1. Scope & sequence

Scope: list plans, subscribe (ensure customer, then create the subscription), list my subscriptions. Out of scope: components/metered usage, cards, cancel, webhooks, Web UI.

| # | Step | Operations | Repo exemplar to imitate |
| --- | --- | --- | --- |
| 1 | Reference the SDK project from `src/Infrastructure/Infrastructure.csproj` (plugin path, never copied in). Checked in a scratch net8.0 project: it resolves the `netstandard2.0` asset, restores beside EF Core 8.0.2, and works from default C# 12 | none | `src/Infrastructure/Infrastructure.csproj` |
| 2 | Settings type for section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`) + validation at startup + SDK client registration. Called from `src/PublicApi/Program.cs` only: `src/Web` shares `Dependencies.ConfigureServices` and must keep booting with no Maxio settings | none | `src/Infrastructure/Dependencies.cs` |
| 3 | App abstractions in ApplicationCore (gateway interface, claim store interface, plan/subscription result types, billing exception); no SDK type leaves Infrastructure | none | `src/ApplicationCore/Interfaces/IOrderService.cs`, `src/ApplicationCore/Services/OrderService.cs` |
| 4 | Claim entity in `CatalogContext` with a **string primary key**, EF configuration, migration plus model snapshot | none | `src/Infrastructure/Data/Config/BasketConfiguration.cs`, `src/Infrastructure/Data/Migrations/` |
| 5 | Gateway: list plans | `ProductFamilies.ListProductsForProductFamily`, `Sites.ReadSite` | none |
| 6 | Gateway: ensure customer | `Customers.ReadCustomerByReference` → (404) claim → `Customers.CreateCustomer` | none |
| 7 | Subscribe service: validate plan → ensure customer → look for a live subscription to that plan → claim → create → record → confirm | step 5's and 6's + `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` | `src/ApplicationCore/Services/OrderService.cs` |
| 8 | Sweeper (hosted service in PublicApi) that settles `Unknown` and expired `Pending` claims | `Subscriptions.FindSubscription`, `Customers.ReadCustomerByReference` | none |
| 9 | Three JWT endpoints + error mapping | none | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`, `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| 10 | Tests (stubbed transport), then live sandbox verification | all | `tests/PublicApiIntegrationTests/ProgramTest.cs`, `tests/UnitTests` |

**Subscribe algorithm (step 7)**

1. `planHandle` blank → 400. Look it up in the plan list (step 5). Not there → 404 "not an offered plan", nothing written.
2. `customerRef` = deterministic from the normalized username (§6 D1). `ReadCustomerByReference`; 404 → claim customer, create, record.
3. `ListCustomerSubscriptions(customerId)`, repeated while one for this plan is in state `pending` (seen live: a subscription is listed as `pending` before Maxio decides to keep it, and disappears if creation is refused). If one has `Product.Handle == planHandle` and is **not ended** (state table below) → return it (200, already subscribed). This also covers a restart that lost the local rows.
4. `n` = 1 + the number of listed subscriptions whose `Reference` starts with this user+plan's reference base. `subscriptionRef` = `{base}-{n}`: a double-click computes the same value, a re-subscribe after an ended one gets a new value.
5. Insert the claim (primary key derived from site key + `subscriptionRef`). Store refuses it → another request holds it: poll the row briefly, then return its result, or settle it through `FindSubscription`, or answer 202 "being confirmed". Never create.
6. `CreateSubscription` with `Reference = subscriptionRef`, `CustomerId`, `ProductHandle`, `MaxRetries = 0`.
7. Success → record subscription id, return 201 with plan/price/state/next billing date. Definite refusal → release the claim, return the mapped error. Anything ambiguous → UNKNOWN OUTCOMES.

## 2. CONTRACT SHEET

⚠ **Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

⚠ **Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

### Operations

Every signature continues `, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`. All are on server group `Production`, auth `BasicAuth`. Each has a non-throwing `{Operation}AsResult` sibling returning `MaxioAdvancedBilling.Core.Models.ApiResult<TResponse, TError>`.

| Operation | Signature → return | Request record members | Body model + fields | Response fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` · GET `/product_families/{product_family_id}/products.json` | `ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>>` | `ProductFamilyId: string`, **required**: "either the product family's id or its handle prefixed with `handle:`" → send `$"handle:{ProductFamilyHandle}"` · `Page: int = 1` · `PerPage: int = 20` (max 200) · `IncludeArchived: bool?` → send `false`. Left out: date filters, `Filter`, `Include` | none | each item `.Product` (`product`, required): fields in *Product* below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` [other]. 404 = the configured family is wrong: operator fault, never the caller's 404 | Plain list with `page`/`per_page`, no SDK pager: the app drives the pages; see PAGED READS | `map/operations/ProductFamilies.md`; `MAB/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `MAB/Api/ProductFamilies.cs` |
| `client.Sites.ReadSite` | `ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` (no request record) → `Task<MaxioAdvancedBilling.Models.SiteResponse>` | none | none | `.Site` (`site`, required) `.Currency` (`currency`): `string?`; for diagnosis `.RelationshipInvoicingEnabled` (`relationship_invoicing_enabled`): `bool?`, `.DefaultPaymentCollectionMethod` (`default_payment_collection_method`): `string?`, `.Test` (`test`): `bool?` | **B** `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Sites.md`; `MAB/Models/Site.cs` |
| `client.Customers.ReadCustomerByReference` · GET `/customers/lookup.json` | `ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …` → `Task<MaxioAdvancedBilling.Models.CustomerResponse>` | `Reference: string`, **required** | none | `.Customer` (`customer`, required) → `.Id` (`id`): `int?`, `.Reference` (`reference`): `string?` | **B** `ApiException<RawError>`; `StatusCode == 404` = no such customer | none; "returns a single match" | `map/operations/Customers.md`; `MAB/Api/Customers.cs` |
| `client.Customers.CreateCustomer` · POST `/customers.json` | `CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …` → `Task<CustomerResponse>` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (marked optional; always send) | `CreateCustomerRequest.Customer` (`customer`): `MaxioAdvancedBilling.Models.CreateCustomer`, **required** → `FirstName` (`first_name`): string, **required** · `LastName` (`last_name`): string, **required** · `Email` (`email`): string, **required** · `Reference` (`reference`): `string?`, always sent; docs: "you can only create one customer for a given reference value". Left out: address, locale, tax identifiers, organization, phone | as above | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError` [other]. Payload `.Errors` (`errors`): `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`, a union: `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)` · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | none | same page; `MAB/Models/CreateCustomer.cs`, `MAB/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions` · GET `/customers/{customer_id}/subscriptions.json` | `ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>>` | `CustomerId: int`, **required** | none | each item `.Subscription` (`subscription`): **nullable**; fields in *Subscription* below | **B** `ApiException<RawError>` | none: no page inputs; docs: "lists all subscriptions that belong to a customer" | same page; `MAB/Api/Customers.cs` |
| `client.Subscriptions.CreateSubscription` · POST `/subscriptions.json` | `CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …` → `Task<SubscriptionResponse>` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always send) | `CreateSubscriptionRequest.Subscription` (`subscription`): `MaxioAdvancedBilling.Models.CreateSubscription`, **required**; nothing inside it is marked required. Send: `ProductHandle` (`product_handle`): `string?`, docs: required unless `product_id` · `CustomerId` (`customer_id`): `int?`, docs: required unless `customer_reference` or `customer_attributes` · `Reference` (`reference`): `string?`, "the reference value (provided by your app) for the subscription itself" · `PaymentCollectionMethod` (`payment_collection_method`): `CollectionMethod?` (§6 U2). Deliberately left out: `payment_profile_id`/`*_attributes` (payment method not required), `product_price_point_*` (default price point applies), `next_billing_at`, `initial_billing_at`, `components`, `coupon_codes`, `currency`. The model also always emits `defer_signup: false` and `dunning_communication_delay_enabled: false` (its own defaults) | `.Subscription` (**nullable**; null on a 2xx = outcome unknown) | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `TryGetRawError` [other]. Payload `.Errors` (`errors`): `IReadOnlyList<string>`, required | none | `map/operations/Subscriptions.md`; `MAB/Models/CreateSubscription.cs`; `MAB/Api/Subscriptions.cs` |
| `client.Subscriptions.FindSubscription` · GET `/subscriptions/lookup.json` | `FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, …` → `Task<SubscriptionResponse>` | `Reference: string?` (always send) | none | `.Subscription` (nullable) | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = no such reference], `TryGetRawError` [other] | none | same page; `MAB/Api/Subscriptions.cs` |

Not used, and why: `Products.ReadProductByHandle` (site-wide: proves existence, not that the plan is in the configured family); `Subscriptions.ListSubscriptions` (its `product` filter takes an id or a name, "product handle is not supported").

**`MaxioAdvancedBilling.Models.Product`** (every field nullable; source `MAB/Models/Product.cs`): `Id` (`id`): `int?` · `Name` (`name`): `string?` · `Handle` (`handle`): `string?` · `Description` (`description`): `string?` · `PriceInCents` (`price_in_cents`): `long?`, integer cents · `Interval` (`interval`): `int?` · `IntervalUnit` (`interval_unit`): `MaxioAdvancedBilling.Models.Enums.IntervalUnit?` · `ArchivedAt` (`archived_at`): `DateTimeOffset?` · `RequireCreditCard` (`require_credit_card`): `bool?` · `TrialInterval` (`trial_interval`), `InitialChargeInCents` (`initial_charge_in_cents`), `TrialPriceInCents` (`trial_price_in_cents`) · `ProductFamily` (`product_family`): `MaxioAdvancedBilling.Models.ProductFamily?` → `Handle` (`handle`): `string?`. **Product has no currency field**; the plan currency comes from `ReadSite`. A product with no `Handle` cannot be subscribed to by handle: skip it in the plan list.

**`MaxioAdvancedBilling.Models.Subscription`** (every field nullable; source `MAB/Models/Subscription.cs`):

| Field (wire) | Type | Use |
| --- | --- | --- |
| `Id` (`id`) | `int?` | recorded on the claim, returned |
| `State` (`state`) | `MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | returned as its wire value |
| `ProductPriceInCents` (`product_price_in_cents`) | `long?` | **the subscriber's recurring price** (may differ from the product's current price); fall back to `Product.PriceInCents` |
| `NextAssessmentAt` (`next_assessment_at`) | `DateTimeOffset?` | **next billing date**: "when capture of payment will be tried or retried" |
| `CurrentPeriodEndsAt` (`current_period_ends_at`) | `DateTimeOffset?` | fallback for the next billing date: "when the next regularly scheduled attempted charge will occur" |
| `CancelAtEndOfPeriod` (`cancel_at_end_of_period`) | `bool?` | when true there is no next charge: say so rather than showing a billing date |
| `Currency` (`currency`) | `string?` | returned |
| `Reference` (`reference`) | `string?` | match on every lookup |
| `Customer` (`customer`) | `MaxioAdvancedBilling.Models.Customer?` | `Reference` must be this user's when settling from a lookup |
| `Product` (`product`) | `Product?` | null on subscriptions without a catalog product: must not break the list |
| `CreatedAt` (`created_at`), `CanceledAt` (`canceled_at`) | `DateTimeOffset?` | optional display |

### Enum values

| Enum (`MaxioAdvancedBilling.Models.Enums`) | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` (open: unlisted values can arrive) | docs' *Live*: `Active` (`active`), `Assessing` (`assessing`), `Pending` (`pending`), `Trialing` (`trialing`), `Paused` (`paused`) · *Problem*: `PastDue` (`past_due`), `SoftFailure` (`soft_failure`), `Unpaid` (`unpaid`) · *End of life*: `Canceled` (`canceled`), `Expired` (`expired`), `FailedToCreate` (`failed_to_create`), `OnHold` (`on_hold`), `Suspended` (`suspended`), `TrialEnded` (`trial_ended`) · undocumented group: `AwaitingSignup` (`awaiting_signup`) | `MAB/Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) | `MAB/Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` (only if U2 fires) | `Automatic` (`automatic`), `Remittance` (`remittance`), `Prepaid` (`prepaid`), `Invoice` (`invoice`); legacy statements sites accept invoice/automatic, Relationship Invoicing sites accept remittance/automatic/prepaid | `MAB/Models/Enums/CollectionMethod.cs` |

**Ended, for "may this user subscribe to this plan again":** only `canceled`, `expired`, `failed_to_create`, `trial_ended`. `on_hold` and `suspended` are listed as end-of-life but documented as able to return to active, so they block a second subscription; so does any unknown or null state.

### Client construction, auth, server node

| Fact | Value | Source |
| --- | --- | --- |
| DI | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>?)` → `IHttpClientBuilder`; registers `MaxioAdvancedBilling.MaxioAdvancedBillingClient` | `MAB/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. The username is the API key; the password is the literal `x`, documented as constant and not a secret | `sdk-map.md` *Servers & auth*; `MAB/MaxioAdvancedBillingClientOptions.cs` |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (`Us` default, `Eu`) | `MAB/Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site` = `Maxio:Subdomain`; the unset default is the literal `"subdomain"`; template `https://{site}.chargify.com` | `MAB/Servers/ProductionOptions.cs` |
| `Maxio:BaseUrl` | when non-blank, `options.Server.Production.Us.BaseUrl` = the value as configured. A URL with no `{site}` is used as-is, a path prefix is kept, only a trailing `/` is trimmed before the operation path is appended (checked with a stub: `http://localhost:9999/base/` → `/base/subscriptions.json`) | `MAB/Core/Models/UrlTemplate.cs`, `MAB/Core/UriFactory.cs` |
| Path encoding | `handle:fam` is sent as `handle%3Afam` (checked with a stub) | `MAB/Core/TemplateParamsFactory.cs` |
| Retry/timeout types | `MaxioAdvancedBilling.Core.Configuration.RetryOptions`; per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout }` | `sdk-map.md` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` → `ApiException` (`StatusCode`, `Headers`) → `ApiException<TError>` / `ResponseDeserializationException`; `SdkConnectionException` → `SdkTimeoutException`; `AuthSchemeException` | `sdk-map.md` *Error-handling model* |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller's `planHandle` must be the `Handle` of a non-archived product returned for the configured family | `CreateSubscription.ProductHandle` ← `ListProductsForProductFamily` (`handle:{Maxio:ProductFamilyHandle}`) | `SubscriptionService.SubscribeAsync`, before any customer or subscription write, against the same gateway method that serves `GET /api/subscription-plans`. If that list was cut short and the handle is not in it, fail as "catalog incomplete" (5xx), not "unknown plan" |
| The `customer_id` on a subscription must be the customer of the token's user | `CreateSubscription.CustomerId` ← `ReadCustomerByReference` / `CreateCustomer` | `SubscriptionService.SubscribeAsync`: takes the id only from the ensure-customer result, whose `Reference` is compared with the computed one; no customer or user identifier is accepted from the request body |
| A subscription settled by reference must belong to this user | `FindSubscription.Reference` ← the `subscriptionRef` stored on the claim | the gateway's find-by-reference member: checks `Reference` and `Customer.Reference` before returning it |

### DUPLICATE CLAIMS

Order in every row: claim → SDK call → record. Store = `CatalogContext` (SQL Server, or EF in-memory). Primary key only: the in-memory provider ignores unique indexes. Checked on EF Core InMemory 8.0.2: a second insert of the same key throws `System.ArgumentException` (not `DbUpdateException`); a stale concurrency token, or a delete of a missing row, throws `DbUpdateConcurrencyException`. On SQL Server a primary key violation is a `DbUpdateException`.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `BillingClaims` row in `CatalogContext`, string primary key from site key + `customerRef` | the primary key, on the `SaveChangesAsync` made before the SDK call | the claim store's `TryClaimAsync`: `catch (DbUpdateException)` and `catch (ArgumentException)`, then re-read the key: row present = refused; row absent = a real store fault, rethrow. The loser waits on the claim, then reads the customer from the provider; it does not create | `ClaimedBillingWriter.WriteOnceAsync` (`IBillingClaimStore.TryClaimAsync`), then `MaxioBillingGateway.CreateCustomerAsync` |
| `Subscriptions.CreateSubscription` | `BillingClaims` row, string primary key from site key + `subscriptionRef` (user + plan + generation), state `Pending`, lease expiry, concurrency token | the primary key, as above; taking over an expired lease is an update refused by the concurrency token | `TryClaimAsync` as above, plus `catch (DbUpdateConcurrencyException)` in the take-over member. The loser returns the winner's subscription, or 202 | `ClaimedBillingWriter.WriteOnceAsync` (`TryClaimAsync`; take-over: `TryUpdateAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Claim rules: a rejected insert leaves the entity tracked as `Added` and poisons the next save on that context, so detach it or use a fresh `DbContext` scope per claim operation. Site key = the resolved API base address, so one database never mixes two Maxio sites. Release (delete the row) only on a definite refusal. Expired `Pending`: look up at the provider first; take over only on a definite 404.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop when a page has fewer than 200 items) | a 10-page cap (2,000 plans) and the request budget | a `bool` on the gateway's plan-list result (e.g. `IsTruncated`), returned on the `GET /api/subscription-plans` response body. A budget expiry fails the request; it never returns a partial list | `MaxioBillingGateway.ListPlansAsync` sets `SubscriptionPlanCatalog.IsTruncated`, returned as `ListSubscriptionPlansResponse.IsTruncated` |

`ListCustomerSubscriptions` has no paging inputs, so it is not a paged read (see U3).

### UNKNOWN OUTCOMES

Triggers for both rows: `SdkConnectionException` (including `SdkTimeoutException`), any 5xx or 408, `ResponseDeserializationException` with a 2xx or 5xx, a 2xx with a null `.Subscription` / null `Id`, or a cancellation once the request may have been sent.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` in the write's own catch, on a fresh token. Found → record and continue. 404 → claim set to `Unknown`, sweeper settles it, and the request answers 503 "you have not been subscribed" (not 202: no subscription was requested yet, so nothing would complete it). A 422 also re-reads first (reference already taken = the customer exists) | `customerRef` | `ClaimedBillingWriter.SendAsync`, its first `catch`; `BillingClaimSweeper.SweepAsync` | `SubscriptionEndpointsTest.AnswerLostAfterTheWriteLandedIsStillASuccess`, `CustomerWriteWithUnknownOutcomeSaysNotSubscribed` |
| `CreateSubscription` | `FindSubscription` in the write's own catch, on a fresh token. Found → record, return as success. 404 or failed read → claim set to `Unknown`, request answers 202 "being confirmed"; settled by the sweeper (step 8) and by the next POST that meets the claim. A 422 also re-reads before the claim is released | `subscriptionRef` | `ClaimedBillingWriter.SendAsync`, its first `catch`; `BillingClaimSweeper.SweepAsync` | `SubscriptionEndpointsTest.AnswerLostAfterTheWriteLandedIsStillASuccess`, `SubscriptionWriteWithUnknownOutcomeIsPendingUntilSettledAndNeverResent` |

Sweeper rule: found → `Completed`; definite 404 after a grace period longer than the write timeout plus margin (2 min) → delete the claim so the user can retry; a failed read → leave it for the next pass. It never creates anything.

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 1 | `ProjectReference` into the plugin directory: where it builds and where it does not (CI, `src/PublicApi/Dockerfile`) | **MUST load `maxio-advanced-billing:dotnet-getting-started`** |
| 2 | Lifetime of the registered client and of the connections under it: wrong transport setup keeps calling a dead address until restart | **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | What the SDK does when a credential is missing or blank, and when that surfaces; an unrelated SDK environment variable can quietly fill a gap | **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 2 | Setting `BaseUrl`/`Site` on the wrong per-environment node compiles and is ignored | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 2, 5-8 | What `Timeout` actually bounds, and what a budget expiry looks like to a `catch`: get it wrong and a hung provider holds the request, or a sent write is misread as cancelled | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6, 7 | Which statuses resend a POST by default: a second customer or subscription from one call | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | A page loop whose only stop condition is the provider | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5-7 | SDK model names collide with app names (`Subscription`, `Product`, `Customer`, `CreateSubscriptionRequest`); child namespaces are not imported transitively | **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5-7 | Which response members can be null on a 2xx, and what null entries in lists do to the mapping | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 5, 7 | `State` and `IntervalUnit` are not C# enums: `switch`/`ToString`/unlisted values | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6 | `ErrorsCustomerErrorResponse` is a union with an unknown slot: reading one variant loses the message | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6-8 | A lookup that gates a create: which failures mean "absent" and which do not. A mistake here creates a duplicate | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 5 | The 404 body of `ListProductsForProductFamily` is typed as a JSON string; what you catch when the body is anything else | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 9 | Provider 401/403/429 passed straight through tell the shopper the wrong thing; `ExceptionMiddleware` writes `exception.Message` to the wire for every unmapped type | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 2, 10 | What the SDK logs once registered in this host, and what an environment variable can switch on | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 10 | Where to stub, how to read a sent body, and how to drive retries without real waits | **MUST load `maxio-advanced-billing:dotnet-testing`** |
| 10 | Repo fact: `WebApplicationFactory<Program>` runs as Development, so the PublicApi user-secrets (real sandbox credentials) load into tests. `tests/PublicApiIntegrationTests/appsettings.test.json` must set all four `Maxio:` keys to fakes and the transport must be stubbed, or tests write to the sandbox. `Program.cs` also re-adds environment variables later, so `Maxio__*` variables win over that file | **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (all before implementation starts)

- `maxio-advanced-billing:dotnet-getting-started`: map lookups, install (step 1)
- `maxio-advanced-billing:dotnet-client-initialization`: DI registration and transport (step 2)
- `maxio-advanced-billing:dotnet-authentication`: credentials and startup check (step 2)
- `maxio-advanced-billing:dotnet-configuration-resilience`: base URL, budget, retries, paging, unknown writes, logging (steps 2, 5-8)
- `maxio-advanced-billing:dotnet-calling-endpoints`: request records and calls (steps 5-8)
- `maxio-advanced-billing:dotnet-models`: nullability, unions, open enums (steps 5-7)
- `maxio-advanced-billing:dotnet-error-handling`: catch ladder and boundary mapping (steps 5-9)
- `maxio-advanced-billing:dotnet-testing`: stub seam and connection-failure tests (step 10)

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio` and set in code on `BasicAuth`. PublicApi refuses to start (options validation at startup) when: `Maxio:ApiKey` is missing/blank; `Maxio:ProductFamilyHandle` is missing/blank; `Maxio:Subdomain` is missing/blank **and** `Maxio:BaseUrl` is blank; `Maxio:Subdomain` is not a single DNS label; `Maxio:BaseUrl` is set but is not an absolute http/https URI. Messages name the key, never the value. The password half is the constant `x`, so it cannot be blank |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets on `src/PublicApi/PublicApi.csproj` (it already has a `UserSecretsId`). Deployed: any `IConfiguration` source, e.g. `Maxio__ApiKey`. No values in the repo; `appsettings.json` may carry blank keys at most. Options are built once, when the client is first resolved, and held by the singleton: a rotated key takes effect on restart. Accepted; no live-rotation requirement |
| 3 | **Total timeout budget** | GET endpoints: 20 s total. POST: worst case about 65 s = 30 s for everything before the last write + subscription create 25 s + its re-read 10 s; a normal call is a few seconds. Enforced in one place, `SubscriptionService.WithinAsync`, with the numbers in `BillingTimings` (linked to the request's cancellation). Per attempt: reads 8 s, writes as above through `RequestOptions.Timeout`. Once a write is sent, neither the shopper's disconnect nor the read budget cancels it |
| 4 | **Retry decision** | Reads: `MaxRetries = 1`, `Delay = 500 ms`, set on the client. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call |
| 5 | **Idempotency & ambiguous writes** | No operation in scope takes an idempotency key; the injected `Idempotency-Key` header is not one. `CreateCustomer`: `Reference` is documented as unique at the provider, so it backs up the local claim. `CreateSubscription`: `Reference` is not documented as unique, so the local claim is the only guard and the reference serves reconciliation |
| 6 | **Observability** | Information: subscription created / already existed / settled by re-read, with claim key, subscription id, plan handle. Warning: provider 4xx with its `errors` list, claim conflicts, takeovers, `Unknown` claims. Error: 401/403, wrong family handle, connection failure, unreadable body. The error models in scope carry **no** correlation id, so log HTTP method, URL path, status, the ASP.NET Core trace identifier and our references. Never log username, email or API key. `src/PublicApi/appsettings.json` defaults to `Warning`: add a category override if the Information events are wanted |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries name and email. `LogRequestBody` stays `false`, header logging off, `LoggerFactory` assigned explicitly from the container, no body echoed in our own logs or errors. JSON only, no form bodies, so no deny-list additions. References are hashes, not raw emails |
| 8 | **Environment selection** | Only server group `Production` is touched (`Ebb` is not). Every deployment uses `ServerEnvironment.Us` + `Maxio:Subdomain`, or `Maxio:BaseUrl` verbatim. EU sites: set `Maxio:BaseUrl` to the EU address (`https://{your-subdomain}.ebilling.maxio.com`), since the contract fixes four keys and none selects a region. The SDK has no sandbox environment: a sandbox is a separate site, kept apart by `Maxio:Subdomain`/`Maxio:ApiKey` per deployment. Automated tests never leave the stub |
| 9 | **Duplicate prevention under concurrency** | Both writes: rows in DUPLICATE CLAIMS |
| 10 | **Partial results** | Plan list: the truncation flag on the response body (PAGED READS) |
| 11 | **Unknown outcomes** | Both writes: re-read by reference in the write's own catch, else an `Unknown` claim settled by the sweeper; the caller gets 202, not a failure |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never starts from a local row: `ReadCustomerByReference(customerRef)` → `ListCustomerSubscriptions`. Only a definite 404 on the customer means "none" (200, empty list); any other failure is an error. `POST` checks the provider for a live subscription before claiming, so an emptied in-memory database cannot cause a second one |

HTTP mapping (one place, `ExceptionMiddleware` plus the billing exception): unknown plan 404 · blank `planHandle` 400 · no name claim 401 · provider 422 → 422 with its messages · provider 401/403, wrong family, 5xx, unreadable body, connection failure → 502 · provider 429 or budget exhausted → 503 · subscription write unknown or another request still in progress → 202 · customer write unknown → 503.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions about intent**

- A1. "A double-click never creates two" = one live subscription per user **per plan**. Subscribing to a *different* plan while one is live is allowed (the endpoint is plural and the task states no single-plan rule).
- A2. `planHandle` is required in the POST body. `eshop-pro` as a default would be a hard-coded catalog value.
- A3. The stable identity is the token's username, trimmed and upper-cased; Identity GUIDs are regenerated with the in-memory store. A changed username therefore means a new Maxio customer.
- A4. The SDK reference is a path into this machine's plugin install: a clone elsewhere, CI and `src/PublicApi/Dockerfile` cannot build until it is re-pointed. Tell the user.
- A5. `MAXIO_ENVIRONMENT` is `US` here and has no key among the four contracted ones; it is not bound (EU goes through `Maxio:BaseUrl`).

**Checked against live traffic where possible**

- U1. UNVERIFIED: whether Maxio refuses a second subscription with the same `reference`. The code does not rely on it: the claim is the guard, and a 422 is followed by `FindSubscription` before the claim is released (`ClaimedBillingWriter.SendAsync`).
- U2. SETTLED live: with the field omitted, the sandbox answers 422 "No payment method was on file". `MaxioBillingGateway.GetCardlessCollectionMethodAsync` picks `Remittance` or `Invoice` from `ReadSite`; it is omitted for plans whose product requires a payment method, and when the site cannot be read.
- U3. UNVERIFIED: whether `ListCustomerSubscriptions` lists a subscription immediately after its creation, or caps very long lists. A `Completed` claim for the same reference is read back through `FindSubscription`, so a lagging list cannot cause a second create.
- U4. UNVERIFIED: a create that answers 2xx with an ended state. `SubscriptionService.SubscribeCoreAsync` answers 422; the claim stays `Completed` because the reference is used up, and the next attempt takes the next generation.
- U5. SETTLED live: `NextAssessmentAt` is filled on the create response. The fallback to `CurrentPeriodEndsAt` is kept; both null returns null.
- U6. SETTLED live: `handle%3A…` is accepted.

**Decisions made in implementation**

- D1. DECIDED in `BillingReferences`: `eshop-` + first 32 hex digits of SHA-256(upper-cased username); `eshop-sub-` + 32 hex digits of SHA-256(`customerRef|planHandle`) + `-{n}`, n = highest listed + 1.
- D2. DECIDED in `SubscriptionService.DescribeCustomerAsync`: email from the Identity account, else the username; first name = its local part; last name `eShop shopper`; no usable email → 400.
- D3. DECIDED: `BillingClaim` in ApplicationCore, `IBillingClaimStore` / `BillingClaimStore` in Infrastructure, table `BillingClaims` (migration `AddBillingClaims`), a fresh `CatalogContext` per operation.
- D4. DECIDED in `BillingTimings`: duplicate waits 10 s polling every 300 ms, lease 2 min, sweep every 1 min.
- D5. DECIDED in `SubscriptionService.ListSubscriptionsAsync`: all subscriptions, live ones first, each with `state` and `isEnded`.
- D6. DECIDED in `MaxioBillingGateway.GetSiteAsync`: site settings (currency, invoicing architecture) cached 1 h in `IMemoryCache`; DTOs carry both `price` and `priceInCents`.
