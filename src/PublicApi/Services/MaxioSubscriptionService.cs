using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed record SubscriptionPlanListResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsPartial);

public sealed record SubscriptionConfirmation(SubscriptionDto Subscription, bool IsExisting);

public sealed record MySubscriptionsResult(IReadOnlyList<SubscriptionDto> Subscriptions, bool IsPartial);

public sealed class MaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioCustomerService _customerService;
    private readonly MaxioUserResolver _userResolver;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioCustomerService customerService,
        MaxioUserResolver userResolver,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _customerService = customerService;
        _userResolver = userResolver;
        _options = options;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResult> ListPlansAsync(CancellationToken requestAborted)
    {
        var plans = new List<SubscriptionPlanDto>();
        var isPartial = false;
        var productFamilyId = "handle:" + _options.Value.ProductFamilyHandle;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await MaxioCalls.Bounded(
                    token => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = productFamilyId,
                            Page = page,
                            PerPage = PageSize,
                            IncludeArchived = false
                        },
                        cancellationToken: token),
                    requestAborted);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogWarning(
                    "Maxio ListProductsForProductFamily was refused with status {StatusCode}.",
                    (int)ex.StatusCode);
                throw new MaxioProviderException(
                    ExtractPlanListError(ex.Error),
                    (int)ex.StatusCode == 404 ? 502 : MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                    ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(
                    ex,
                    "Maxio ListProductsForProductFamily returned an unreadable body with status {StatusCode}.",
                    (int)ex.StatusCode);
                throw new MaxioProviderException(
                    "The billing provider returned an unreadable plan catalog response.",
                    MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                    ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Maxio ListProductsForProductFamily transport failure.");
                throw new MaxioProviderException(
                    "The billing provider is unavailable.",
                    ex is SdkTimeoutException ? 504 : 502,
                    ex);
            }
            catch (MaxioBudgetExceededException ex)
            {
                _logger.LogWarning(ex, "Maxio ListProductsForProductFamily exceeded the request budget.");
                throw new MaxioProviderException(
                    "The billing provider request timed out.",
                    504,
                    ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio plan catalog credentials could not be applied.");
                throw new MaxioProviderException(
                    "Billing provider credentials are not configured correctly.",
                    502,
                    ex);
            }

            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                if (product.ArchivedAt.HasValue)
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                isPartial = true;
            }
        }

        return new SubscriptionPlanListResult(plans, isPartial);
    }

    public async Task<SubscriptionConfirmation> SubscribeAsync(
        ClaimsPrincipal principal,
        string requestedPlanHandle,
        CancellationToken requestAborted)
    {
        var planHandle = (requestedPlanHandle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioValidationException("A plan handle is required.");
        }

        var user = await _userResolver.ResolveAsync(principal, requestAborted);
        var planResult = await ListPlansAsync(requestAborted);
        var plan = planResult.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new MaxioValidationException("The requested subscription plan is not available.");
        }

        var customer = await _customerService.EnsureCustomerAsync(user, requestAborted);
        var canonicalHandle = plan.Handle;
        var reference = MaxioReferences.Subscription(user.UserId, canonicalHandle);
        var now = DateTimeOffset.UtcNow;

        var claim = new MaxioSubscriptionClaim
        {
            UserId = user.UserId,
            PlanHandle = canonicalHandle,
            SubscriptionReference = reference,
            MaxioCustomerId = customer.CustomerId,
            PlanName = plan.Name,
            PriceInCents = plan.PriceInCents,
            State = MaxioClaimStates.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        if (!await TryAcquireClaimAsync(claim, requestAborted))
        {
            var existing = await WaitForClaimAsync(user.UserId, canonicalHandle, requestAborted);
            if (existing is null)
            {
                throw new MaxioConflictException("A subscription request for this plan is already in progress.");
            }

            if (existing.State == MaxioClaimStates.Completed && existing.MaxioSubscriptionId.HasValue)
            {
                return new SubscriptionConfirmation(MapClaim(existing), true);
            }

            if (existing.State == MaxioClaimStates.Unknown)
            {
                var settled = await TrySettleUnknownClaimAsync(existing, requestAborted);
                if (settled is not null)
                {
                    return new SubscriptionConfirmation(settled, true);
                }

                throw new MaxioUnknownOutcomeException(
                    "The subscription outcome could not be confirmed yet. Retry shortly.");
            }

            throw new MaxioConflictException("A subscription request for this plan is already in progress.");
        }

        try
        {
            var request = new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = canonicalHandle,
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                        CustomerId = customer.CustomerId,
                        Reference = reference
                    }
                }
            };

            var response = await MaxioCalls.Bounded(
                token => _client.Subscriptions.CreateSubscription(
                    request,
                    new RequestOptions { MaxRetries = 0 },
                    token),
                requestAborted);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                return await SettleUnknownOrThrowAsync(
                    claim,
                    canonicalHandle,
                    plan.Name,
                    customer.CustomerId,
                    user.UserId,
                    requestAborted);
            }

            var dto = MapSubscription(subscription, canonicalHandle, plan.Name, customer.CustomerId, reference);
            await CompleteClaimAsync(claim, dto, requestAborted);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId}.",
                dto.SubscriptionId,
                user.UserId);
            return new SubscriptionConfirmation(dto, false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if ((int)ex.StatusCode >= 500)
            {
                _logger.LogWarning(
                    "Maxio CreateSubscription returned status {StatusCode}; outcome unknown for user {UserId}.",
                    (int)ex.StatusCode,
                    user.UserId);
                return await SettleUnknownOrThrowAsync(
                    claim,
                    canonicalHandle,
                    plan.Name,
                    customer.CustomerId,
                    user.UserId,
                    requestAborted);
            }

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var existing = await TryFindAfterRefusalAsync(reference, user.UserId, requestAborted);
                if (existing is not null)
                {
                    var dto = MapSubscription(existing, canonicalHandle, plan.Name, customer.CustomerId, reference);
                    await CompleteClaimAsync(claim, dto, requestAborted);
                    return new SubscriptionConfirmation(dto, true);
                }
            }

            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogWarning(
                "Maxio CreateSubscription was refused with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                user.UserId);
            throw new MaxioProviderException(
                ExtractSubscriptionError(ex.Error),
                MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccess((int)ex.StatusCode))
            {
                return await SettleUnknownOrThrowAsync(
                    claim,
                    canonicalHandle,
                    plan.Name,
                    customer.CustomerId,
                    user.UserId,
                    requestAborted);
            }

            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogError(
                ex,
                "Maxio CreateSubscription returned an unreadable error response with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                user.UserId);
            throw new MaxioProviderException(
                "The billing provider returned an unreadable subscription response.",
                MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateSubscription transport failure; outcome unknown for user {UserId}.",
                user.UserId);
            return await SettleUnknownOrThrowAsync(
                claim,
                canonicalHandle,
                plan.Name,
                customer.CustomerId,
                user.UserId,
                requestAborted);
        }
        catch (MaxioBudgetExceededException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateSubscription exceeded the request budget; outcome unknown for user {UserId}.",
                user.UserId);
            return await SettleUnknownOrThrowAsync(
                claim,
                canonicalHandle,
                plan.Name,
                customer.CustomerId,
                user.UserId,
                requestAborted);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogError(ex, "Maxio subscription credentials could not be applied.");
            throw new MaxioProviderException(
                "Billing provider credentials are not configured correctly.",
                502,
                ex);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            await MarkClaimUnknownAsync(claim, CancellationToken.None);
            throw;
        }
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken requestAborted)
    {
        var user = await _userResolver.ResolveAsync(principal, requestAborted);
        var reference = MaxioReferences.Customer(user.UserId);
        var customerId = await _customerService.ReadCustomerByReferenceAsync(
            reference,
            user.UserId,
            requestAborted);

        if (!customerId.HasValue)
        {
            return new MySubscriptionsResult(Array.Empty<SubscriptionDto>(), false);
        }

        var subscriptions = new List<SubscriptionDto>();
        var isPartial = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<SubscriptionResponse> items;
            try
            {
                items = await MaxioCalls.Bounded(
                    token => _client.Subscriptions.ListSubscriptions(
                        new ListSubscriptionsRequest
                        {
                            CustomerId = customerId.Value,
                            Page = page,
                            PerPage = PageSize
                        },
                        cancellationToken: token),
                    requestAborted);
            }
            catch (ApiException<RawError> ex)
            {
                _logger.LogWarning(
                    "Maxio ListSubscriptions was refused with status {StatusCode} for user {UserId}.",
                    (int)ex.StatusCode,
                    user.UserId);
                throw new MaxioProviderException(
                    "The billing provider rejected the subscription list request.",
                    MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                    ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(
                    ex,
                    "Maxio ListSubscriptions returned an unreadable body with status {StatusCode} for user {UserId}.",
                    (int)ex.StatusCode,
                    user.UserId);
                throw new MaxioProviderException(
                    "The billing provider returned an unreadable subscription response.",
                    MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                    ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Maxio ListSubscriptions transport failure for user {UserId}.",
                    user.UserId);
                throw new MaxioProviderException(
                    "The billing provider is unavailable.",
                    ex is SdkTimeoutException ? 504 : 502,
                    ex);
            }
            catch (MaxioBudgetExceededException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Maxio ListSubscriptions exceeded the request budget for user {UserId}.",
                    user.UserId);
                throw new MaxioProviderException(
                    "The billing provider request timed out.",
                    504,
                    ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio subscription list credentials could not be applied.");
                throw new MaxioProviderException(
                    "Billing provider credentials are not configured correctly.",
                    502,
                    ex);
            }

            foreach (var item in items)
            {
                if (item.Subscription is null)
                {
                    continue;
                }

                subscriptions.Add(MapSubscription(
                    item.Subscription,
                    string.Empty,
                    string.Empty,
                    customerId.Value,
                    string.Empty));
            }

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                isPartial = true;
            }
        }

        return new MySubscriptionsResult(subscriptions, isPartial);
    }

    public async Task SweepUnknownAsync(CancellationToken cancellationToken)
    {
        var claims = await _db.MaxioSubscriptionClaims
            .Where(c => c.State == MaxioClaimStates.Unknown)
            .ToListAsync(cancellationToken);

        foreach (var claim in claims)
        {
            var settled = await TrySettleUnknownClaimAsync(claim, cancellationToken);
            if (settled is not null)
            {
                _logger.LogInformation(
                    "Reconciled unknown Maxio subscription claim {SubscriptionId} for user {UserId}.",
                    claim.MaxioSubscriptionId,
                    claim.UserId);
            }
        }
    }

    private async Task<SubscriptionConfirmation> SettleUnknownOrThrowAsync(
        MaxioSubscriptionClaim claim,
        string planHandle,
        string planName,
        int customerId,
        string userId,
        CancellationToken requestAborted)
    {
        var settled = await TrySettleUnknownClaimAsync(claim, requestAborted);
        if (settled is not null)
        {
            _logger.LogInformation(
                "Reconciled Maxio subscription {SubscriptionId} after unknown outcome for user {UserId}.",
                settled.SubscriptionId,
                userId);
            return new SubscriptionConfirmation(settled, false);
        }

        throw new MaxioUnknownOutcomeException(
            "The subscription outcome could not be confirmed yet. Retry shortly.");
    }

    private async Task<SubscriptionDto?> TrySettleUnknownClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken requestAborted)
    {
        try
        {
            var subscription = await FindSubscriptionCoreAsync(
                claim.SubscriptionReference,
                claim.UserId,
                requestAborted);

            if (subscription is not null)
            {
                var dto = MapSubscription(
                    subscription,
                    claim.PlanHandle,
                    claim.PlanName ?? claim.PlanHandle,
                    claim.MaxioCustomerId,
                    claim.SubscriptionReference);
                await CompleteClaimAsync(claim, dto, requestAborted);
                return dto;
            }

            await MarkClaimUnknownAsync(claim, requestAborted);
            return null;
        }
        catch (MaxioProviderException)
        {
            await MarkClaimUnknownAsync(claim, requestAborted);
            return null;
        }
    }

    private async Task<Subscription?> TryFindAfterRefusalAsync(
        string reference,
        string userId,
        CancellationToken requestAborted)
    {
        try
        {
            return await FindSubscriptionCoreAsync(reference, userId, requestAborted);
        }
        catch (MaxioProviderException)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionCoreAsync(
        string reference,
        string userId,
        CancellationToken requestAborted)
    {
        try
        {
            var response = await MaxioCalls.Bounded(
                token => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token),
                requestAborted);

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogWarning(
                "Maxio FindSubscription was refused with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                userId);
            throw new MaxioProviderException(
                "The billing provider rejected the subscription lookup.",
                MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio FindSubscription returned an unreadable body with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                userId);
            throw new MaxioProviderException(
                "The billing provider returned an unreadable subscription response.",
                MaxioCustomerService.MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio FindSubscription transport failure for user {UserId}.",
                userId);
            throw new MaxioProviderException(
                "The billing provider is unavailable.",
                ex is SdkTimeoutException ? 504 : 502,
                ex);
        }
        catch (MaxioBudgetExceededException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio FindSubscription exceeded the request budget for user {UserId}.",
                userId);
            throw new MaxioProviderException(
                "The billing provider request timed out.",
                504,
                ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio subscription lookup credentials could not be applied.");
            throw new MaxioProviderException(
                "Billing provider credentials are not configured correctly.",
                502,
                ex);
        }
    }

    private async Task<bool> TryAcquireClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            if (_db.Entry(claim).State != EntityState.Detached)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            _logger.LogDebug(
                ex,
                "Maxio subscription claim already exists for user {UserId} and plan {PlanHandle}.",
                claim.UserId,
                claim.PlanHandle);
            return false;
        }
    }

    private async Task<MaxioSubscriptionClaim?> WaitForClaimAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);

            if (claim is null)
            {
                return null;
            }

            if (claim.State != MaxioClaimStates.Pending || DateTimeOffset.UtcNow >= deadline)
            {
                return claim;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task CompleteClaimAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionDto dto,
        CancellationToken cancellationToken)
    {
        claim.MaxioCustomerId = dto.CustomerId;
        claim.MaxioSubscriptionId = dto.SubscriptionId;
        claim.PlanName = dto.PlanName;
        claim.PriceInCents = dto.PriceInCents;
        claim.SubscriptionState = dto.State;
        claim.NextBillingAt = dto.NextBillingDate;
        claim.CurrentPeriodEndsAt = dto.CurrentPeriodEndsAt;
        claim.State = MaxioClaimStates.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await PersistClaimAsync(claim, cancellationToken);
    }

    private async Task MarkClaimUnknownAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        claim.State = MaxioClaimStates.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await PersistClaimAsync(claim, cancellationToken);
    }

    private async Task PersistClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.MaxioSubscriptionClaims.Update(claim);
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to release Maxio subscription claim for user {UserId} and plan {PlanHandle}.",
                claim.UserId,
                claim.PlanHandle);
        }
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        var priceInCents = product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            ProductId = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? "Plan",
            Description = product.Description,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.ToString(),
            RequireCreditCard = product.RequireCreditCard
        };
    }

    private static SubscriptionDto MapSubscription(
        Subscription subscription,
        string fallbackHandle,
        string fallbackName,
        int? fallbackCustomerId,
        string fallbackReference)
    {
        var priceInCents = subscription.ProductPriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            Reference = subscription.Reference ?? fallbackReference,
            CustomerId = subscription.Customer?.Id ?? fallbackCustomerId,
            PlanHandle = subscription.Product?.Handle ?? fallbackHandle,
            PlanName = subscription.Product?.Name ?? fallbackName,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            State = subscription.State?.ToString() ?? "unknown",
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt
        };
    }

    private static SubscriptionDto MapClaim(MaxioSubscriptionClaim claim)
    {
        var priceInCents = claim.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = claim.MaxioSubscriptionId,
            Reference = claim.SubscriptionReference,
            CustomerId = claim.MaxioCustomerId,
            PlanHandle = claim.PlanHandle,
            PlanName = claim.PlanName ?? claim.PlanHandle,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            State = claim.SubscriptionState ?? "unknown",
            NextBillingDate = claim.NextBillingAt,
            CurrentPeriodEndsAt = claim.CurrentPeriodEndsAt
        };
    }

    private static string ExtractPlanListError(ListProductsForProductFamilyError error)
    {
        return error.Match(
            onString: value => string.IsNullOrWhiteSpace(value)
                ? "The configured product family was not found."
                : value,
            otherwise: _ => "The billing provider rejected the plan catalog request.");
    }

    private static string ExtractSubscriptionError(CreateSubscriptionError error)
    {
        return error.Match(
            onErrorListResponseModel: model =>
                model.Errors.Count > 0
                    ? string.Join(" ", model.Errors)
                    : "The billing provider rejected the subscription.",
            otherwise: _ => "The billing provider rejected the subscription.");
    }

    private static bool IsSuccess(int statusCode) => statusCode >= 200 && statusCode < 300;
}
