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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Fronts every Maxio call: one bounded token, one failure type, app-owned claims before
/// writes, and reconciliation when a write's outcome is unknown.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int MaxPages = 10;
    private const int PageSize = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioSettings settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanList> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await ListPlansPageAsync(page, correlationId, cancellationToken);
            plans.AddRange(batch.Select(ToPlanDto));

            if (batch.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        _logger.LogInformation(
            "Subscription plans loaded (correlation {CorrelationId}, count {PlanCount}, truncated {Truncated}).",
            correlationId, plans.Count, truncated);

        return new SubscriptionPlanList { Plans = plans, Truncated = truncated };
    }

    private async Task<IReadOnlyList<ProductResponse>> ListPlansPageAsync(
        int page,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Bounded(async token => await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize
                },
                cancellationToken: token), cancellationToken, correlationId);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.TryGetString(out var message) ? message : ex.StatusCode.ToString();
            throw ToFailure(ex.StatusCode, "Could not load subscription plans.", detail, ex, correlationId);
        }
    }

    private static SubscriptionPlanDto ToPlanDto(ProductResponse response)
    {
        var product = response.Product;
        return new SubscriptionPlanDto
        {
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            PriceInCents = product.PriceInCents ?? 0,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            PricePointHandle = product.ProductPricePointHandle
        };
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string userEmail,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(planHandle) ||
            string.IsNullOrWhiteSpace(userEmail))
        {
            throw new MaxioSubscriptionException(400, "A user identity and plan handle are required.");
        }

        // The plan handle must come from the list this application offers.
        var offered = await GetPlansAsync(correlationId, cancellationToken);
        var plan = offered.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioSubscriptionException(400, "The selected plan is not available for subscription.");
        }

        var customerId = await EnsureCustomerAsync(userId, userEmail, correlationId, cancellationToken);
        return await EnsureSubscriptionAsync(userId, plan, customerId, correlationId, cancellationToken);
    }

    private async Task<int> EnsureCustomerAsync(
        string userId,
        string email,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var claim = NewClaim(CustomerClaimKey(userId), MaxioSubscriptionClaim.KindCustomer, userId, string.Empty, reference);
        var duplicate = await AcquireClaimAsync(claim, cancellationToken);

        if (duplicate is not null)
        {
            return await ResolveExistingCustomerClaimAsync(duplicate, reference, correlationId, cancellationToken);
        }

        try
        {
            var existing = await ReadCustomerByReferenceAsync(reference, correlationId, cancellationToken);
            var customerId = existing?.Id ?? await CreateCustomerAsync(reference, email, correlationId, cancellationToken);
            await CompleteAsync(claim, c => c.CustomerId = customerId, cancellationToken);
            return customerId;
        }
        catch (MaxioSubscriptionException ex) when (ex.FailureKind == MaxioFailureKind.ProviderRejected)
        {
            await ReleaseAsync(claim, cancellationToken);
            throw;
        }
        catch (MaxioSubscriptionException ex)
        {
            return await ReconcileCustomerAsync(claim, reference, ex, correlationId, cancellationToken);
        }
    }

    private async Task<int> ResolveExistingCustomerClaimAsync(
        MaxioSubscriptionClaim claim,
        string reference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        claim = await AwaitSettledClaimAsync(claim.ClaimKey, cancellationToken) ?? claim;
        if (claim.Status == MaxioSubscriptionClaim.StatusActive && claim.CustomerId.HasValue)
        {
            return claim.CustomerId.Value;
        }

        MaxioAdvancedBilling.Models.Customer? found = null;
        try
        {
            found = await ReadCustomerByReferenceAsync(reference, correlationId, cancellationToken);
        }
        catch (MaxioSubscriptionException)
        {
            // A failed lookup cannot establish that the customer does not exist.
        }

        if (found?.Id is int id)
        {
            await CompleteAsync(claim, c => c.CustomerId = id, cancellationToken);
            return id;
        }

        if (claim.Status == MaxioSubscriptionClaim.StatusUnknown && claim.CustomerId.HasValue)
        {
            var stored = claim.CustomerId.Value;
            await CompleteAsync(claim, c => c.CustomerId = stored, cancellationToken);
            return stored;
        }

        throw new MaxioSubscriptionException(
            claim.Status == MaxioSubscriptionClaim.StatusUnknown ? 503 : 409,
            claim.Status == MaxioSubscriptionClaim.StatusUnknown
                ? "The account's Maxio customer is being reconciled. Please retry shortly."
                : "A subscription request for this account is already in progress. Please retry shortly.",
            MaxioFailureKind.ReconciliationRequired);
    }

    private async Task<int> ReconcileCustomerAsync(
        MaxioSubscriptionClaim claim,
        string reference,
        MaxioSubscriptionException original,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        MaxioAdvancedBilling.Models.Customer? found = null;
        try
        {
            found = await ReadCustomerByReferenceAsync(reference, correlationId, cancellationToken);
        }
        catch (MaxioSubscriptionException)
        {
            // The write may have landed; leave the claim unknown for a later retry.
        }

        if (found?.Id is int id)
        {
            await CompleteAsync(claim, c => c.CustomerId = id, cancellationToken);
            return id;
        }

        await MarkUnknownAsync(claim, original.Message, cancellationToken);
        throw new MaxioSubscriptionException(503, "The account's Maxio customer is being reconciled. Please retry shortly.",
            MaxioFailureKind.ReconciliationRequired, original);
    }

    private async Task<int> CreateCustomerAsync(
        string reference,
        string email,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var at = email.IndexOf('@');
        var localPart = at > 0 ? email[..at] : email;

        try
        {
            var response = await Bounded(async token => await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart,
                            LastName = "Subscriber",
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                NoRetries,
                token), cancellationToken, correlationId);

            var id = response.Customer.Id;
            if (id is null)
            {
                throw new MaxioSubscriptionException(502, "The billing provider did not return a customer id.",
                    MaxioFailureKind.UnreadableResponse);
            }

            _logger.LogInformation("Maxio customer created (correlation {CorrelationId}, customer {CustomerId}).",
                correlationId, id.Value);
            return id.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: model => DescribeCustomerErrors(model.Errors),
                otherwise: raw => raw.ReadAsString());
            throw ToFailure(ex.StatusCode, "The billing provider rejected the customer details.", detail, ex, correlationId);
        }
    }

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(
        string userId,
        SubscriptionPlanDto plan,
        int customerId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(userId, plan.Handle);
        var claim = NewClaim(SubscriptionClaimKey(userId, plan.Handle), MaxioSubscriptionClaim.KindSubscription,
            userId, plan.Handle, reference);
        var duplicate = await AcquireClaimAsync(claim, cancellationToken);

        if (duplicate is not null)
        {
            return await ResolveExistingSubscriptionClaimAsync(duplicate, reference, customerId, correlationId, cancellationToken);
        }

        try
        {
            // The app claim stops concurrent duplicates; this lookup also settles a write
            // made before a process restart, when the in-memory claim no longer exists.
            var alreadyCreated = await FindSubscriptionByReferenceAsync(reference, correlationId, cancellationToken);
            if (alreadyCreated is not null)
            {
                await CompleteAsync(claim, c => ApplySubscription(c, alreadyCreated, customerId), cancellationToken);
                return ToSubscriptionDto(alreadyCreated, customerId);
            }

            var subscription = await CreateSubscriptionAsync(plan.Handle, customerId, reference, correlationId, cancellationToken);
            var dto = ToSubscriptionDto(subscription, customerId);
            await CompleteAsync(claim, c => ApplySubscription(c, subscription, customerId), cancellationToken);
            _logger.LogInformation(
                "Subscription created (correlation {CorrelationId}, subscription {SubscriptionId}, state {State}).",
                correlationId, subscription.Id, dto.State);
            return dto;
        }
        catch (MaxioSubscriptionException ex) when (ex.FailureKind == MaxioFailureKind.ProviderRejected)
        {
            await ReleaseAsync(claim, cancellationToken);
            throw;
        }
        catch (MaxioSubscriptionException ex)
        {
            return await ReconcileSubscriptionAsync(claim, reference, customerId, ex, correlationId, cancellationToken);
        }
    }

    private async Task<SubscriptionDto> ResolveExistingSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        string reference,
        int customerId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        claim = await AwaitSettledClaimAsync(claim.ClaimKey, cancellationToken) ?? claim;
        if (claim.Status == MaxioSubscriptionClaim.StatusActive && claim.SubscriptionId.HasValue)
        {
            return StoredSubscriptionDto(claim, customerId);
        }

        MaxioAdvancedBilling.Models.Subscription? found = null;
        try
        {
            found = await FindSubscriptionByReferenceAsync(reference, correlationId, cancellationToken);
        }
        catch (MaxioSubscriptionException)
        {
            // Keep the claim and report it as unresolved rather than inventing an outcome.
        }

        if (found is not null)
        {
            await CompleteAsync(claim, c => ApplySubscription(c, found, customerId), cancellationToken);
            return ToSubscriptionDto(found, customerId);
        }

        throw new MaxioSubscriptionException(
            claim.Status == MaxioSubscriptionClaim.StatusUnknown ? 503 : 409,
            claim.Status == MaxioSubscriptionClaim.StatusUnknown
                ? "This subscription is being reconciled. Please retry shortly."
                : "A subscription for this plan is already in progress. Please retry shortly.",
            MaxioFailureKind.ReconciliationRequired);
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        string reference,
        int customerId,
        MaxioSubscriptionException original,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        MaxioAdvancedBilling.Models.Subscription? found = null;
        try
        {
            found = await FindSubscriptionByReferenceAsync(reference, correlationId, cancellationToken);
        }
        catch (MaxioSubscriptionException)
        {
            // The claim stays unknown; a later request re-reads it by the same reference.
        }

        if (found is not null)
        {
            await CompleteAsync(claim, c => ApplySubscription(c, found, customerId), cancellationToken);
            return ToSubscriptionDto(found, customerId);
        }

        await MarkUnknownAsync(claim, original.Message, cancellationToken);
        throw new MaxioSubscriptionException(503, "This subscription is being reconciled. Please retry shortly.",
            MaxioFailureKind.ReconciliationRequired, original);
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> CreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string reference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(async token => await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // The seeded plans need no payment profile; invoice collection
                            // is the grounded Statements-Architecture value for that case.
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                NoRetries,
                token), cancellationToken, correlationId);

            if (response.Subscription is null)
            {
                throw new MaxioSubscriptionException(502, "The billing provider did not return a subscription.",
                    MaxioFailureKind.UnreadableResponse);
            }

            return response.Subscription;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponseModel: model => string.Join("; ", model.Errors),
                otherwise: raw => raw.ReadAsString());
            throw ToFailure(ex.StatusCode, "The billing provider rejected the subscription.", detail, ex, correlationId);
        }
    }

    // -------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new MaxioSubscriptionException(400, "A user identity is required.");
        }

        var customer = await ReadCustomerByReferenceAsync(CustomerReference(userId), correlationId, cancellationToken);
        if (customer?.Id is not int customerId)
        {
            return [];
        }

        var storedClaims = await _db.MaxioSubscriptionClaims
            .AsNoTracking()
            .Where(c => c.UserId == userId && c.Kind == MaxioSubscriptionClaim.KindSubscription)
            .ToListAsync(cancellationToken);

        var subscriptions = await Bounded(async token => await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: token), cancellationToken, correlationId);

        var result = new List<SubscriptionDto>();
        foreach (var item in subscriptions)
        {
            var subscription = item.Subscription;
            if (subscription is null)
            {
                continue;
            }

            var dto = ToSubscriptionDto(subscription, customerId);
            if (string.IsNullOrEmpty(dto.PlanHandle) && subscription.Id is int id)
            {
                var stored = storedClaims.FirstOrDefault(c => c.SubscriptionId == id);
                if (stored is not null)
                {
                    dto.PlanHandle = stored.PlanHandle;
                    dto.PlanName = stored.PlanName ?? string.Empty;
                }
            }

            result.Add(dto);
        }

        _logger.LogInformation(
            "Subscriptions listed (correlation {CorrelationId}, customer {CustomerId}, count {Count}).",
            correlationId, customerId, result.Count);
        return result;
    }

    // -------------------------------------------------------------- provider

    private async Task<MaxioAdvancedBilling.Models.Customer?> ReadCustomerByReferenceAsync(
        string reference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(async token => await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token), cancellationToken, correlationId);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw ToFailure(ex.StatusCode, "Could not read the Maxio customer.", ex.Error.ReadAsString(), ex, correlationId);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(async token => await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token), cancellationToken, correlationId);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw ToFailure(ex.StatusCode, "Could not look up the Maxio subscription.", ex.StatusCode.ToString(), ex, correlationId);
        }
    }

    private async Task<T> Bounded<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken callerToken,
        Guid correlationId)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(CallBudget);

        try
        {
            return await call(cts.Token);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ToFailure(ex.StatusCode, "The billing provider returned an unreadable response.",
                ex.TargetType.Name, ex, correlationId, MaxioFailureKind.UnreadableResponse);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out (correlation {CorrelationId}, budget {Budget}).",
                correlationId, ex.Timeout);
            throw new MaxioSubscriptionException(504, "The billing provider did not respond in time.",
                MaxioFailureKind.Timeout, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call could not be completed (correlation {CorrelationId}).", correlationId);
            throw new MaxioSubscriptionException(502, "The billing provider is unreachable.",
                MaxioFailureKind.Transport, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are unavailable (correlation {CorrelationId}).", correlationId);
            throw new MaxioSubscriptionException(502, "Billing provider credentials are missing or invalid.",
                MaxioFailureKind.Authentication, ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            throw new MaxioSubscriptionException(504, "The billing provider did not respond in time.",
                MaxioFailureKind.Timeout);
        }
    }

    private MaxioSubscriptionException ToFailure(
        HttpStatusCode providerStatus,
        string callerMessage,
        string detail,
        Exception cause,
        Guid correlationId,
        MaxioFailureKind kind = MaxioFailureKind.ProviderRejected)
    {
        var code = (int)providerStatus;
        var responseStatus = providerStatus switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => 502,
            HttpStatusCode.TooManyRequests => 503,
            _ when code >= 400 && code < 500 => code,
            _ => 502
        };

        _logger.LogError(cause, "Maxio call failed (correlation {CorrelationId}, provider status {Status}): {Detail}",
            correlationId, code, Truncate(detail));
        return new MaxioSubscriptionException(responseStatus, callerMessage, kind, cause);
    }

    private static string Truncate(string value) => value.Length <= 400 ? value : value[..400];

    private static string DescribeCustomerErrors(ErrorsCustomerErrorResponse? errors)
    {
        if (errors is null)
        {
            return "Customer details were rejected.";
        }

        return errors.Match(
            onCustomerError: error => error.Customer ?? "Customer details were rejected.",
            onListOfString: list => string.Join("; ", list),
            otherwise: raw => raw.ToString());
    }

    // ----------------------------------------------------------- claim store

    private static MaxioSubscriptionClaim NewClaim(string key, string kind, string userId, string planHandle, string reference) =>
        new()
        {
            ClaimKey = key,
            Kind = kind,
            UserId = userId,
            PlanHandle = planHandle,
            ProviderReference = reference,
            Status = MaxioSubscriptionClaim.StatusPending,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

    /// <summary>Returns the existing claim when the store refuses a duplicate key.</summary>
    private async Task<MaxioSubscriptionClaim?> AcquireClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException)
        {
            Detach(claim);
            return await LoadClaimAsync(claim.ClaimKey, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            Detach(claim);
            return await LoadClaimAsync(claim.ClaimKey, cancellationToken);
        }
        catch (ArgumentException)
        {
            // The EF Core in-memory provider refuses a duplicate primary key with
            // ArgumentException rather than DbUpdateException; it is still a refusal.
            Detach(claim);
            return await LoadClaimAsync(claim.ClaimKey, cancellationToken);
        }
    }

    private Task<MaxioSubscriptionClaim?> LoadClaimAsync(string key, CancellationToken cancellationToken) =>
        _db.MaxioSubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, cancellationToken);

    /// <summary>
    /// A concurrent loser briefly waits for the winner to record its result, so a
    /// double-click replays the same subscription instead of an unnecessary conflict.
    /// </summary>
    private async Task<MaxioSubscriptionClaim?> AwaitSettledClaimAsync(
        string key,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var current = await LoadClaimAsync(key, cancellationToken);
            if (current is not null && current.Status != MaxioSubscriptionClaim.StatusPending)
            {
                return current;
            }

            await Task.Delay(250, cancellationToken);
        }

        return await LoadClaimAsync(key, cancellationToken);
    }

    private void Detach(MaxioSubscriptionClaim claim)
    {
        if (_db.Entry(claim).State != EntityState.Detached)
        {
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task CompleteAsync(
        MaxioSubscriptionClaim claim,
        Action<MaxioSubscriptionClaim> apply,
        CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.MaxioSubscriptionClaims.Update(claim);
        }

        apply(claim);
        claim.Status = MaxioSubscriptionClaim.StatusActive;
        claim.CompletedAtUtc = DateTimeOffset.UtcNow;
        claim.LastError = null;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkUnknownAsync(
        MaxioSubscriptionClaim claim,
        string callerSafeMessage,
        CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.MaxioSubscriptionClaims.Update(claim);
        }

        claim.Status = MaxioSubscriptionClaim.StatusUnknown;
        claim.LastError = Truncate(callerSafeMessage);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private static void ApplySubscription(
        MaxioSubscriptionClaim claim,
        MaxioAdvancedBilling.Models.Subscription subscription,
        int customerId)
    {
        claim.CustomerId = customerId;
        claim.SubscriptionId = subscription.Id;
        claim.PlanName = subscription.Product?.Name;
        claim.PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        claim.State = subscription.State?.Value;
        claim.NextBillingDate = subscription.CurrentPeriodEndsAt;
    }

    private static SubscriptionDto ToSubscriptionDto(
        MaxioAdvancedBilling.Models.Subscription subscription,
        int customerId) => new()
    {
        Id = subscription.Id ?? 0,
        CustomerId = customerId,
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        State = subscription.State?.Value ?? string.Empty,
        NextBillingDate = subscription.CurrentPeriodEndsAt
    };

    private static SubscriptionDto StoredSubscriptionDto(MaxioSubscriptionClaim claim, int customerId) => new()
    {
        Id = claim.SubscriptionId ?? 0,
        CustomerId = claim.CustomerId ?? customerId,
        Reference = claim.ProviderReference,
        PlanHandle = claim.PlanHandle,
        PlanName = claim.PlanName ?? string.Empty,
        PriceInCents = claim.PriceInCents ?? 0,
        State = claim.State ?? string.Empty,
        NextBillingDate = claim.NextBillingDate
    };

    private static string CustomerReference(string userId) => $"eshop:customer:{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop:subscription:{userId}:{planHandle}";

    private static string CustomerClaimKey(string userId) => $"customer:{userId}";

    private static string SubscriptionClaimKey(string userId, string planHandle) =>
        $"subscription:{userId}:{planHandle}";
}
