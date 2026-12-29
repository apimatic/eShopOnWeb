# Maxio Advanced Billing integration plan

## Scope & sequence

| Step | Operations and repository convention |
| --- | --- |
| 1 | Register the plugin SDK and bind Maxio settings in the PublicApi composition root, `src/PublicApi/Program.cs`. |
| 2 | Discover matching plans with `Products.ListProducts`, and read catalog currency and invoicing mode from `Sites.ReadSite`. Expose DTOs through individual Ardalis endpoints as in `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`. |
| 3 | Resolve the JWT shopper to Identity, call `Customers.ReadCustomerByReference` or claim and call `Customers.CreateCustomer`, then call `Subscriptions.FindSubscription` or claim and call `Subscriptions.CreateSubscription`. |
| 4 | Look up the customer and call `Customers.ListCustomerSubscriptions` for the account view. Verify through `tests/PublicApiIntegrationTests/AuthEndpoints/AuthenticateEndpointTest.cs` conventions and in the provided sandbox. |

## CONTRACT SHEET

Warning — Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer using its own property names. An operation with no inputs takes none.

Warning — Every SDK type is fully qualified by the namespace its declaring source path implies.

The shared signature suffix is `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default`. Model names in the fields column resolve under `MaxioAdvancedBilling.Models`. Request records resolve under `MaxioAdvancedBilling.Requests.<Controller>`. Error types resolve under `MaxioAdvancedBilling.Errors`, except `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. All returns are tasks.

| Controller and method | Request and body | Response and fields used | Error | Pagination | Source under plugin sdk/dotnet |
| --- | --- | --- | --- | --- | --- |
| Products.ListProducts(ListProductsRequest request, suffix) | Page: int = 1, PerPage: int = 20 (max 200), IncludeArchived: bool?. Optional filters, dates, includes and feature expansion omitted. | IReadOnlyList<ProductResponse>. Product (product): Product required. Id (id): int?, Handle (handle), Name (name), Description (description): string?, PriceInCents (price_in_cents): long?, Interval (interval): int?, IntervalUnit (interval_unit): Enums.IntervalUnit?, ArchivedAt (archived_at): DateTimeOffset?, RequireCreditCard (require_credit_card): bool?, ProductFamily (product_family): ProductFamily? with Handle (handle): string?, ArchivedAt (archived_at): DateTimeOffset?. | B, RawError | Page and PerPage, empty page signals end | map/operations/Products.md, Requests/Products/ListProductsRequest.cs, Models/ProductResponse.cs, Models/Product.cs, Models/ProductFamily.cs |
| Sites.ReadSite(suffix) | No request record or body. | SiteResponse.Site (site): required Site with Currency (currency): string?, RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?. Test (test): bool? confirmed the sandbox in the live probe. | B, RawError | None | map/operations/Sites.md, Api/Sites.cs, Models/SiteResponse.cs, Models/Site.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, suffix) | Reference: required string | CustomerResponse.Customer (customer): Customer required. Id (id): int?, Reference (reference): string?. | B, RawError. Only HTTP 404 means absence. | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/ReadCustomerByReferenceRequest.cs, Models/CustomerResponse.cs, Models/Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, suffix) | Body: CreateCustomerRequest?. Customer (customer): CreateCustomer required, with FirstName (first_name), LastName (last_name), Email (email): required string and Reference (reference): string?. Optional contact, tax, locale and address details omitted. | CustomerResponse as above | A, CreateCustomerError.TryGetCustomerErrorResponseModel(422) with CustomerErrorResponseModel.Errors (errors): ErrorsCustomerErrorResponse?, plus TryGetRawError. | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/CreateCustomerOperationRequest.cs, Models/CreateCustomerRequest.cs, Models/CreateCustomer.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest request, suffix) | Reference: string? set for lookup. | SubscriptionResponse.Subscription (subscription): Subscription?. Id (id): int?, Reference (reference): string?, Customer (customer): Customer?, Product (product): Product?, ProductPriceInCents (product_price_in_cents): long?, State (state): Enums.SubscriptionState?, Currency (currency): string?, NextAssessmentAt (next_assessment_at): DateTimeOffset?. | A, FindSubscriptionError.TryGetNoContent(404) or TryGetRawError. | None | map/operations/Subscriptions.md, Requests/Subscriptions/FindSubscriptionRequest.cs, Models/SubscriptionResponse.cs, Models/Subscription.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, suffix) | Body: CreateSubscriptionRequest?. Subscription (subscription): CreateSubscription required, with ProductHandle (product_handle): string?, CustomerId (customer_id): int?, Reference (reference): string?, PaymentCollectionMethod (payment_collection_method): Enums.CollectionMethod?. Price point uses plan default. Payment profiles, components, offers, coupons, custom pricing and schedule overrides omitted. | SubscriptionResponse as above | A, CreateSubscriptionError.TryGetErrorListResponseModel(422) with ErrorListResponseModel.Errors (errors): required IReadOnlyList<string>, plus TryGetRawError. | None | map/operations/Subscriptions.md, Api/Subscriptions.cs, Requests/Subscriptions/CreateSubscriptionOperationRequest.cs, Models/CreateSubscriptionRequest.cs, Models/CreateSubscription.cs |
| Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, suffix) | CustomerId: required int | IReadOnlyList<SubscriptionResponse> as above. Product can be null. | B, RawError | None | map/operations/Customers.md, Api/Customers.cs, Requests/Customers/ListCustomerSubscriptionsRequest.cs |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted handle belongs to a currently offered product in the configured family. | CreateSubscription ← ListProducts | Enrollment service validates the handle against the same discovery method used by the plans endpoint before any creation. |
| Customer ID comes from the caller's stable Identity-derived customer reference. | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | Billing service supplies the ID from the verified SDK response. |
| Collection method matches site invoicing architecture for cardless enrollment. | CreateSubscription ← ReadSite | SubscribeAsync selects Remittance on relationship invoicing and Invoice on legacy architecture. |

| Client or enum | Contract and source |
| --- | --- |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions), DI via AddMaxioAdvancedBillingClient. BasicAuthCredentials in MaxioAdvancedBilling.Core.Authentication.Basic takes API key as Username and `x` as Password. See sdk-map.md and the authentication skill. |
| Environments | MaxioAdvancedBilling.Servers.ServerEnvironment.Us (default) or Eu. Production group serves US `https://{site}.chargify.com` and EU `https://{site}.ebilling.maxio.com`. All scoped calls use the Production group. Ebb uses `https://events.chargify.com/{site}` for US and EU and is unused. `Server.Production.Us.Site` and `BaseUrl` configure the selected node. Sandbox is selected by supplying the sandbox site. See sdk-map.md. |
| Enums | IntervalUnit supports `day` and `month`. SubscriptionState supports `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. Both are open enums. See Models/Enums/IntervalUnit.cs and Models/Enums/SubscriptionState.cs. |
| CollectionMethod | `automatic`, `remittance`, `prepaid`, `invoice`. The last is for legacy architecture. See Models/Enums/CollectionMethod.cs and the PaymentCollectionMethod docs in Models/CreateSubscription.cs. |

## Trap notes

- Client construction and credential selection affect the effective destination and when credentials reload. **MUST load maxio-advanced-billing:dotnet-client-initialization** and **MUST load maxio-advanced-billing:dotnet-authentication**.
- Call shapes, model envelopes, enum wire values and missing fields affect which records callers see. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** and **MUST load maxio-advanced-billing:dotnet-models**.
- Retries, elapsed time, unknown writes and page termination affect duplicate prevention and completeness. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- Provider failures can carry sensitive details or drift from the generated model. **MUST load maxio-advanced-billing:dotnet-error-handling**.
- Test the actual serialized SDK request and simulate a transport failure after a write. **MUST load maxio-advanced-billing:dotnet-testing**.

## Required reading

| Plugin skill | Step |
| --- | --- |
| maxio-advanced-billing:dotnet-getting-started | Map and package |
| maxio-advanced-billing:dotnet-client-initialization | Client registration |
| maxio-advanced-billing:dotnet-authentication | Credentials |
| maxio-advanced-billing:dotnet-calling-endpoints | SDK calls |
| maxio-advanced-billing:dotnet-models | DTO mapping |
| maxio-advanced-billing:dotnet-configuration-resilience | Server selection, timeout, retries, reconciliation and paging |
| maxio-advanced-billing:dotnet-error-handling | Error boundary |
| maxio-advanced-billing:dotnet-testing | HTTP stubs and workflow verification |

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## Production readiness

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle and optional Maxio:BaseUrl. Incomplete settings fail startup when the integration is configured. The reference application can run with no billing configuration and returns 503 from the billing routes. |
| Secret sourcing & rotation | User-secrets for local development, deployment configuration in production. The singleton SDK captures credentials when first resolved. Restart to rotate. |
| Timeout | 25-second linked operation budget, four seconds per SDK attempt, with a separately bounded reconciliation read if the caller disconnects or the budget expires. |
| Retries | One retry on eligible reads and zero on both writes. |
| Idempotency | Neither operation request has an explicit idempotency key. Customer Reference must be unique per the API remarks. Subscription Reference is used for reconciliation. Subscription uniqueness on the provider is UNVERIFIED and the application claim enforces duplicate protection. |
| Observability | SDK request lines for verification and application warnings with operation, status and application trace. Error bodies expose no contract-defined correlation ID in these scoped operations. |
| Sensitive data | Assign SDK logger factory with bodies disabled. No form bodies or card data. User identity PII travels only in the customer request. |
| Environment | Sandbox credentials select the supplied test site on the US node. Other deployments supply their own site or a verbatim BaseUrl. |
| Duplicate prevention | Use Identity EF database primary-key claims before creates. The in-memory demo loses both Identity users and local claims when the host restarts. |
| Partial results | Return a service error rather than exposing a partial plan catalog from a capped traversal. |
| Unknown outcomes | Reconcile ambiguous writes by deterministic reference. Retain unresolved claims across SQL-backed restarts and reconcile on subsequent calls. |
| Missing local records | List and enrollment resolve stable references directly in Maxio before any claim is considered. |

### Duplicate claims

| Write | Claim storage | Refusal | Catch | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database, scoped customer reference | Primary-key collision | BillingWriteClaims.TryClaimAsync | BillingWriteClaims.TryClaimAsync → SubscriptionBilling.CreateCustomerAsync, coordinated by ResolveOrCreateAsync |
| CreateSubscription | Identity database, scoped per-shopper plan reference | Primary-key collision | BillingWriteClaims.TryClaimAsync | BillingWriteClaims.TryClaimAsync → SubscriptionBilling.CreateSubscriptionAsync, coordinated by ResolveOrCreateAsync |

### Paged reads

| Read | Cap | Caller signal | Where in the code |
| --- | --- | --- | --- |
| ListProducts | 20 pages of 200 | Service error with an incomplete catalog message | SubscriptionBilling.LoadPlansAsync |

### Unknown outcomes

| Write | Re-read | Reference | Where in the code | Transport failure test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Derived from Identity user ID | SubscriptionBilling.ResolveOrCreateAsync calls FindCustomerAsync from its catch | ReconcilesBothWritesAfterLostResponsesWithoutResending |
| CreateSubscription | FindSubscription | Derived from Identity user ID and plan handle | SubscriptionBilling.ResolveOrCreateAsync calls FindSubscriptionAsync from its catch | ReconcilesBothWritesAfterLostResponsesWithoutResending |

## Assumptions & blockers

| Topic | Decision |
| --- | --- |
| Enrollment scope | One enrollment per shopper and offered handle. Repeat attempts resolve the existing enrollment, including its current state. |
| Customer names | Identity has no first or last name fields. Supply neutral labels and the email from Identity. |
| Seeded component | Usage reporting and component enrollment are outside the requested subscription flow. |
| Writes with unresolved outcome | Hold the claim until reconciliation confirms an outcome. A 404 following an ambiguous write does not authorize a second subscription charge. |
| Build | Reference the SDK in the plugin installation, with an overridable MSBuild path. |
