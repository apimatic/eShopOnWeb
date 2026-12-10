# PayPal payments + saved cards — plan and contract sheet

Planner note: the `pay-pal-server-sdk-planner` subagent is not exposed by this session's subagent tool, so this file was written by the main agent per the integrate skill's fallback.

SDK root (read-only, plugin-relative): `marketplace/plugins/paypal-server-sdk/sdk/dotnet/`
Project root: `D:\claude-runs\t3mehnoor-t3cg2-ctl-oc-ds41fhigh-002\repo`
Target project: `src/PublicApi` (net8.0), service implementation in `src/Infrastructure`.

## 1. Scope & sequence

1. Configuration + DI: bind `PayPal:` (`ClientId`, `ClientSecret`, `Environment`, `Currency`, `BaseUrl`) from user-secrets/env; fail-fast validation; register the SDK client with `Environment = Sandbox` and `Server.Default.Sandbox.BaseUrl = BaseUrl` when present (the token URL resolves through the same server, so the override covers auth too). Ops: none.
2. Domain/data: `OrderPayment`, `PaymentRefund`, `SavedPaymentMethod`, `PaymentOperationClaim`; EF configuration; add SDK project reference to Infrastructure. Ops: none.
3. Saved cards: `Vault.CreatePaymentToken` (direct card vaulting), `Vault.DeletePaymentToken`; list from the application DB (the app never stores PAN/CVV). Ops: `CreatePaymentToken`, `DeletePaymentToken`.
4. Pay: create PayPal order with `Orders.CreateOrder` (intent `AUTHORIZE`, amount = eShop total, currency from config, `PayPalRequestId` deterministic), then `Orders.AuthorizeOrder` with one-off `CardRequest` or saved `CardRequest.VaultId` (+ stored-credential flags for saved cards). Ops: `CreateOrder`, `AuthorizeOrder`, `GetOrder` (unknown-outcome recovery).
5. Fulfil: `Payments.CaptureAuthorizedPayment`; if the hold is expired or capture says expired, `Payments.ReauthorizePayment` then capture again; if renewal is terminal, surface an actionable operator error. Ops: `CaptureAuthorizedPayment`, `ReauthorizePayment`, `GetAuthorizedPayment`, `GetOrder`.
6. Cancel: `Payments.VoidPayment` before capture; mark `Cancelled`. Ops: `VoidPayment`, `GetAuthorizedPayment`.
7. Refund: `Payments.RefundCapturedPayment`, full or partial, guarded by the captured-minus-refunded balance and a caller idempotency key. Ops: `RefundCapturedPayment`, `GetRefund` (unknown-outcome/readback).
8. My orders + reconciliation: read app DB; `TransactionSearch.SearchTransactions` over every 31-day window, paginated to `total_pages`, lined up by PayPal ids and `custom_id`/`invoice_id`. Ops: `SearchTransactions`.
9. HTTP surface on `src/PublicApi`: `POST /api/orders`, `POST /api/orders/{orderId}/pay`, `POST /api/orders/{orderId}/fulfil` (admin), `POST /api/orders/{orderId}/cancel` (admin), `POST /api/orders/{orderId}/refunds` (admin), `GET /api/my-orders`, `GET /api/reconciliation` (admin), `POST/GET/DELETE /api/payment-methods`.
10. Tests + end-to-end sandbox run with Visa `4111 1111 1111 1111`.

## 2. CONTRACT SHEET

⚠ Signatures below are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property | Method signature | Request record + required members | Body model + fields (`Name (wire_name): type, required?`) | Response envelope + inner fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.Orders` | `CreateOrder(CreateOrderRequest, RequestOptions? = null, CancellationToken = default)` | `CreateOrderRequest` — required `Body`; optional `PayPalRequestId` (header), `Prefer` (default `return=minimal`) | `OrderRequest` — `Intent (intent): CheckoutPaymentIntent, required`; `PurchaseUnits (purchase_units): IReadOnlyList<PurchaseUnitRequest>, required`; `PaymentSource (payment_source): PaymentSource?`; `Payer`, `ApplicationContext` optional | `Order`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[].Id/Status/ExpirationTime`, `PurchaseUnits[].Payments.Captures[]` | A `ApiException<CreateOrderError>`; `TryGetError(out Error)` [400,401,422], `TryGetRawError` | none | `map/operations/Orders.md`; `Requests/Orders/CreateOrderRequest.cs`; `Models/OrderRequest.cs`; `Models/Order.cs` |
| `client.Orders` | `AuthorizeOrder(AuthorizeOrderRequest, RequestOptions? = null, CancellationToken = default)` | `AuthorizeOrderRequest` — required `Id`; optional `PayPalRequestId`, `Prefer` | `OrderAuthorizeRequest` — `PaymentSource (payment_source): OrderAuthorizeRequestPaymentSource?` | `OrderAuthorizeResponse`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[].Id/Status/ExpirationTime/Amount` | A `ApiException<AuthorizeOrderError>`; `TryGetError(out Error)` [400,401,403,404,422,500], `TryGetRawError` | none | `map/operations/Orders.md`; `Requests/Orders/AuthorizeOrderRequest.cs`; `Models/OrderAuthorizeRequest.cs`; `Models/OrderAuthorizeResponse.cs` |
| `client.Orders` | `GetOrder(GetOrderRequest, RequestOptions? = null, CancellationToken = default)` | `GetOrderRequest` — required `Id`; optional `Fields` (query `fields`) | none | `Order`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[]`, `PurchaseUnits[].Payments.Captures[]` | A `ApiException<GetOrderError>`; `TryGetError(out Error)` [401,404], `TryGetRawError` | none | `map/operations/Orders.md`; `Requests/Orders/GetOrderRequest.cs`; `Models/Order.cs` |
| `client.Payments` | `CaptureAuthorizedPayment(CaptureAuthorizedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `CaptureAuthorizedPaymentRequest` — required `AuthorizationId`; optional `PayPalRequestId`, `Prefer`, `Body` | `CaptureRequest` — `Amount (amount): Money?`; `InvoiceId (invoice_id): string?`; `FinalCapture (final_capture): bool?` (default false); `CustomId` is not on this model — put order id in `InvoiceId`/`PaymentInstruction` | `CapturedPayment`: `Id`, `Status`, `Amount`, `SellerReceivableBreakdown.GrossAmount/PaypalFee/NetAmount` | A `ApiException<CaptureAuthorizedPaymentError>`; `TryGetError(out Error)` [400,401,403,404,409,422], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/CaptureAuthorizedPaymentRequest.cs`; `Models/CaptureRequest.cs`; `Models/CapturedPayment.cs` |
| `client.Payments` | `ReauthorizePayment(ReauthorizePaymentRequest, RequestOptions? = null, CancellationToken = default)` | `ReauthorizePaymentRequest` — required `AuthorizationId`; optional `PayPalRequestId`, `Prefer`, `Body` | `ReauthorizeRequest` — `Amount (amount): Money?` | `PaymentAuthorization`: `Id`, `Status`, `ExpirationTime`, `Amount` | A `ApiException<ReauthorizePaymentError>`; `TryGetError(out Error)` [400,401,403,404,422], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/ReauthorizePaymentRequest.cs`; `Models/ReauthorizeRequest.cs`; `Models/PaymentAuthorization.cs` |
| `client.Payments` | `VoidPayment(VoidPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `VoidPaymentRequest` — required `AuthorizationId`; optional `PayPalRequestId`, `Prefer` | none | `PaymentAuthorization`: `Id`, `Status`, `Amount` | A `ApiException<VoidPaymentError>`; `TryGetError(out Error)` [401,403,404,409,422], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/VoidPaymentRequest.cs`; `Models/PaymentAuthorization.cs` |
| `client.Payments` | `RefundCapturedPayment(RefundCapturedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `RefundCapturedPaymentRequest` — required `CaptureId`; optional `PayPalRequestId` (real idempotency key), `Prefer`, `Body` | `RefundRequest` — `Amount (amount): Money?`; `InvoiceId (invoice_id): string?`; `CustomId (custom_id): string?`; `NoteToPayer` | `Refund`: `Id`, `Status`, `Amount`, `SellerPayableBreakdown.TotalRefundedAmount` | A `ApiException<RefundCapturedPaymentError>`; `TryGetError(out Error)` [400,401,403,404,409,422], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/RefundCapturedPaymentRequest.cs`; `Models/RefundRequest.cs`; `Models/Refund.cs` |
| `client.Payments` | `GetAuthorizedPayment(GetAuthorizedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `GetAuthorizedPaymentRequest` — required `AuthorizationId` | none | `PaymentAuthorization`: `Id`, `Status`, `ExpirationTime` | A `ApiException<GetAuthorizedPaymentError>`; `TryGetError(out Error)` [401,403,404], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/GetAuthorizedPaymentRequest.cs`; `Models/PaymentAuthorization.cs` |
| `client.Payments` | `GetCapturedPayment(GetCapturedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `GetCapturedPaymentRequest` — required `CaptureId` | none | `CapturedPayment`: `Id`, `Status`, `Amount`, `SellerReceivableBreakdown` | A `ApiException<GetCapturedPaymentError>`; `TryGetError(out Error)` [401,403,404], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/GetCapturedPaymentRequest.cs`; `Models/CapturedPayment.cs` |
| `client.Payments` | `GetRefund(GetRefundRequest, RequestOptions? = null, CancellationToken = default)` | `GetRefundRequest` — required `RefundId` | none | `Refund`: `Id`, `Status`, `Amount`, `SellerPayableBreakdown` | A `ApiException<GetRefundError>`; `TryGetError(out Error)` [401,403,404], `TryGetNoContent(out RawError)` [500], `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/GetRefundRequest.cs`; `Models/Refund.cs` |
| `client.Vault` | `CreatePaymentToken(CreatePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `CreatePaymentTokenRequest` — required `Body`; optional `PayPalRequestId` | `PaymentTokenRequest` — `PaymentSource (payment_source): PaymentTokenRequestPaymentSource, required`; `Customer (customer): Customer?`. `PaymentTokenRequestPaymentSource.Card` is `PaymentTokenRequestCard` with `Name (name)`, `Number (number)`, `Expiry (expiry)`, `SecurityCode (security_code)`, `Brand (brand)`, `BillingAddress (billing_address)` all optional | `PaymentTokenResponse`: `Id` (vault id), `Customer`, `PaymentSource.Card.Name/LastDigits/Brand/Expiry/BillingAddress` | A `ApiException<CreatePaymentTokenError>`; `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens)` [400,403,404,422,500], `TryGetRawError` | none | `map/operations/Vault.md`; `Requests/Vault/CreatePaymentTokenRequest.cs`; `Models/PaymentTokenRequest.cs`; `Models/PaymentTokenResponse.cs`; `Models/CardPaymentTokenEntity.cs` |
| `client.Vault` | `DeletePaymentToken(DeletePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `DeletePaymentTokenRequest` — required `Id` | none | `void` (Task) | A `ApiException<DeletePaymentTokenError>`; `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens)` [400,403,500], `TryGetRawError` | none | `map/operations/Vault.md`; `Requests/Vault/DeletePaymentTokenRequest.cs` |
| `client.TransactionSearch` | `SearchTransactions(SearchTransactionsRequest, RequestOptions? = null, CancellationToken = default)` | `SearchTransactionsRequest` — required `StartDate`, `EndDate`; optional `Fields` (default `transaction_info`), `BalanceAffectingRecordsOnly` (default `Y`), `PageSize` (default 100, max 500), `Page` (default 1), `TransactionId`, `TransactionType`, `TransactionStatus`, `TransactionCurrency`, etc. | none | `SearchResponse`: `TransactionDetails[].TransactionInfo.TransactionId/PaypalReferenceId/TransactionEventCode/TransactionStatus/TransactionInitiationDate/TransactionAmount/InvoiceId/CustomField`, `Page`, `TotalItems`, `TotalPages`, `LastRefreshedDatetime` | B `ApiException<RawError>`; `StatusCode`, `ReadAsString`, `ReadAsJson<T>` | yes — `page`/`page_size`, `TotalPages`/`TotalItems` | `map/operations/TransactionSearch.md`; `Requests/TransactionSearch/SearchTransactionsRequest.cs`; `Models/SearchResponse.cs`; `Models/TransactionDetails.cs`; `Models/TransactionInformation.cs` |

Nested request/body types used above:
- `PurchaseUnitRequest`: `Amount (amount): AmountWithBreakdown, required`; `CustomId (custom_id): string?`; `InvoiceId (invoice_id): string?`; `Description`; `Items`; `Payee`; `PaymentInstruction`.
- `AmountWithBreakdown`: `CurrencyCode (currency_code): string, required`; `Value (value): string, required`; `Breakdown`.
- `Money`: `CurrencyCode (currency_code): string, required`; `Value (value): string, required`.
- `PaymentSource`: `Card (card): CardRequest?`; `Token`; `Paypal`; others optional.
- `CardRequest`: `Name (name)`, `Number (number)`, `Expiry (expiry)` (`YYYY-MM`), `SecurityCode (security_code)`, `BillingAddress (billing_address)`, `VaultId (vault_id)`, `StoredCredential (stored_credential)`.
- `OrderAuthorizeRequestPaymentSource`: `Card (card): CardRequest?`; `Token`, `Paypal`, `ApplePay`, `GooglePay`, `Venmo`.
- `CardStoredCredential`: `PaymentInitiator (payment_initiator): PaymentInitiator, required`; `PaymentType (payment_type): StoredPaymentSourcePaymentType, required`; `Usage (usage): StoredPaymentSourceUsageType?` (default `DERIVED`).
- `Address`: `AddressLine1`, `AddressLine2`, `AdminArea2`, `AdminArea1`, `PostalCode`, `CountryCode (country_code): string, required`.
- `Customer`: `Id (id)`, `MerchantCustomerId (merchant_customer_id)`.

Enum values used:
- `CheckoutPaymentIntent.Authorize` = `"AUTHORIZE"`; `CheckoutPaymentIntent.Capture` = `"CAPTURE"`.
- `PaymentInitiator.Customer` = `"CUSTOMER"`; `PaymentInitiator.Merchant` = `"MERCHANT"`.
- `StoredPaymentSourcePaymentType.OneTime` = `"ONE_TIME"`.
- `StoredPaymentSourceUsageType.Subsequent` = `"SUBSEQUENT"`, `.First` = `"FIRST"`, `.Derived` = `"DERIVED"`.
- `OrderStatus.Created/Completed/Approved/PayerActionRequired`; `AuthorizationStatus.Created/Captured/Voided/PartiallyCaptured/Pending/Denied`; `CaptureStatus.Completed/Declined/Pending/Failed/PartiallyRefunded/Refunded`; `RefundStatus.Completed/Pending/Failed/Cancelled`.
- `CardBrand.Visa` = `"VISA"`, etc.; read raw via `.Value`.

Client construction / auth / server facts:
- `new PayPalServerSdkClient(HttpClient, PayPalServerSdkClientOptions)`; DI: `services.AddPayPalServerSdkClient(options => ...)` registers a singleton and fills `Logging.LoggerFactory` from the container.
- Auth: `options.Oauth2 = new OAuth2ClientCredentials { ClientId = ..., ClientSecret = ... }`.
- `options.Environment = ServerEnvironment.Sandbox` (only value declared).
- Base URL override: `options.Server.Default.Sandbox.BaseUrl = <PayPal:BaseUrl>`; the OAuth token strategy calls `server.Default("/v1/oauth2/token")`, so the same override applies to the token request.
- Timeout is per attempt (`options.Timeout`); `HttpClient.Timeout` must be infinite (DI does this). SDK retries default: GET/HEAD/PUT/DELETE/OPTIONS retry listed statuses/transport; POST/PATCH retry only 408/425/429/503; OAuth 401 re-sent once on any method.
- Logging: leave `LogRequestBody` off; `Logging.LoggerFactory` is filled by DI, which also disables the `PAY_PAL_SERVER_SDK_LOG` env override.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A `paymentMethodId` accepted by pay must be one returned to this shopper by save/list and still owned by them | `AuthorizeOrder` ← `CreatePaymentToken` / `ListCustomerPaymentTokens` (app DB mirrors it) | `PaymentService.PayAsync`: load `SavedPaymentMethod` by `Id` and `BuyerId` before any PayPal call; deleted row is not found |
| The vault id sent to PayPal must be the one PayPal returned at save time | `AuthorizeOrder` ← `CreatePaymentToken` | `PaymentService.SaveCardAsync` persists `PaymentTokenResponse.Id`; `PayAsync` reads only that stored id |
| An `orderId` accepted by pay/fulfil/cancel/refund must be an eShop order created by `POST /api/orders`; shopper calls must own it | `CreateOrder` → `PayAsync` / `FulfilAsync` / `CancelAsync` / `RefundAsync` | load `Order` by `Id`; shopper pay/my-orders additionally filter `BuyerId == token name`; admin operator endpoints act on any order |
| A refund idempotency key is caller-supplied; same key must return the same refund, distinct keys remain distinct | `RefundCapturedPayment` ← caller | `PaymentRefund` composite key `(OrderPaymentId, IdempotencyKey)`; duplicate key returns the stored refund; `PayPalRequestId` carries the same key |
| A refund amount may not exceed captured minus already-refunded | `RefundCapturedPayment` ← `CaptureAuthorizedPayment` | `RefundAsync` reads `CapturedAmount` and sum of completed refunds under a per-order refund lock before the SDK call |

## 3. Trap notes

- Client lifetime/DI and what `Timeout` bounds: MUST load `dotnet-client-initialization`.
- Credentials: the SDK's own env vars are `PAY_PAL_SERVER_SDK_OAUTH2_*`, not the task's `PAYPAL_*`; OAuth token caching/401 resend: MUST load `dotnet-authentication`.
- Request record vs body model, response envelopes, `requestOptions`/cancellationToken position: MUST load `dotnet-calling-endpoints`.
- `required` members, open enums, `IReadOnlyList`/`Money` string values, nullable members: MUST load `dotnet-models`.
- Case A typed vs Case B `RawError`, `TryGetNoContent`, `ResponseDeserializationException`, `AuthSchemeException`, `SdkConnectionException`/`SdkTimeoutException`: MUST load `dotnet-error-handling`.
- Retry ownership for POST, total-call budget, base URL override, logging/redaction, pagination termination and partial results: MUST load `dotnet-configuration-resilience`.
- Stubbing the SDK via `HttpMessageHandler` for tests: MUST load `dotnet-testing`.

## 4. REQUIRED READING (load before implementation)

- `dotnet-getting-started` — map layer and source layout.
- `dotnet-client-initialization` — DI registration, HttpClient lifetime, timeout.
- `dotnet-authentication` — OAuth2 credentials, fail-fast, token cache.
- `dotnet-calling-endpoints` — request records, envelopes, cancellation.
- `dotnet-models` — required members, enums, unions/collections/dates.
- `dotnet-error-handling` — catch ladder, Case A/B, deserialization/auth/transport exceptions.
- `dotnet-configuration-resilience` — retries, total budget, base URL, logging, pagination.
- `dotnet-testing` — HttpClient stub seam and provider-error tests.

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | `PayPalOptions` bound from `PayPal:` with `[Required]` on `ClientId`, `ClientSecret`, `Currency`; `ValidateOnStart()` refuses to boot when any is blank; `Environment` must be `sandbox` (the only SDK environment); `BaseUrl` optional. No fallback to SDK env vars. |
| 2 | Secret sourcing & rotation | Values loaded from environment into .NET user-secrets outside the repo; `AddPayPalServerSdkClient` builds options once on first resolution and holds the singleton, so rotation requires a process restart. |
| 3 | Total timeout budget | `options.Timeout = 15s` per attempt, `MaxRetries = 1`; worst case ≈31s per SDK call plus one token request; reconciliation wraps the whole report in a 90s linked CTS and honours `RequestAborted`. |
| 4 | Write-retry ownership | SDK may resend POST on 408/425/429/503 and once after OAuth 401; it does not resend POST on 500/transport/timeout. Our DB claims and deterministic `PayPalRequestId` values make the allowed resends harmless; transport failures are settled by re-read/retry with the same key. |
| 5 | Idempotency & ambiguous writes | Real keys: `PayPalRequestId` on CreateOrder/Authorize/Capture/Reauthorize/Void/Refund/CreatePaymentToken; refund key = caller key; no key for DeletePaymentToken (DELETE is idempotent) or GETs. The injected `Idempotency-Key` header is not cited. |
| 6 | Observability | Info on order/payment/refund transitions; Warning on provider rejection with PayPal `name`, first `details[].issue`, `debug_id`; Error on unknown/transport outcomes. No card data or tokens logged. |
| 7 | Sensitive data | Pay/save-card request models carry PAN/CVV. `LogRequestBody` stays false, `LogRequestHeaders`/`LogResponseHeaders` false, DI supplies `LoggerFactory` (disables `PAY_PAL_SERVER_SDK_LOG`); our logs never echo bodies. Full card data is never persisted. |
| 8 | Environment selection | Only `ServerEnvironment.Sandbox` exists; every deployment sets `PayPal:Environment=sandbox`. `PayPal:BaseUrl` (when set) replaces `Default.Sandbox.BaseUrl` for every call including the token request. No live host is ever selected by this build. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. |
| 10 | Partial results | Reconciliation returns `IsTruncated`, `PagesRead`, and per-window totals from `SearchResponse.TotalPages`/`TotalItems`; a page cap never silently truncates. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Pay order (CreateOrder+Authorize) | `PaymentOperationClaims` table, string PK `pay:{orderId}` | primary-key conflict on `SaveChanges` | `PaymentService.TryClaimAsync` returns false; caller returns current payment if authorized, else 409 in-progress | `PayPalPaymentService.PayAsync`: `TryClaimAsync($"pay:{orderId}")` then `Orders.CreateOrder` + `Orders.AuthorizeOrder` |
| Fulfil order (Reauthorize+Capture) | `PaymentOperationClaims`, `fulfil:{orderId}` | primary-key conflict | `TryClaimAsync`; captured returns current, otherwise 409 | `PayPalPaymentService.FulfilAsync`: `TryClaimAsync($"fulfil:{orderId}")` then `RenewAuthorizationAsync` + `CaptureAsync` |
| Cancel order (Void) | `PaymentOperationClaims`, `cancel:{orderId}` | primary-key conflict | `TryClaimAsync`; cancelled returns current, otherwise 409 | `PayPalPaymentService.CancelAsync`: `TryClaimAsync($"cancel:{orderId}")` then `Payments.VoidPayment` |
| Refund (per order serialization) | `PaymentOperationClaims`, `refund-lock:{orderId}` | primary-key conflict | `TryClaimAsync`; 409 refund-in-progress | `PayPalPaymentService.RefundAsync`: `TryClaimAsync($"refund-lock:{orderId}")` then `Payments.RefundCapturedPayment` |
| Refund (same caller key) | `PaymentRefunds` composite PK `(OrderPaymentId, IdempotencyKey)` | primary-key conflict | `SaveChanges` catch loads the existing refund and returns it | `PayPalPaymentService.RefundAsync`: insert `PaymentRefund`, catch duplicate key, return stored `RefundId` |
| Save card (same shopper/card) | `PaymentOperationClaims`, `savecard:{buyerId}:{last4}:{expiry}` | primary-key conflict | `TryClaimAsync`; returns the existing saved card if present, else 409 in-progress | `PayPalPaymentService.SaveCardAsync`: `TryClaimAsync(claimKey)` then `Vault.CreatePaymentToken` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `SearchTransactions` per 31-day window | `page_size` (max 500), `total_pages`; hard cap 1000 pages/window | `ReconciliationReport.IsTruncated = true` and `PagesRead` returned to the caller | `PayPalPaymentService.ReconcileAsync`: loops `page <= TotalPages`, sets `truncated` at `SearchPageCap`, returns `pagesRead` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateOrder` | retry `CreateOrder` with the same `PayPalRequestId`; then `GetOrder` | `eshop-pay-{orderId}-{paymentSuffix}` / returned order id | `PayPalPaymentService.PayAsync`: `CreateOrder` retry in the `SdkConnectionException` catch | live sandbox verification |
| `AuthorizeOrder` | `GetOrder` | PayPal order id; inspect `purchase_units[].payments.authorizations[]` | `PayPalPaymentService.PayAsync` catch -> `TryRecoverAuthorizationAsync` | live sandbox verification |
| `CaptureAuthorizedPayment` | `GetOrder` (captures) then `GetCapturedPayment` | PayPal order id / capture id | `PayPalPaymentService.CaptureAsync` catch -> `TryRecoverCaptureAsync` | `CaptureConnectionFailureSettlesViaGetOrder` |
| `ReauthorizePayment` | `GetAuthorizedPayment` | authorization id | `PayPalPaymentService.RenewAuthorizationAsync` catch -> `TryGetAuthorizationAsync` | `FulfilRenewsExpiredAuthorizationThenCaptures` |
| `VoidPayment` | `GetAuthorizedPayment` | authorization id | `PayPalPaymentService.CancelAsync` catch -> `TryGetAuthorizationAsync` | live sandbox verification |
| `RefundCapturedPayment` | retry `RefundCapturedPayment` with the same `PayPalRequestId`, then `GetRefund` | caller idempotency key / refund id | `PayPalPaymentService.RefundAsync` catch marks `UNKNOWN`; retry re-attempts with the same key | `RefundConnectionFailureMarksUnknownAndRetrySettles` |
| `CreatePaymentToken` | `ListCustomerPaymentTokens` | `merchant_customer_id` + last4/expiry | `PayPalPaymentService.SaveCardAsync` catch -> `TryRecoverSavedCardAsync` | live sandbox verification |
| `DeletePaymentToken` | `GetPaymentToken` (404 means already gone) | vault id | `PayPalPaymentService.SettleDeleteCardAsync` | `DeleteConnectionFailureTreatsMissingTokenAsDeleted` |

## 6. Assumptions & Blockers

- Assumption: the caller identity for shopper scoping is the JWT `ClaimTypes.Name` (the username), matching the existing token issuer; the Web cookie is irrelevant to PublicApi.
- Assumption: `POST /api/orders` accepts optional shipping-address fields; when omitted a neutral placeholder address is stored because the existing `Order` aggregate requires one.
- Assumption: the sandbox business account is enabled for direct card payments and direct `CreatePaymentToken` vaulting, as the task states; if PayPal answers a card payment with a browser-approval contingency the service returns a clear operator/shopper error and does not build an approval round-trip.
- Assumption: in-memory EF enforces primary-key conflicts for the claim/refund tables (verified by `ConcurrentFulfilCallsCaptureOnlyOnce`); production SQL Server enforces them natively via the `PayPalPayments` migration.
- No blockers: the map covers every operation required (orders, payments, vault, transaction search). Direct `CreatePaymentToken` vaulting and saved-card `vault_id` authorization both succeeded against the sandbox with no browser approval.

## 7. Source labels

Rows above cite `map/operations/*.md` and the map-named source files. Application design decisions are marked in §5/§6. No `UNVERIFIED` provider contract is relied on; runtime behaviour of direct card vaulting/authorization is verified live during step 10.
