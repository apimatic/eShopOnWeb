using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PlanListResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionUser user, string planHandle, Guid correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userKey, Guid correlationId, CancellationToken cancellationToken);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 5;
    private const int TotalRequestBudgetSeconds = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    // One token per request comes from the endpoint, so all SDK calls share the
    // same total deadline; this constant names the value for the host.
    public static TimeSpan RequestBudget => TimeSpan.FromSeconds(TotalRequestBudgetSeconds);

    public static string BuildSubscriptionReference(string userKey, string planHandle) =>
        $"sub:{userKey}:{planHandle}";

    private sealed class CallDiagnostics
    {
        public string? ProviderRequestId { get; set; }
    }

    private static RequestOptions CallOptions(bool write, CallDiagnostics diagnostics) => new()
    {
        // Writes are never resent by the SDK; ambiguous outcomes are settled by
        // reference-based re-reads in the catch blocks below.
        MaxRetries = write ? 0 : null,
        Hooks =
        [
            SdkHook.OnResponse((response, _) =>
            {
                if (response.Headers.TryGetValues("x-request-id", out var values))
                {
                    diagnostics.ProviderRequestId = string.Join(",", values);
                }
            })
        ]
    };

    private MaxioGatewayException Translate(Exception ex, CallDiagnostics diagnostics, bool write = false)
    {
        // Endpoints open a logging scope carrying the app correlation id.
        var requestId = diagnostics.ProviderRequestId;
        _logger.LogError(ex, "Maxio call failed (providerRequestId={RequestId})", requestId ?? "none");

        return ex switch
        {
            ApiException<RawError> raw when raw.StatusCode == HttpStatusCode.NotFound =>
                MaxioGatewayException.Invalid("The requested billing resource was not found.", raw.StatusCode, ex),
            ApiException<RawError> raw when raw.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                MaxioGatewayException.Invalid("The billing provider rejected the request.", raw.StatusCode, ex),
            ApiException<RawError> raw when raw.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests =>
                MaxioGatewayException.Unavailable("The billing provider is temporarily unavailable.", ex),
            ApiException<RawError> raw => MaxioGatewayException.Unavailable("The billing provider is unavailable.", ex),

            ResponseDeserializationException deserialization when deserialization.StatusCode >= HttpStatusCode.BadRequest =>
                MaxioGatewayException.Invalid("The billing provider rejected the request.", deserialization.StatusCode, ex),
            ResponseDeserializationException deserialization =>
                MaxioGatewayException.Unavailable("The billing provider returned an unreadable response.", ex, unknown: write),
            SdkTimeoutException timeout => MaxioGatewayException.Unavailable(
                $"The billing provider did not answer within {timeout.Timeout}.", ex, unknown: write),
            SdkConnectionException => MaxioGatewayException.Unavailable("The billing provider could not be reached.", ex, unknown: write),
            AuthSchemeException => MaxioGatewayException.Unavailable("Billing credentials could not be applied.", ex),
            SdkException => MaxioGatewayException.Unavailable("The billing provider call failed.", ex),
            _ => MaxioGatewayException.Unavailable("The billing provider call failed.", ex)
        };
    }

    public async Task<PlanListResult> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var diagnostics = new CallDiagnostics();
            IReadOnlyList<ProductResponse> pageItems;
            try
            {
                pageItems = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize
                    },
                    requestOptions: CallOptions(write: false, diagnostics),
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw Translate(ex, diagnostics);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, diagnostics);
            }

            foreach (var envelope in pageItems)
            {
                var product = envelope.Product;
                if (string.IsNullOrWhiteSpace(product.Handle) || !seen.Add(product.Handle)) continue;

                plans.Add(new SubscriptionPlanDto
                {
                    Handle = product.Handle,
                    Name = product.Name ?? product.Handle,
                    PriceInCents = product.PriceInCents ?? 0,
                    Interval = product.Interval ?? 1,
                    IntervalUnit = product.IntervalUnit?.Value ?? "month"
                });
            }

            if (pageItems.Count < PageSize) break;
            if (page == MaxPages) truncated = true;
        }

        if (truncated)
        {
            _logger.LogWarning("Maxio product list reached the {MaxPages}-page cap; results are truncated.", MaxPages);
        }

        return new PlanListResult(plans, truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        SubscriptionUser user, string planHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        // The listing defines the legal set of plan handles — never trust a raw handle.
        var plans = await ListPlansAsync(cancellationToken);
        var plan = plans.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw MaxioGatewayException.Invalid($"The plan handle '{planHandle}' is not available.");
        }

        var reference = BuildSubscriptionReference(user.UserKey, plan.Handle);
        var claim = await _db.SubscriptionClaims.FindAsync(new object[] { reference }, cancellationToken);

        if (claim is not null)
        {
            if (claim.Status == SubscriptionClaimStatus.Active && claim.MaxioSubscriptionId.HasValue)
                return ToDto(claim);

            if (claim.Status == SubscriptionClaimStatus.Pending)
                throw MaxioGatewayException.Conflict("A subscription for this plan is already being processed.");

            if (claim.Status == SubscriptionClaimStatus.Unknown)
            {
                var recovered = await RecoverSubscriptionAsync(claim, reference, cancellationToken);
                if (recovered is not null) return recovered;
                throw MaxioGatewayException.Unavailable(
                    "A previous subscription attempt has an unknown outcome; retry to reconcile it.", unknown: true);
            }
        }
        else
        {
            claim = new SubscriptionClaim
            {
                Id = reference,
                UserKey = user.UserKey,
                PlanHandle = plan.Handle,
                CustomerReference = user.UserKey,
                SubscriptionReference = reference,
                PlanName = plan.Name,
                PriceInCents = plan.PriceInCents,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                Status = SubscriptionClaimStatus.Pending,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.SubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // A concurrent double-click lost the primary-key race. Never send a second write.
                var existing = await _db.SubscriptionClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == reference, cancellationToken);
                if (existing?.Status == SubscriptionClaimStatus.Active && existing.MaxioSubscriptionId.HasValue)
                    return ToDto(existing);
                if (existing?.Status == SubscriptionClaimStatus.Unknown)
                {
                    var recovered = await RecoverSubscriptionAsync(existing, reference, cancellationToken);
                    if (recovered is not null) return recovered;
                }
                throw MaxioGatewayException.Conflict("A subscription for this plan is already being processed.");
            }
        }

        try
        {
            var customer = await EnsureCustomerAsync(user, correlationId, cancellationToken);
            claim.MaxioCustomerId = customer.Id;
            claim.CustomerReference = customer.Reference;
            var diagnostics = new CallDiagnostics();
            MaxioAdvancedBilling.Models.SubscriptionResponse created;
            try
            {
                created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerReference = customer.Reference,
                                Reference = reference,
                                // Seeded plans do not require a card; invoice collection
                                // avoids the automatic-collection "no payment method" 422.
                                PaymentCollectionMethod = CollectionMethod.Invoice
                            }
                        }
                    },
                    requestOptions: CallOptions(write: true, diagnostics),
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var message = ex.Error.TryGetErrorListResponseModel(out var errorModel) && errorModel.Errors.Count > 0
                    ? "The billing provider rejected the subscription: " + errorModel.Errors[0]
                    : "The billing provider rejected the subscription.";
                throw MaxioGatewayException.Invalid(message, ex.StatusCode, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw Translate(ex, diagnostics, write: true);
            }
            catch (SdkException ex)
            {
                // The POST may have landed: settle by the reference before reporting anything.
                var recovered = await RecoverSubscriptionAsync(claim, reference, cancellationToken);
                if (recovered is not null) return recovered;

                claim.Status = SubscriptionClaimStatus.Unknown;
                claim.FailureReason = "subscription create outcome unknown";
                await TrySaveAsync(cancellationToken);
                throw Translate(ex, diagnostics, write: true);
            }

            var subscription = created.Subscription
                ?? throw MaxioGatewayException.Unavailable("The billing provider returned no subscription.", unknown: true);

            CompleteClaim(claim, subscription, plan);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Subscribed correlation={Correlation} user={UserKey} plan={Plan} subscription={SubscriptionId} requestId={RequestId}",
                correlationId, user.UserKey, plan.Handle, subscription.Id, diagnostics.ProviderRequestId ?? "none");
            return ToDto(claim);
        }
        catch (MaxioGatewayException ex) when (ex.Kind != MaxioFailureKind.Unavailable || !ex.IsUnknownWriteOutcome)
        {
            if (claim.Status == SubscriptionClaimStatus.Pending)
            {
                claim.Status = SubscriptionClaimStatus.Released;
                claim.FailureReason = ex.Kind.ToString();
                await TrySaveAsync(cancellationToken);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(
        string userKey, Guid correlationId, CancellationToken cancellationToken)
    {
        var claims = await _db.SubscriptionClaims
            .Where(c => c.UserKey == userKey &&
                        c.Status == SubscriptionClaimStatus.Active &&
                        c.MaxioSubscriptionId.HasValue && c.MaxioCustomerId.HasValue)
            .ToListAsync(cancellationToken);

        var results = new List<SubscriptionDto>();
        foreach (var group in claims.GroupBy(c => c.MaxioCustomerId!.Value))
        {
            var diagnostics = new CallDiagnostics();
            IReadOnlyList<SubscriptionResponse> live;
            try
            {
                live = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = group.Key },
                    requestOptions: CallOptions(write: false, diagnostics),
                    cancellationToken: cancellationToken);
            }
            catch (SdkException ex)
            {
                _logger.LogWarning(ex, "Could not refresh subscriptions (correlation={Correlation})", correlationId);
                results.AddRange(group.Select(c => ToDto(c) with { Stale = true }));
                continue;
            }

            foreach (var claim in group)
            {
                var current = live.Select(r => r.Subscription)
                    .FirstOrDefault(s => s?.Id == claim.MaxioSubscriptionId);
                if (current is null)
                {
                    results.Add(ToDto(claim) with { Stale = true });
                    continue;
                }

                claim.State = current.State?.Value ?? claim.State;
                claim.PriceInCents = current.ProductPriceInCents ?? claim.PriceInCents;
                claim.NextBillingAt = current.CurrentPeriodEndsAt ?? claim.NextBillingAt;
                results.Add(ToDto(claim));
            }
        }

        await TrySaveAsync(cancellationToken);
        return results;
    }

    private async Task<SubscriptionDto?> RecoverSubscriptionAsync(
        SubscriptionClaim claim, string reference, CancellationToken cancellationToken)
    {
        var diagnostics = new CallDiagnostics();
        SubscriptionResponse found;
        try
        {
            found = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                requestOptions: CallOptions(write: false, diagnostics),
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Subscription reconciliation by reference failed");
            return null;
        }

        if (found.Subscription is null) return null;

        if (claim.MaxioCustomerId is null)
        {
            var customer = await ReadCustomerByReferenceAsync(
                string.IsNullOrWhiteSpace(claim.CustomerReference) ? claim.UserKey : claim.CustomerReference,
                cancellationToken);
            if (customer is not null)
            {
                claim.MaxioCustomerId = customer.Id;
                claim.CustomerReference = customer.Reference;
            }
        }

        CompleteClaim(claim, found.Subscription, null);
        await TrySaveAsync(cancellationToken);
        _logger.LogWarning("Recovered subscription by reference={Reference}", reference);
        return ToDto(claim);
    }

    private sealed record CustomerInfo(int Id, string Reference);

    private async Task<CustomerInfo> EnsureCustomerAsync(
        SubscriptionUser user, Guid correlationId, CancellationToken cancellationToken)
    {
        var claimId = "cust:" + user.UserKey;
        var claim = await _db.SubscriptionClaims.FindAsync(new object[] { claimId }, cancellationToken);

        if (claim is not null)
        {
            if (claim.Status == SubscriptionClaimStatus.Active && claim.MaxioCustomerId.HasValue)
                return new CustomerInfo(claim.MaxioCustomerId.Value, claim.CustomerReference);

            if (claim.Status == SubscriptionClaimStatus.Pending)
                throw MaxioGatewayException.Conflict("A Maxio customer for this user is already being created.");

            if (claim.Status == SubscriptionClaimStatus.Unknown)
            {
                var recovered = await RecoverCustomerAsync(claim, user.UserKey, cancellationToken);
                if (recovered is not null) return recovered;
                throw MaxioGatewayException.Unavailable("A previous customer creation has an unknown outcome.", unknown: true);
            }
        }
        else
        {
            claim = new SubscriptionClaim
            {
                Id = claimId,
                UserKey = user.UserKey,
                PlanHandle = string.Empty,
                CustomerReference = user.UserKey,
                SubscriptionReference = string.Empty,
                Status = SubscriptionClaimStatus.Pending,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.SubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                var existing = await _db.SubscriptionClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
                if (existing?.Status == SubscriptionClaimStatus.Active && existing.MaxioCustomerId.HasValue)
                    return new CustomerInfo(existing.MaxioCustomerId.Value, existing.CustomerReference);
                if (existing?.Status == SubscriptionClaimStatus.Unknown)
                {
                    var recovered = await RecoverCustomerAsync(existing, user.UserKey, cancellationToken);
                    if (recovered is not null) return recovered;
                }
                throw MaxioGatewayException.Conflict("A Maxio customer for this user is already being created.");
            }
        }

        try
        {
            var existingCustomer = await ReadCustomerByReferenceAsync(user.UserKey, cancellationToken);
            if (existingCustomer is not null)
            {
                CompleteCustomerClaim(claim, existingCustomer);
                await _db.SaveChangesAsync(cancellationToken);
                return existingCustomer;
            }

            var diagnostics = new CallDiagnostics();
            CustomerResponse created;
            try
            {
                created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = "eShop",
                                LastName = "Subscriber",
                                Email = user.Email,
                                Reference = user.UserKey
                            }
                        }
                    },
                    requestOptions: CallOptions(write: true, diagnostics),
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                // A 422 can mean this reference already exists — settle by reading it.
                if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var raced = await ReadCustomerByReferenceAsync(user.UserKey, cancellationToken);
                    if (raced is not null)
                    {
                        CompleteCustomerClaim(claim, raced);
                        await _db.SaveChangesAsync(cancellationToken);
                        return raced;
                    }
                }
                throw MaxioGatewayException.Invalid("The billing provider rejected the customer details.", ex.StatusCode, ex);
            }
            catch (SdkException ex)
            {
                var recovered = await RecoverCustomerAsync(claim, user.UserKey, cancellationToken);
                if (recovered is not null) return recovered;

                claim.Status = SubscriptionClaimStatus.Unknown;
                claim.FailureReason = "customer create outcome unknown";
                await TrySaveAsync(cancellationToken);
                throw Translate(ex, diagnostics, write: true);
            }

            var customer = created.Customer;
            if (customer?.Id is null)
                throw MaxioGatewayException.Unavailable("The billing provider returned no customer.", unknown: true);

            var info = new CustomerInfo(customer.Id.Value, customer.Reference ?? user.UserKey);
            CompleteCustomerClaim(claim, info);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Ensured Maxio customer correlation={Correlation} requestId={RequestId}",
                correlationId, diagnostics.ProviderRequestId ?? "none");
            return info;
        }
        catch (MaxioGatewayException ex) when (ex.Kind != MaxioFailureKind.Unavailable || !ex.IsUnknownWriteOutcome)
        {
            if (claim.Status == SubscriptionClaimStatus.Pending)
            {
                claim.Status = SubscriptionClaimStatus.Released;
                claim.FailureReason = ex.Kind.ToString();
                await TrySaveAsync(cancellationToken);
            }
            throw;
        }
    }

    private async Task<CustomerInfo?> RecoverCustomerAsync(
        SubscriptionClaim claim, string reference, CancellationToken cancellationToken)
    {
        var found = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (found is null) return null;
        CompleteCustomerClaim(claim, found);
        await TrySaveAsync(cancellationToken);
        return found;
    }

    private async Task<CustomerInfo?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var diagnostics = new CallDiagnostics();
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                requestOptions: CallOptions(write: false, diagnostics),
                cancellationToken: cancellationToken);
            var customer = response.Customer;
            if (customer?.Id is null) return null;
            return new CustomerInfo(customer.Id.Value, customer.Reference ?? reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, diagnostics);
        }
    }

    private async Task TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // Cancellation must still propagate; an EF save failure leaves the
            // claim in its last recorded state for later reconciliation.
            _logger.LogWarning(ex, "Could not persist subscription claim state");
        }
    }

    private static void CompleteCustomerClaim(SubscriptionClaim claim, CustomerInfo customer)
    {
        claim.MaxioCustomerId = customer.Id;
        claim.CustomerReference = customer.Reference;
        claim.Status = SubscriptionClaimStatus.Active;
        claim.CompletedAtUtc = DateTimeOffset.UtcNow;
        claim.FailureReason = null;
    }

    private static void CompleteClaim(SubscriptionClaim claim, MaxioAdvancedBilling.Models.Subscription subscription, SubscriptionPlanDto? plan)
    {
        claim.MaxioSubscriptionId = subscription.Id;
        claim.PlanHandle = subscription.Product?.Handle ?? plan?.Handle ?? claim.PlanHandle;
        claim.PlanName = subscription.Product?.Name ?? plan?.Name ?? claim.PlanName;
        claim.PriceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents;
        claim.State = subscription.State?.Value;
        claim.NextBillingAt = subscription.CurrentPeriodEndsAt;
        claim.Interval = plan?.Interval ?? claim.Interval;
        claim.IntervalUnit = plan?.IntervalUnit ?? claim.IntervalUnit;
        claim.Status = SubscriptionClaimStatus.Active;
        claim.CompletedAtUtc = DateTimeOffset.UtcNow;
        claim.FailureReason = null;
    }

    private static SubscriptionDto ToDto(SubscriptionClaim claim) => new()
    {
        Id = claim.MaxioSubscriptionId ?? 0,
        MaxioCustomerId = claim.MaxioCustomerId ?? 0,
        PlanHandle = claim.PlanHandle,
        PlanName = claim.PlanName ?? claim.PlanHandle,
        PriceInCents = claim.PriceInCents ?? 0,
        State = claim.State ?? "unknown",
        NextBillingAt = claim.NextBillingAt,
        Reference = claim.SubscriptionReference,
        Stale = false
    };
}
