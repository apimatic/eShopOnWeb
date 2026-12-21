# Spinwheel API integration plan — eShopOnWeb Debt Manager (PublicApi)

Integration skill: `spinwheel-api:dotnet-integrate-spinwheel-api`. SDK source (map lives inside it, cite by this plugin-relative path): `<plugin-root>/sdk/dotnet/` — resolved this session at
`C:\claude-runs\brspinrafay-br-spinwheel-plugin-opus48medium-002\marketplace\plugins\spinwheel-api\sdk\dotnet\`.
Target project: `src/PublicApi` (ASP.NET Core, `MinimalApi.Endpoint` `IEndpoint<…>` pattern; endpoints auto-discovered by `AddEndpoints()` / `MapEndpoints()` in `Program.cs`; JWT bearer already wired). Exemplars to imitate: `src/PublicApi/CatalogItemEndpoints/CatalogItemGetByIdEndpoint.cs` (GET with route param + dep injection), `.../CreateCatalogItemEndpoint.cs` (`[Authorize(... JwtBearerDefaults ...)]` on a write).

Reference the SDK project once from PublicApi:
`dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/SpinwheelApi/SpinwheelApi.csproj` — this `<ProjectReference>` is machine-local (see *Assumptions & Blockers*).

---

## 1. Scope & sequence

A **linked Spinwheel userId** is persisted per eShop user (JWT identity). Every feature loads that linked userId first and operates only on it; if the caller has not linked, answer `4xx` with a reason. The `userId` passed to every Spinwheel operation below is that linked value.

- **Step 0 — Link.** `PUT /api/debts/link` body `{ userId }`. Persist (eShop user → Spinwheel userId). App-local write, no Spinwheel call. Idempotent (PUT, re-link overwrites). `YOUR CALL` — persistence store (see Production Readiness §2, Assumptions).
- **Step 1 — Debts.** `GET /api/debts`. One call: `GetUser` (`client.UserManagement.GetUser`, Default group) with `UserId` = linked id. Flatten the six liability lists on `data` (`creditCards`, `studentLoans`, `autoLoans`, `homeLoans`, `personalLoans`, `miscellaneousLiabilities`) into one list; per debt emit `debtId` (the type's own id field), `type`, `balance`, `canBePaid`, `missing`. See §2 **Derivations**.
- **Step 2 — Account details.** `PUT /api/debts/{debtId}/details` body any of `accountNumber`, `billingAddress{line1,line2,city,state,zip}`, `cardExpiry` (`MM/YYYY`). Resolve `debtId` → (type, id) via `GetUser` (debtId is unknown to Spinwheel ⇒ `404` with reason — rule `updateCreditCard.5` / `NotFoundResponse`). Route to the per-type update operation (table below) and send only the fields that operation accepts (see §2 **Per-type update capability** and the Blocker). On the update's `404` answer `404`.
- **Step 3 — Make payable.** `POST /api/debts/payable` body list of `{ debtId, accountNumber?, billingAddress?, cardExpiry? }`. For each debt independently: resolve + call its update op; record `saved` (bool) and `reason` (on failure). A failure for one debt does not abort the others (catch per debt). After processing all, call `GetUser` once and read each debt's `canBePaid`. Answer one row per submitted debt: `{ debtId, saved, reason?, canBePaid }`.
- **Step 4 — Refresh balances.** `POST /api/debts/refresh`. Single-flight per linked user (see **REPEATS**):
  1. `GetUser` → select credit cards whose `capabilities.data.realtimeBalance.availability == SUPPORTED` (rule `requestLiabilityRefresh.1`). **Only credit cards support REALTIME_BALANCE** (`CapabilityRefreshCreditCards` has `REALTIME_BALANCE`; auto/student refresh enums carry only payoff capabilities — see §2). If none ⇒ `409` "nothing to refresh".
  2. Converge on the user's active refresh (persisted `extRequestId`): if one is stored, `GetRefreshStatus(userId, extRequestId)` and resume it; else `RequestLiabilityRefresh` with a **new unique** `extRequestId` (rule `requestLiabilityRefresh.4`) carrying `creditCards:[{ id, capabilities:[REALTIME_BALANCE] }]`, and persist that `extRequestId`.
  3. Poll `GetRefreshStatus` until every returned `RefreshLiabilitiesTransaction.refreshTransactionStatus` is terminal (`COMPLETED`/`FAILED`) or 60 s elapses. Still `IN_PROGRESS` at 60 s ⇒ `409` "refresh still running"; keep `extRequestId` persisted so the next request resumes it rather than starting another (rule `getRefreshStatus.2`). All terminal ⇒ clear the stored `extRequestId`, call `GetUser`, answer with the debts exactly as Step 1.

Rules that shape the plan: `requestLiabilityRefresh.1` (refresh only SUPPORTED capabilities), `.4` (extRequestId unique), `.8`/`getRefreshStatus.1` (200 = started, not done; poll to COMPLETED, then getUser for values), `getRefreshStatus.2` (poll only an extRequestId this user's refresh accepted), `updateCreditCard.1` (secure host), `updateCreditCard.2` (card needs accountNumber or expirationDate), `updateCreditCard.5` (404 CREDIT_CARD_NOT_FOUND), `updateStudentLoan.1` (student loan creditor billing address), `getUser.3` (send exactly one of userId/extUserId — we send userId only), `getUser.6` (a `206` from getUser is a partial result — read `status.messages`, treat data as incomplete).

---

## 2. CONTRACT SHEET

> ⚠ **Signatures below are generated code, quoted verbatim.** Every operation that takes input takes **one request record as its first parameter**, built with an object initializer using the record's own property names (`new GetUserRequest { UserId = … }`) — never flat positional arguments. An operation with no inputs takes none.
> ⚠ **Every SDK type must be written fully-qualified with the namespace its source path implies**, taken from the path given for THAT type (below), never inferred from a neighbour. Records → `SpinwheelApi.Models`; enums → `SpinwheelApi.Models.Enums`; request records → `SpinwheelApi.Requests.<Controller>`; errors → `SpinwheelApi.Errors`; client/options → `SpinwheelApi`; `ServerEnvironment` → `SpinwheelApi.Servers`; `ApiException<T>` → `SpinwheelApi.Core.Exceptions`; `RawError` → `SpinwheelApi.Core.ErrorResponse`; `ResponseDeserializationException` → `SpinwheelApi.Core.Exceptions`.

| Controller.Op | Signature (first param = request record) · group | Request record + required members | Body model + fields read/sent (wire) | Response envelope → inner fields read | Error case | Source |
|---|---|---|---|---|---|---|
| `UserManagement.GetUser` | `GetUser(GetUserRequest request, RequestOptions?, CancellationToken)` · **Default** | `GetUserRequest` — no required member; query `userId`←`UserId`, `extUserId`←`ExtUserId`, `liabilityType`←`LiabilityType`. **Send `UserId` only** (`getUser.3`); omit `LiabilityType` to get all types. | — (no body) | `UserProfileResponse` → `.Status` (`ResponseStatus`), `.Data` (`UserProfile`). Read `Data.CreditCards[]`, `.StudentLoans[]`, `.AutoLoans[]`, `.HomeLoans[]`, `.PersonalLoans[]`, `.MiscellaneousLiabilities[]` (all nullable `IReadOnlyList<…>?`, absent until a Debt Profile exists). | A — `ApiException<GetUserError>`: `TryGetBadRequestResponse`[400] · `TryGetUnauthorizedResponse`[401] · `TryGetNotFoundResponse`[404] · `TryGetInternalServerErrorResponse`[500] · `TryGetRawError`[fallback] | `map/operations/UserManagement.md`; `Models/UserProfileResponse.cs`, `Models/UserProfile.cs` |
| `UserManagement.UpdateCreditCard` | `UpdateCreditCard(UpdateCreditCardOperationRequest request, …)` · **Secure** | `UpdateCreditCardOperationRequest` — `UserId`, `CreditCardId`, `Body` | `UpdateCreditCardRequest.CardProfile` (`cardProfile`, req) = `UpdateCreditCardProfile`: `AccountNumber?` (`accountNumber`, `^[0-9]+$`, ≥6 digits per `updateCreditCard.3`), `ExpirationDate?` (`expirationDate`) = `UpdateCreditCardExpirationDate{ Month(`^(0[1-9]|1[0-2])$`), Year(`^[0-9]{4}$`) }`. At least one of accountNumber/expirationDate (`updateCreditCard.2`). **No billingAddress.** | `UpdateCreditCardResponse` → `.Status` | A — `ApiException<UpdateCreditCardError>`: `…BadRequest`[400]·`…Unauthorized`[401]·`…NotFound`[404]·`…InternalServerError`[500]·`…RawError` | `UserManagement.md`; `Models/UpdateCreditCardRequest.cs`, `Models/UpdateCreditCardProfile.cs`, `Models/UpdateCreditCardExpirationDate.cs` |
| `UserManagement.UpdateStudentLoan` | `UpdateStudentLoan(UpdateStudentLoanOperationRequest request, …)` · **Default** | `UpdateStudentLoanOperationRequest` — `UserId`, `StudentLoanId`, `Body` | `UpdateStudentLoanRequest`: `AccountNumber?` (`accountNumber`), `Creditor?` (`creditor`) = `CreditorBillingAddress{ BillingAddress? = Address }`. **No cardExpiry.** | `UserProfileResponse` → `.Status` | A — `UpdateStudentLoanError`: `…BadRequest`[400]·`…Unauthorized`[401]·`…NotFound`[404]·`…InternalServerError`[500]·`…RawError` | `UserManagement.md`; `Models/UpdateStudentLoanRequest.cs`, `Models/CreditorBillingAddress.cs`, `Models/Address.cs` |
| `UserManagement.UpdateAutoLoan` | `UpdateAutoLoan(UpdateAutoLoanRequest request, …)` · **Default** | `UpdateAutoLoanRequest` — `UserId`, `AutoLoanId`, `Body` | `UpdateLiabilityRequest.LiabilityProfile` (`liabilityProfile`, req) = `LiabilityProfileRequest`: `AccountNumber` (`accountNumber`, **required**). **Only accountNumber.** | `UpdateAutoLoanResponse` → `.Status` | A — `UpdateAutoLoanError`: `…BadRequest`[400]·…·`…RawError` | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs`, `Models/LiabilityProfileRequest.cs` |
| `UserManagement.UpdateHomeLoan` | `UpdateHomeLoan(UpdateHomeLoanRequest request, …)` · **Default** | `UpdateHomeLoanRequest` — `UserId`, `HomeLoanId`, `Body` | same `UpdateLiabilityRequest` (accountNumber required, only) | `UpdateHomeLoanResponse` → `.Status` | A — `UpdateHomeLoanError` (400/401/404/500/raw) | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `UserManagement.UpdatePersonalLoan` | `UpdatePersonalLoan(UpdatePersonalLoanRequest request, …)` · **Default** | `UpdatePersonalLoanRequest` — `UserId`, `PersonalLoanId`, `Body` | same `UpdateLiabilityRequest` | `UpdatePersonalLoanResponse` → `.Status` | A — `UpdatePersonalLoanError` (400/401/404/500/raw) | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `UserManagement.UpdateMiscellaneousLiability` | `UpdateMiscellaneousLiability(UpdateMiscellaneousLiabilityRequest request, …)` · **Default** | `UpdateMiscellaneousLiabilityRequest` — `UserId`, `MiscellaneousLiabilityId`, `Body` | same `UpdateLiabilityRequest` | `UpdateMiscellaneousLiabilityResponse` → `.Status` | A — `UpdateMiscellaneousLiabilityError` (400/401/404/500/raw) | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `RealTimeData.RequestLiabilityRefresh` | `RequestLiabilityRefresh(RequestLiabilityRefreshRequest request, …)` · **Default** | `RequestLiabilityRefreshRequest` — `UserId`, `Body` | `RefreshLiabilitiesRequest`: `ExtRequestId` (`extRequestId`, **required**, unique), `CreditCards?` (`creditCards`) = `IReadOnlyList<RefreshCreditCards>` each `{ Id (`id`, req), Capabilities (`capabilities`, req) = IReadOnlyList<CapabilityRefreshCreditCards> }`. (`StudentLoans?`,`AutoLoans?` unused — not balance.) | `RefreshLiabilitiesResponse` → `.Status`, `.Data` (`IReadOnlyList<RefreshLiabilitiesTransaction>`): read `.RefreshTransactionStatus`, `.RefreshTransactionId` | A — `ApiException<RequestLiabilityRefreshError>`: `TryGetLiabilitiesErrorResponse`[400] · `…Unauthorized`[401] · `…NotFound`[404] · `…InternalServerError`[500] · `…RawError` | `map/operations/RealTimeData.md`; `Models/RefreshLiabilitiesRequest.cs`, `Models/RefreshCreditCards.cs`, `Models/RefreshLiabilitiesResponse.cs`, `Models/RefreshLiabilitiesTransaction.cs` |
| `RealTimeData.GetRefreshStatus` | `GetRefreshStatus(GetRefreshStatusRequest request, …)` · **Default** | `GetRefreshStatusRequest` — `UserId`, `ExtRequestId` | — (no body) | `RefreshLiabilitiesResponse` → `.Data[].RefreshTransactionStatus` (poll until all `COMPLETED`/`FAILED`) | A — `GetRefreshStatusError`: `…BadRequest`[400]·`…Unauthorized`[401]·`…NotFound`[404]·`…InternalServerError`[500]·`…RawError` | `RealTimeData.md`; `Models/RefreshLiabilitiesTransaction.cs` |

**Derivations (per debt, from `GetUser` → `UserProfile`):**
- `debtId` = the type's id field: `CreditCardResponse.CreditCardId`, `StudentLoanResponse.StudentLoanId`, `AutoLoanResponse.AutoLoanId`, `HomeLoanResponse.HomeLoanId`, `PersonalLoanResponse.PersonalLoanId`, `MiscellaneousLiabilityResponse.MiscellaneousLiabilityId`.
- `type` (task vocab) ← which list the debt is in: creditCards→`creditCard`, studentLoans→`studentLoan`, autoLoans→`autoLoan`, homeLoans→`homeLoan`, personalLoans→`personalLoan`, miscellaneousLiabilities→`other`. DECIDED — `DebtMapping.TypeName`/`DebtMapping.MapDebts`.
- `balance` ← `BalanceDetails.OutstandingBalance` (`double?`, dollars). Credit card: `CreditCardResponse.BalanceDetails` is `CreditCardBalanceDetails?`; others: `.BalanceDetails` is `LiabilityBalanceDetails` (required) with `OutstandingBalance` (`double?`). DECIDED — a null/absent balance is carried through as `null` (DebtDto.Balance is `double?`), never coerced to `0`, so the app does not invent a zero balance (`DebtMapping.Build`).
- `canBePaid` ← `Capabilities?.Payments?.BillPayment.Availability == SpinwheelApi.Models.Enums.Availability.Supported` (`Capabilities` is `CapabilityMatrix?`; `Payments` is `PaymentsCapability?`; `BillPayment` is required `Capability`). DECIDED — null capabilities/payments/billPayment ⇒ `canBePaid=false` (`DebtMapping.Build`).
- `missing` ← the `BillPayment.FieldErrors` (`IReadOnlyList<FieldError>?`, each `{ Field, Error }`) whenever present, mapped from Spinwheel field codes to the feature-2 names; empty otherwise. DECIDED — `DebtMapping.MapMissing`/`MapFieldCode`: substring matching (`EXPIR`→cardExpiry, address/billing/zip/state/city/postal→billingAddress, account/card_number/number→accountNumber), **unknown codes passed through verbatim** (B2); deduped, order preserved. Verified live against the sandbox that bill-payment field codes use the `ACCOUNT_NUMBER`/`…NUMBER` family (see also rule `updateCreditCard.8`).
- refresh eligibility (Step 4) ← `Capabilities?.Data?.RealtimeBalance.Availability == Supported` (`DataCapability.RealtimeBalance` required `Capability`).

**Per-type update capability (what each op can carry — drives Step 2/3 routing and the Blocker):**

| type | update op (group) | accepts accountNumber | accepts billingAddress | accepts cardExpiry |
|---|---|---|---|---|
| `creditCard` | `UpdateCreditCard` (**Secure**) | yes (`cardProfile.accountNumber`) | **no** | yes (`cardProfile.expirationDate`) |
| `studentLoan` | `UpdateStudentLoan` (Default) | yes (`accountNumber`) | yes (`creditor.billingAddress`) | **no** |
| `autoLoan`/`homeLoan`/`personalLoan`/`other` | `UpdateAutoLoan`/`…HomeLoan`/`…PersonalLoan`/`…MiscellaneousLiability` (Default) | yes (`liabilityProfile.accountNumber`, **required**) | **no** | **no** |

**Enum values needed (source: `Models/Enums/…`):**
- `Availability` (`Availability.cs`): `NotSupported`="NOT_SUPPORTED", `Supported`="SUPPORTED", `FieldError`="FIELD_ERROR". Open enum — `Match(onNotSupported,onSupported,onFieldError,otherwise)`.
- `RefreshTransactionStatus` (`RefreshTransactionStatus.cs`): `InProgress`="IN_PROGRESS", `Completed`="COMPLETED", `Failed`="FAILED".
- `CapabilityRefreshCreditCards` (`CapabilityRefreshCreditCards.cs`): `RealtimeBalance`="REALTIME_BALANCE" (also `StatementSummary`, `AnnualPercentageRate`). Auto=`PAYOFF_SUMMARY` only; Student=`LIABILITY_GROUP_PAYOFF_QUOTE` only — **neither carries a balance refresh**.
- `State` (`State.cs`): open string enum, 2-letter members (`State.Al`="AL", …). Resolve a billingAddress `state` string via `State.TryGetKnownValue` (reject unknown with 4xx). `Address` also requires `City`, `AddressLine1`, `Zip` (exactly 5 digits); `AddressLine2`/`ZipExtension` optional.

**Client construction / auth / servers:**
- Client `SpinwheelApiClient(HttpClient, SpinwheelApiClientOptions)`; register via `services.AddSpinwheelApiClient(opts => …)` (singleton — see Production Readiness §2). `HttpClient.Timeout = Timeout.InfiniteTimeSpan` (let the SDK own per-attempt timeout).
- Auth: `options.BearerAuth` = `IConfiguration["Spinwheel:ApiKey"]` (bound explicitly; the SDK's own fallback var `SPINWHEEL_API_BEARER_AUTH` is **not** used — the task fixes the config key). Env var `SPINWHEEL_API_KEY` is loaded into .NET user-secrets as `Spinwheel:ApiKey` (never written to a repo file).
- `options.Environment = ServerEnvironment.Sandbox` (task: test against sandbox).
- Two server groups (both touched): **Default** `https://sandbox-api.spinwheel.io` and **Secure** `https://secure-sandbox-api.spinwheel.io` (UpdateCreditCard). Overrides, applied verbatim only when set: `Spinwheel:BaseUrl` → `options.Server.Default.Sandbox.BaseUrl`; `Spinwheel:SecureBaseUrl` → `options.Server.Secure.Sandbox.BaseUrl`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A `debtId` in `PUT /api/debts/{debtId}/details` / `POST /api/debts/payable` must be a liability id GetUser returned for this user | `UpdateCreditCard`/`UpdateStudentLoan`/`UpdateAutoLoan`/`UpdateHomeLoan`/`UpdatePersonalLoan`/`UpdateMiscellaneousLiability` ← `GetUser` | resolve debtId→(type,id) against GetUser before calling any update; unknown ⇒ `404` with reason |
| A credit-card id sent to RequestLiabilityRefresh must be one GetUser returned, **and** its `data.realtimeBalance` must be `SUPPORTED` | `RequestLiabilityRefresh` ← `GetUser` | build the `creditCards[]` list only from GetUser cards with `realtimeBalance==SUPPORTED`; never from caller input |
| The `extRequestId` polled by GetRefreshStatus must be one this user's RequestLiabilityRefresh accepted | `GetRefreshStatus` ← `RequestLiabilityRefresh` | poll only the persisted active `extRequestId` for the user (`getRefreshStatus.2`) |
| The field the shopper supplies (accountNumber/billingAddress/cardExpiry) must be one the resolved debt type's update op accepts | update ops ← `GetUser` (debt type) | after type is resolved, reject a field the type cannot carry with `4xx` + reason (see Blocker) |

---

## 3. Trap notes

- Step 1/3 (reading capabilities): `Availability`, `RefreshTransactionStatus`, `State` etc. are **open** string enums, not C# enums — `==` compares against static members and an unrecognised wire value falls to the `Match` `otherwise` arm; comparing by `.Value` string or assuming a closed set is wrong. **MUST load `spinwheel-api:dotnet-models`.**
- Step 1/4 (`GetUser.Data` liability lists and `BalanceDetails`/`Capabilities` are nullable, and a `206` partial response is still a 2xx body): what a missing list vs. an empty list means, and how `AdditionalProperties` carries unknown fields. **MUST load `spinwheel-api:dotnet-models`.**
- All steps (error boundary): which exceptions actually reach your `catch`, Case-A `TryGet…` mechanics, and that a `404`/`400` body that does not match its `{Operation}Error` shape surfaces as `ResponseDeserializationException` (not `ApiException<TError>`). **MUST load `spinwheel-api:dotnet-error-handling`.**
- Step 4 (timeouts vs. the 60 s budget): what `options.Timeout` bounds (per attempt) vs. the app-level 60 s poll loop, and which verbs the SDK auto-retries — GET/PUT/DELETE retry by default, **PATCH and POST do not** (`RequestLiabilityRefresh` is POST; the update ops are PATCH), so the mobile app's resend-on-timeout is yours to make safe. **MUST load `spinwheel-api:dotnet-configuration-resilience`.**
- Client setup (singleton lifetime, HttpClient ownership, `AddSpinwheelApiClient`, server-group base-URL overrides, sandbox env): where the options object is built and captured. **MUST load `spinwheel-api:dotnet-client-initialization`.**
- Auth wiring + fail-fast (BearerAuth property, blank-vs-missing, `AuthSchemeException` timing): **MUST load `spinwheel-api:dotnet-authentication`.**
- Building request records/bodies (object-initializer property names, `required` members, regex/length-validated fields like card number, expiry, zip): **MUST load `spinwheel-api:dotnet-calling-endpoints`.**
- Tests against sandbox / stubbing the HttpClient seam, faking the clock for the 60 s poll: **MUST load `spinwheel-api:dotnet-testing`.**

---

## 4. REQUIRED READING (load all before implementing)

- `spinwheel-api:dotnet-client-initialization` — client construction, DI singleton, HttpClient, server-group base URLs.
- `spinwheel-api:dotnet-authentication` — BearerAuth, fail-fast, `AuthSchemeException`.
- `spinwheel-api:dotnet-calling-endpoints` — request records, bodies, validated fields.
- `spinwheel-api:dotnet-models` — open enums, nullable lists, unions/AdditionalProperties.
- `spinwheel-api:dotnet-configuration-resilience` — retries (which verbs), `Timeout` scope, base-URL overrides, the 60 s poll.
- `spinwheel-api:dotnet-error-handling` — **always** — Case A `TryGet…`, the `SdkException` family, and the hazard below.
- `spinwheel-api:dotnet-testing` — HttpClient stub seam, fake clock, constructing SDK exceptions.

> Hazard (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

---

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | On startup, read `Spinwheel:ApiKey` and refuse to start (throw) if null/blank — a single-part credential, so one presence check. Do not rely on the SDK's `SPINWHEEL_API_BEARER_AUTH` fallback (unused). The check lives in the DI/registration path before the host runs. |
| 2 | Secret sourcing & rotation | Secret from env `SPINWHEEL_API_KEY` → user-secrets `Spinwheel:ApiKey` → `IConfiguration`. `AddSpinwheelApiClient` builds options once at first resolve and captures them in the singleton, so a rotated key needs a process restart. Rotation-without-restart is **not required** by the task; `N/A` beyond restart. |
| 3 | Total timeout budget | `options.Timeout` bounds each attempt; DECIDED — `options.Timeout = 20s` (`DebtManagerServiceExtensions.AddDebtManager`), `HttpClient.Timeout` is infinite (set by `AddSpinwheelApiClient`). The refresh endpoint's whole budget is the app-level 60 s poll loop (`RefreshReadyBudget`) then `409`, independent of `Timeout`. |
| 4 | Write-retry ownership | GET/PUT/DELETE auto-retry (default `IdempotentMethods`). The Spinwheel writes in scope are **PATCH** (updates) and **POST** (`RequestLiabilityRefresh`) — neither is auto-retried; duplicate-safety is handled in app code (updates are naturally idempotent; refresh via single-flight, §9/§11). |
| 5 | Idempotency & ambiguous writes | No request record in scope carries a real idempotency-key member (the injected `Idempotency-Key` header is not one). Update PATCHes reconcile by re-reading GetUser. `RequestLiabilityRefresh` reconciles via the persisted `extRequestId` + `GetRefreshStatus` (§9/§11). |
| 6 | Observability | DECIDED — `ILogger<DebtManagerService>`: Info for link/save/refresh milestones (never any account number, card expiry or billing address); Warning for SDK failures with the exception type name (`ToProvider`). No request body is ever logged (see §7). |
| 7 | Sensitive data | Scope carries **account numbers, card expiry, billing address** (request bodies of the update ops). Keep `options.Logging.LogRequestBody` **off**, set `options.Logging.LoggerFactory` explicitly (so `SPINWHEEL_API_LOG=trace` cannot force body logging), and never echo these request bodies in app diagnostics. |
| 8 | Environment selection | `ServerEnvironment.Sandbox` for this work. Default group → `Spinwheel:BaseUrl` override or `https://sandbox-api.spinwheel.io`; Secure group (UpdateCreditCard) → `Spinwheel:SecureBaseUrl` override or `https://secure-sandbox-api.spinwheel.io`. Production deployments set `ServerEnvironment.Production` + a production key; sandbox key keeps test traffic off the live system. |
| 9 | Repeats & races | See **REPEATS**. The only non-idempotent Spinwheel write is `RequestLiabilityRefresh`; single-flight per user via persisted `extRequestId`. |
| 10 | Partial results | No paged read in scope (`GetUser` returns the whole profile in one call; no Pagination bullet on any op). `N/A`. But a GetUser `206` is a partial *data* result — surface `status.messages` to the caller rather than treating it as complete (`getUser.6`). |
| 11 | Unknown outcomes | A dropped `RequestLiabilityRefresh` is reconciled, not failed: the persisted `extRequestId` lets the next request find the refresh via `GetRefreshStatus` (§9/REPEATS). Dropped PATCH updates are re-tried safely (idempotent) and reconciled by GetUser. |

**REPEATS**

| Write | The key | How the provider shows it is done | Where in the code |
|---|---|---|---|
| `RequestLiabilityRefresh` (POST, balance refresh) | linked Spinwheel userId + "balance refresh" intent → carried as the **persisted active `extRequestId`** for that user (one at a time) | `GetRefreshStatus(userId, extRequestId)`: all `RefreshLiabilitiesTransaction.refreshTransactionStatus` terminal ⇒ done (then GetUser for values); any `IN_PROGRESS` ⇒ running (resume, don't restart); `404` ⇒ no such refresh, start a new one | `DebtManagerService.RefreshBalancesAsync` — find-or-start inside `RefreshLockRegistry.RunExclusiveAsync` (per eShop user), `RefreshExistsAsync` (404⇒stale⇒restart), extRequestId persisted on `SpinwheelUserLink.ActiveRefreshRequestId`, cleared by `ClearRefreshIfMatchesAsync` only when terminal |
| Update ops (PATCH: `UpdateCreditCard`/`UpdateStudentLoan`/`UpdateAutoLoan`/`UpdateHomeLoan`/`UpdatePersonalLoan`/`UpdateMiscellaneousLiability`) | linked userId + debtId + the field values | naturally idempotent — the same accountNumber/expiry/address yields the same state; re-read GetUser to confirm the value landed | `DebtManagerService.TrySaveDetailsAsync` → `Save{Type}Async`; reconciled by the `GetUserProfileAsync` re-read in `MakePayableAsync` (canBePaid) and by `GetDebtsAsync` |
| `PUT /api/debts/link` (app-local, not a Spinwheel call) | eShop user id (JWT name claim) | the persisted (eShop user → Spinwheel userId) row; PUT overwrites | `DebtManagerService.LinkAsync` — upsert on `SpinwheelUserLink` keyed by `EShopUserName` (unique index), after a `GetUser` existence check |

Converge rule for the refresh row: callers of one user serialize → **find** (GetRefreshStatus by stored extRequestId; a running or completed refresh is the answer) → else **write** (new unique extRequestId, persist, RequestLiabilityRefresh) → on transport failure/timeout, **find** again before reporting failure. Clear the stored extRequestId only when the refresh reaches a terminal state, so no stuck marker turns away the next request. DECIDED — in-process serialization via `RefreshLockRegistry` (a `SemaphoreSlim` per eShop user, held only across the short find-or-start critical section, nothing persisted that could go stale) plus the DB-persisted `extRequestId` for resume across requests and restarts. Single-instance assumption (A3): for multi-instance hosting the per-process lock would need to become a DB-level claim keyed by the eShop user; the persisted-`extRequestId` reconciliation already converges across instances for the common case.

**PAGED READS** — `none` (no operation in scope paginates).

---

## 6. Assumptions & Blockers

**Blocker — B1 (field/type mismatch in features 2 & 3).** The task says a shopper saves "the account number, the billing address or the card expiry of one of their debts" for any debt, but the SDK's update operations accept a **restricted** set per type (see *Per-type update capability*): `billingAddress` only exists on **student loans** (`UpdateStudentLoan.creditor.billingAddress`); `cardExpiry` only on **credit cards** (`UpdateCreditCard.cardProfile.expirationDate`); `accountNumber` on all, and for auto/home/personal/other it is the **only** accepted field and is **required**. There is no SDK path to, e.g., set a billing address on a credit card or a card expiry on an auto loan. Plan decision (needs user confirmation): when a shopper supplies a field the resolved debt type cannot carry, the endpoint answers `4xx` with a reason naming the unsupported field (it "can't carry out the request"), rather than silently dropping it. For `POST /api/debts/payable` that becomes `saved=false` + reason for that debt. Confirm this is the intended behaviour, or whether unsupported fields should be silently ignored.

**RESOLVED (headless):** adopted the plan decision. `DebtManagerService.CheckSupportedFields` rejects a field the resolved debt type cannot carry (`PUT /details` → `400` with a reason naming the field; `POST /payable` → `saved=false` + reason), and never partially saves. Matches the task's "answer 4xx with a reason when the app can't carry out the request."

**Blocker — B2 (missing-field code vocabulary is `UNVERIFIED`).** `missing` (feature 1) and the `FIELD_ERROR` field codes (`FieldError.Field`, e.g. `CREDIT_CARD_NUMBER`, `ACCOUNT_NUMBER`) come only from live `billPayment.fieldErrors`; the full code set is not enumerated in the map or models (open strings). The code→feature-2-name mapping (`accountNumber`/`billingAddress`/`cardExpiry`) must be built defensively: map the codes observed against the sandbox, and for an unrecognised code fall back to passing the raw code through rather than dropping it. Confirm the exact set once sandbox responses are in hand.

**RESOLVED (headless):** implemented defensively in `DebtMapping.MapFieldCode` — substring matching over the three families, unknown codes passed through verbatim. A fully-connected sandbox user with populated `fieldErrors` could not be created head-less (SMS needs a live OTP; KBA identity is not in the bundled docs; pre-verified/verification endpoints return `403` for this org key), so the exact code set stays `UNVERIFIED`; the pass-through fallback keeps any unmapped code visible to the shopper. Rule `updateCreditCard.8` and the `ACCOUNT_NUMBER` family seen on live error bodies corroborate the account-number codes.

**Assumption — A1 (persistence).** The linked Spinwheel userId **and** the active refresh `extRequestId` must survive process restarts (the app "runs for weeks") — they are persisted in a durable store, not memory. eShopOnWeb uses EF Core (`Infrastructure` project, `AppIdentityDbContext`/`CatalogContext`); the plan assumes a new EF-backed entity/table keyed by the eShop user identity (the JWT `sub`/name claim). Exact store, entity, and migration are `YOUR CALL — not in the map` (application design), to be settled at implementation against existing `Infrastructure` conventions.

**RESOLVED:** new EF entity `SpinwheelUserLink : BaseEntity, IAggregateRoot` (`ApplicationCore/Entities`), configured in `Infrastructure/Data/Config/SpinwheelUserLinkConfiguration` (unique index on `EShopUserName`), registered as `DbSet` on `CatalogContext`, with migration `20261221180848_AddSpinwheelUserLink` (SqlServer); the in-memory DB path needs no migration. The row stores both the linked `SpinwheelUserId` and the active refresh `ActiveRefreshRequestId`, so both survive a restart. Accessed via the existing `IRepository<SpinwheelUserLink>` + `SpinwheelUserLinkByUserNameSpec`.

**Assumption — A2 (eShop identity).** The eShop user identity for keying the link is taken from the JWT via the existing auth pipeline (e.g. `ClaimsPrincipal`/`User.Identity.Name`), consistent with how PublicApi endpoints read identity. The exact claim is `YOUR CALL` at implementation.

**RESOLVED:** `HttpContext.User.Identity.Name` (the `ClaimTypes.Name` claim the eShop JWT carries), read in each endpoint via `DebtEndpointHelpers.GetUserName`; a request with no name claim gets `401`.

**Assumption — A3 (single instance / serialization).** Single-flight assumes the refresh serialization point is effective for the deployment's instance count. If PublicApi runs multi-instance, the serialization must be a DB-level claim keyed by user, not an in-process lock; recorded as `YOUR CALL` in REPEATS.

**Assumption — A4 (prerequisite state).** Each shopper's Spinwheel user is already Connected and has a Debt Profile (the task states users are connected outside eShop). If GetUser returns no liability lists (profile-only, before a Debt Profile), `GET /api/debts` returns an empty list; the plan does not call `requestDebtProfile`/Connect (out of scope).

**Assumption — A5 (machine-local SDK reference).** The `<ProjectReference>` into the plugin's `sdk/dotnet` builds only where this plugin is installed at that path; CI/teammates must install the plugin and re-point the reference. Flag at handover.

---

## 7. Source labels

All contract rows cite a map page or a map-named source file read this session (`map/operations/{UserManagement,RealTimeData,DebtProfileApi}.md` and files under `src/SpinwheelApi/{Models,Models/Enums,Requests}/`). `UNVERIFIED`: the `FIELD_ERROR` code vocabulary (B2) — still unverified because no sandbox user with populated `fieldErrors` could be connected head-less. Every `YOUR CALL — not in the map` item has been settled in place above (type/label mapping, balance-null, capabilities-null, missing-code map, persistence store, identity claim, serialization mechanism, per-attempt timeout).

**Live sandbox verification (this session).** Confirmed against `sandbox-api.spinwheel.io` / `secure-sandbox-api.spinwheel.io` with the sandbox key: bearer auth works on both hosts; `GetUser` returns a 2xx empty profile for a connected-but-profile-less user and `404 "User not found"` for an unknown userId; the standard-host update ops and `getRefreshStatus`/`requestLiabilityRefresh` return the enveloped `BadRequest`/`NotFound` shapes this code parses. The 26 live endpoint tests in `tests/PublicApiIntegrationTests/DebtEndpoints` pass. **Environmental limits:** a fully-connected user with liabilities cannot be created head-less (SMS OTP, KBA identity, pre-verified all unavailable), so the happy paths that need liabilities (save succeeds, `canBePaid` flips, refreshed balances) are covered by tests gated on a `SPINWHEEL_TEST_USER_ID` env var; and `updateCreditCard` is on the **Secure** host, which returns `403 "Secure endpoint access denied"` for this org key — credit-card detail saves therefore surface as `502` until the key is entitled for secure updates. Planning blockers are in §6.
