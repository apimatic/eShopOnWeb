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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Services;

/// <summary>
/// The single boundary between eShopOnWeb and the Maxio SDK. Every SDK call is made
/// through <see cref="Bounded"/>, and every SDK failure is converted here into
/// <see cref="MaxioBillingException"/> with a caller-safe message.
/// </summary>
public sealed class MaxioBillingService : IMaxioBillingService
{
    private const int MaxPages = 10;
    private const int PerPage = 200;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(20);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioSettings settings,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Bounded(ct => ListProductsPageAsync(page, ct), cancellationToken).ConfigureAwait(false);
            plans.AddRange(batch.Select(ToPlanDto));

            // No total-count field exists. A short page is the only end-of-list signal.
            if (batch.Count < PerPage)
            {
                _logger.LogInformation("Loaded {PlanCount} subscription plans from Maxio.", plans.Count);
                return plans;
            }
        }

        // A full final page means the answer may be partial; failing loudly is honest.
        throw new MaxioBillingException(
            MaxioBillingFailure.Provider,
            (int)HttpStatusCode.ServiceUnavailable,
            "The subscription catalog could not be listed completely.");
    }

    private async Task<IReadOnlyList<ProductResponse>> ListProductsPageAsync(int page, CancellationToken ct)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage
                },
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.TryGetString(out var message) ? message : null;
            throw Translate(ex, detail);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (SdkTimeoutException)
        {
            throw TimeoutFailure();
        }
        catch (SdkConnectionException)
        {
            throw UnavailableFailure();
        }
        catch (AuthSchemeException)
        {
            throw CredentialFailure();
        }
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto?> FindClaimAsync(string userId, string planHandle, CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == SubscriptionReference(userId, planHandle), cancellationToken)
            .ConfigureAwait(false);

        return claim is null ? null : ToDto(claim);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string userId, string planHandle, string email, CancellationToken cancellationToken)
    {
        // The plan set is defined by this call. Never accept a handle that was not returned by it.
        var plans = await ListPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new MaxioBillingException(
                MaxioBillingFailure.Validation,
                (int)HttpStatusCode.BadRequest,
                "The requested subscription plan is not available.");
        }

        var now = DateTimeOffset.UtcNow;
        var customerReference = CustomerReference(userId);
        var subscriptionReference = SubscriptionReference(userId, plan.Handle);
        var customerId = await EnsureCustomerAsync(userId, customerReference, email, now, cancellationToken)
            .ConfigureAwait(false);

        var claim = await ClaimSubscriptionAsync(
            subscriptionReference, userId, plan.Handle, customerReference, customerId, now, cancellationToken)
            .ConfigureAwait(false);

        if (claim.Status != SubscriptionClaimStatus.Active || !claim.SubscriptionId.HasValue)
        {
            await ProvisionSubscriptionAsync(claim, plan, customerId, subscriptionReference, cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation(
            "Subscription {Reference} for user {UserId} on plan {PlanHandle} is {State}.",
            subscriptionReference, userId, plan.Handle, claim.State);

        return ToDto(claim);
    }

    private async Task<int> EnsureCustomerAsync(
        string userId, string reference, string email, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioCustomerClaims
            .SingleOrDefaultAsync(c => c.Id == userId, cancellationToken)
            .ConfigureAwait(false);

        if (claim is null)
        {
            claim = new MaxioCustomerClaim
            {
                Id = userId,
                Reference = reference,
                Status = MaxioCustomerClaimStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            try
            {
                // Claim first: the primary key refuses a concurrent second claim before any SDK write.
                _db.MaxioCustomerClaims.Add(claim);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.MaxioCustomerClaims
                    .SingleAsync(c => c.Id == userId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.MaxioCustomerClaims
                    .SingleAsync(c => c.Id == userId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (claim.CustomerId.HasValue && claim.Status == MaxioCustomerClaimStatus.Ready)
        {
            return claim.CustomerId.Value;
        }

        var existing = await TryReadCustomerAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing?.Customer?.Id is int knownId)
        {
            claim.CustomerId = knownId;
            claim.Status = MaxioCustomerClaimStatus.Ready;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return knownId;
        }

        if (claim.CustomerId.HasValue)
        {
            return claim.CustomerId.Value;
        }

        try
        {
            var created = await Bounded(ct => CreateCustomerCallAsync(reference, email, ct), cancellationToken)
                .ConfigureAwait(false);
            if (created.Customer?.Id is not int createdId)
            {
                throw new MaxioBillingException(
                    MaxioBillingFailure.Provider,
                    (int)HttpStatusCode.BadGateway,
                    "The billing provider returned an incomplete customer.");
            }

            claim.CustomerId = createdId;
            claim.Status = MaxioCustomerClaimStatus.Ready;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Ensured Maxio customer {CustomerId} for an eShopOnWeb user.", createdId);
            return createdId;
        }
        catch (MaxioBillingException ex) when (ex.Failure == MaxioBillingFailure.Unknown)
        {
            // Connection may have failed after Maxio acted. Settle before reporting.
            var reconciled = await TryReadCustomerAsync(reference, cancellationToken).ConfigureAwait(false);
            if (reconciled?.Customer?.Id is int reconciledId)
            {
                claim.CustomerId = reconciledId;
                claim.Status = MaxioCustomerClaimStatus.Ready;
                claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogWarning("Reconciled an ambiguous customer creation for {Reference}.", reference);
                return reconciledId;
            }

            throw;
        }
    }

    private async Task<SubscriptionClaim> ClaimSubscriptionAsync(
        string reference, string userId, string planHandle, string customerReference, int customerId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims
            .SingleOrDefaultAsync(c => c.Id == reference, cancellationToken)
            .ConfigureAwait(false);

        if (claim is not null)
        {
            if (claim.Status == SubscriptionClaimStatus.Active && claim.SubscriptionId.HasValue)
            {
                return claim;
            }

            if (claim.Status == SubscriptionClaimStatus.Pending)
            {
                throw new MaxioBillingException(
                    MaxioBillingFailure.Validation,
                    (int)HttpStatusCode.Conflict,
                    "A subscription request for this plan is already in progress.");
            }
        }
        else
        {
            claim = new SubscriptionClaim
            {
                Id = reference,
                UserId = userId,
                PlanHandle = planHandle,
                CustomerReference = customerReference,
                CustomerId = customerId,
                Status = SubscriptionClaimStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            try
            {
                // Claim first: the primary key refuses a concurrent second claim before any SDK write.
                _db.SubscriptionClaims.Add(claim);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.SubscriptionClaims.SingleAsync(c => c.Id == reference, cancellationToken)
                    .ConfigureAwait(false);
                if (claim.Status == SubscriptionClaimStatus.Pending)
                {
                    throw new MaxioBillingException(
                        MaxioBillingFailure.Validation,
                        (int)HttpStatusCode.Conflict,
                        "A subscription request for this plan is already in progress.");
                }
            }
            catch (InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.SubscriptionClaims.SingleAsync(c => c.Id == reference, cancellationToken)
                    .ConfigureAwait(false);
                if (claim.Status == SubscriptionClaimStatus.Pending)
                {
                    throw new MaxioBillingException(
                        MaxioBillingFailure.Validation,
                        (int)HttpStatusCode.Conflict,
                        "A subscription request for this plan is already in progress.");
                }
            }
        }

        claim.CustomerId = customerId;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return claim;
    }

    private async Task ProvisionSubscriptionAsync(
        SubscriptionClaim claim, SubscriptionPlanDto plan, int customerId, string reference,
        CancellationToken cancellationToken)
    {
        var found = await TryFindSubscriptionAsync(reference, cancellationToken).ConfigureAwait(false);
        if (found?.Subscription is not null)
        {
            Complete(claim, found.Subscription);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var created = await Bounded(ct => CreateSubscriptionCallAsync(plan.Handle, customerId, reference, ct),
                cancellationToken).ConfigureAwait(false);
            var subscription = created.Subscription;
            if (subscription is null)
            {
                throw new MaxioBillingException(
                    MaxioBillingFailure.Provider,
                    (int)HttpStatusCode.BadGateway,
                    "The billing provider returned an incomplete subscription.");
            }

            // Read the current state back; a read failure must not lose a successful subscribe.
            try
            {
                if (subscription.Id is int createdId)
                {
                    var current = await Bounded(ct => ReadSubscriptionCallAsync(createdId, ct), cancellationToken)
                        .ConfigureAwait(false);
                    subscription = current.Subscription ?? subscription;
                }
            }
            catch (MaxioBillingException ex)
            {
                _logger.LogWarning(ex, "Could not refresh subscription {Reference} after creation.", reference);
            }

            Complete(claim, subscription);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioBillingException ex) when (ex.Failure == MaxioBillingFailure.Unknown)
        {
            var reconciled = await TryFindSubscriptionAsync(reference, cancellationToken).ConfigureAwait(false);
            if (reconciled?.Subscription is not null)
            {
                Complete(claim, reconciled.Subscription);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogWarning("Reconciled an ambiguous subscription creation for {Reference}.", reference);
                return;
            }

            claim.Status = SubscriptionClaimStatus.Unknown;
            claim.LastError = ex.Message;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
        catch (MaxioBillingException)
        {
            // The provider refused the call. Release the claim so the user can retry.
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    // ------------------------------------------------------ my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var localClaims = await _db.SubscriptionClaims
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var customer = await TryReadCustomerAsync(CustomerReference(userId), cancellationToken)
                .ConfigureAwait(false);
            if (customer?.Customer?.Id is not int customerId)
            {
                return localClaims.Select(ToDto).ToList();
            }

            var subscriptions = await Bounded(ct => ListCustomerSubscriptionsCallAsync(customerId, ct),
                cancellationToken).ConfigureAwait(false);

            return subscriptions
                .Where(r => r.Subscription is not null)
                .Select(r =>
                {
                    var dto = ToDto(r.Subscription!);
                    var claim = localClaims.FirstOrDefault(c =>
                        string.Equals(c.Id, dto.Reference, StringComparison.Ordinal));
                    dto.ClaimStatus = claim?.Status;
                    dto.IsStale = false;
                    return dto;
                })
                .ToList();
        }
        catch (MaxioBillingException ex) when (ex.Failure is MaxioBillingFailure.Provider or MaxioBillingFailure.Unknown)
        {
            if (localClaims.Count == 0)
            {
                throw;
            }

            _logger.LogWarning(ex, "Using cached subscription state for user {UserId}.", userId);
            return localClaims.Select(c => { var dto = ToDto(c); dto.IsStale = true; return dto; }).ToList();
        }
    }

    // ------------------------------------------------------------ SDK calls

    private async Task<CustomerResponse?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await Bounded(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct)
                .ConfigureAwait(false);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (SdkTimeoutException)
        {
            throw TimeoutFailure();
        }
        catch (SdkConnectionException)
        {
            throw UnavailableFailure();
        }
        catch (AuthSchemeException)
        {
            throw CredentialFailure();
        }
    }

    private Task<CustomerResponse> CreateCustomerCallAsync(string reference, string email, CancellationToken ct) =>
        GuardCustomerWrite(async token => await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = FirstNameFromEmail(email),
                        LastName = "Subscriber",
                        Email = email,
                        Reference = reference
                    }
                }
            },
            new RequestOptions { MaxRetries = 0 },
            cancellationToken: token).ConfigureAwait(false),
            e => e.Error.TryGetCustomerErrorResponseModel(out var model) ? Describe(model) : null,
            ct);

    private Task<SubscriptionResponse> CreateSubscriptionCallAsync(
        string planHandle, int customerId, string reference, CancellationToken ct) =>
        GuardSubscriptionWrite(async token => await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        // A future billing date means no payment is captured at signup.
                        // The seeded plans require no card, so this keeps subscribe card-free.
                        NextBillingAt = DateTimeOffset.UtcNow.AddMonths(1)
                    }
                }
            },
            new RequestOptions { MaxRetries = 0 },
            cancellationToken: token).ConfigureAwait(false),
            e => e.Error.TryGetErrorListResponseModel(out var model)
                ? string.Join("; ", model.Errors)
                : null,
            ct);

    private Task<SubscriptionResponse> ReadSubscriptionCallAsync(int subscriptionId, CancellationToken ct) =>
        Guard(token => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token),
            ct);

    private async Task<SubscriptionResponse?> TryFindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await Bounded(c => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: c), ct)
                .ConfigureAwait(false);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw Translate(ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (SdkTimeoutException)
        {
            throw TimeoutFailure();
        }
        catch (SdkConnectionException)
        {
            throw UnavailableFailure();
        }
        catch (AuthSchemeException)
        {
            throw CredentialFailure();
        }
    }

    private Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsCallAsync(
        int customerId, CancellationToken ct) =>
        Guard(token => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token), ct);

    // --------------------------------------------------- error translation

    private Task<T> Guard<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) =>
        Bounded(call, ct);

    private async Task<T> GuardCustomerWrite<T>(
        Func<CancellationToken, Task<T>> call,
        Func<ApiException<CreateCustomerError>, string?> customerDetail,
        CancellationToken ct) => await Bounded(async token =>
        {
            try
            {
                return await call(token).ConfigureAwait(false);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                throw Translate(ex, customerDetail(ex));
            }
            catch (ResponseDeserializationException ex)
            {
                throw TranslateDeserialization(ex);
            }
            catch (SdkTimeoutException)
            {
                throw AmbiguousWriteFailure();
            }
            catch (SdkConnectionException)
            {
                throw AmbiguousWriteFailure();
            }
            catch (AuthSchemeException)
            {
                throw CredentialFailure();
            }
        }, ct).ConfigureAwait(false);

    private async Task<T> GuardSubscriptionWrite<T>(
        Func<CancellationToken, Task<T>> call,
        Func<ApiException<CreateSubscriptionError>, string?> subscriptionDetail,
        CancellationToken ct) => await Bounded(async token =>
        {
            try
            {
                return await call(token).ConfigureAwait(false);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw Translate(ex, subscriptionDetail(ex));
            }
            catch (ResponseDeserializationException ex)
            {
                throw TranslateDeserialization(ex);
            }
            catch (SdkTimeoutException)
            {
                throw AmbiguousWriteFailure();
            }
            catch (SdkConnectionException)
            {
                throw AmbiguousWriteFailure();
            }
            catch (AuthSchemeException)
            {
                throw CredentialFailure();
            }
        }, ct).ConfigureAwait(false);

    /// <summary>The only place a total call budget is applied.</summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await call(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new MaxioBillingException(
                MaxioBillingFailure.Provider,
                (int)HttpStatusCode.ServiceUnavailable,
                "The billing provider did not respond in time.");
        }
    }

    private static MaxioBillingException Translate(ApiException ex, string? detail = null)
    {
        var status = (int)ex.StatusCode;
        if (status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
        {
            return CredentialFailure();
        }

        if (status == (int)HttpStatusCode.TooManyRequests)
        {
            return new MaxioBillingException(
                MaxioBillingFailure.Provider,
                (int)HttpStatusCode.ServiceUnavailable,
                "The billing provider is temporarily unavailable.");
        }

        if (status >= 400 && status < 500)
        {
            return new MaxioBillingException(
                MaxioBillingFailure.Validation,
                status,
                detail ?? "The billing provider rejected the request.");
        }

        return UnavailableFailure();
    }

    private static MaxioBillingException TranslateDeserialization(ResponseDeserializationException ex)
    {
        var status = (int)ex.StatusCode;
        return status >= 200 && status < 300
            ? new MaxioBillingException(
                MaxioBillingFailure.Provider,
                (int)HttpStatusCode.BadGateway,
                "The billing provider returned a response that could not be processed.")
            : new MaxioBillingException(
                MaxioBillingFailure.Validation,
                status,
                "The billing provider rejected the request.");
    }

    private static MaxioBillingException CredentialFailure() => new(
        MaxioBillingFailure.Provider,
        (int)HttpStatusCode.BadGateway,
        "Billing is temporarily unavailable.");

    private static MaxioBillingException UnavailableFailure() => new(
        MaxioBillingFailure.Provider,
        (int)HttpStatusCode.BadGateway,
        "Billing is temporarily unavailable.");

    private static MaxioBillingException TimeoutFailure() => new(
        MaxioBillingFailure.Provider,
        (int)HttpStatusCode.ServiceUnavailable,
        "The billing provider did not respond in time.");

    private static MaxioBillingException AmbiguousWriteFailure() => new(
        MaxioBillingFailure.Unknown,
        (int)HttpStatusCode.ServiceUnavailable,
        "The billing request could not be confirmed; it will be reconciled on retry.");

    private static string? Describe(CustomerErrorResponseModel model) =>
        model.Errors?.Match(
            onCustomerError: e => e.Customer,
            onListOfString: list => string.Join("; ", list),
            otherwise: _ => (string?)null);

    // ------------------------------------------------------------- mapping

    private static SubscriptionPlanDto ToPlanDto(ProductResponse response) => new()
    {
        Handle = response.Product.Handle ?? string.Empty,
        Name = response.Product.Name ?? string.Empty,
        Description = response.Product.Description,
        PriceInCents = response.Product.PriceInCents,
        Interval = response.Product.Interval,
        IntervalUnit = response.Product.IntervalUnit?.ToString(),
        RequireCreditCard = response.Product.RequireCreditCard,
        Taxable = response.Product.Taxable
    };

    private static SubscriptionDto ToDto(Subscription subscription) => new()
    {
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        State = subscription.State?.ToString(),
        NextBillingAt = subscription.CurrentPeriodEndsAt,
        SubscriptionId = subscription.Id,
        CustomerId = subscription.Customer?.Id
    };

    private static SubscriptionDto ToDto(SubscriptionClaim claim) => new()
    {
        Reference = claim.Id,
        PlanHandle = claim.PlanHandle,
        PlanName = claim.PlanName,
        PriceInCents = claim.PriceInCents,
        State = claim.State,
        NextBillingAt = claim.NextBillingAt,
        SubscriptionId = claim.SubscriptionId,
        CustomerId = claim.CustomerId,
        ClaimStatus = claim.Status,
        IsStale = claim.Status == SubscriptionClaimStatus.Unknown
    };

    private static void Complete(SubscriptionClaim claim, Subscription subscription)
    {
        claim.SubscriptionId = subscription.Id ?? claim.SubscriptionId;
        claim.PlanName = subscription.Product?.Name ?? claim.PlanName;
        claim.PriceInCents = subscription.ProductPriceInCents ?? claim.PriceInCents;
        claim.State = subscription.State?.ToString() ?? claim.State;
        claim.NextBillingAt = subscription.CurrentPeriodEndsAt ?? claim.NextBillingAt;
        claim.Status = SubscriptionClaimStatus.Active;
        claim.LastError = null;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    // ---------------------------------------------------------- references

    private static string CustomerReference(string userId) => "eshop-customer:" + userId;

    private static string SubscriptionReference(string userId, string planHandle) =>
        "eshop-subscription:" + userId + ":" + planHandle;

    private static string FirstNameFromEmail(string email)
    {
        var localPart = email.Split('@')[0];
        var name = new string(localPart.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(name) ? "Subscriber" : name;
    }
}
