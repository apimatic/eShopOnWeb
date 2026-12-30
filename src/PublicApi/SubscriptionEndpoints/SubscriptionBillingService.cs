using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioRequestOptions = MaxioAdvancedBilling.Core.RequestOptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int ProductPageLimit = 10;
    private const int ReconciliationBatchSize = 25;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly AppIdentityDbContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient maxio,
        AppIdentityDbContext dbContext,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingSettings> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _dbContext = dbContext;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(string userId, CancellationToken cancellationToken)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            return await GetPlanCatalogWithinBudgetAsync(budget.Token, userId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout,
                "The subscription catalog did not respond in time.");
        }
    }

    public async Task<MySubscriptionDto> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            var catalog = await GetPlanCatalogWithinBudgetAsync(budget.Token, userId);
            if (catalog.IsTruncated)
            {
                throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable,
                    "The subscription catalog is incomplete. Try again shortly.");
            }

            var plan = catalog.Plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
            {
                throw new SubscriptionBillingException(StatusCodes.Status400BadRequest,
                    "Choose a plan returned by the subscription plans endpoint.");
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user is null)
            {
                throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized,
                    "The account for this token no longer exists.");
            }

            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity,
                    "Add a valid email address to your account before subscribing.");
            }

            var customer = await EnsureCustomerAsync(user, budget.Token, cancellationToken);
            var customerId = customer.Customer?.Id;
            if (customerId is null)
            {
                throw UnknownOutcome("CreateCustomer", userId);
            }

            var (claim, acquired) = await ClaimSubscriptionAsync(userId, plan.Handle, budget.Token);
            if (!acquired)
            {
                var prior = await FindSubscriptionByReferenceAsync(claim.Reference, userId, budget.Token);
                if (!IsSubscriptionReady(prior?.Subscription))
                {
                    prior = await WaitForSubscriptionByReferenceAsync(
                        claim.Reference,
                        userId,
                        budget.Token);
                }

                if (!IsSubscriptionReady(prior?.Subscription))
                {
                    throw UnknownOutcome("CreateSubscription", userId);
                }

                await CompleteSubscriptionClaimAsync(claim, prior!.Subscription!, budget.Token);
                return ToSubscriptionDto(prior.Subscription!, plan);
            }

            var created = await ExecuteWriteAsync<SubscriptionResponse, CreateSubscriptionError>(
                "CreateSubscription",
                userId,
                ct => _maxio.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId.Value,
                                PaymentCollectionMethod = CollectionMethod.Invoice,
                                Reference = claim.Reference
                            }
                        }
                    },
                    new MaxioRequestOptions { MaxRetries = 0 },
                    cancellationToken: ct),
                GetCorrelationId,
                ct => FindSubscriptionByReferenceAsync(claim.Reference, userId, ct),
                async ct =>
                {
                    _dbContext.MaxioSubscriptionClaims.Remove(claim);
                    await _dbContext.SaveChangesAsync(ct);
                },
                cancellationToken,
                budget.Token);

            var subscription = created.Subscription;
            if (!IsSubscriptionReady(subscription))
            {
                var confirmed = await FindSubscriptionByReferenceAsync(claim.Reference, userId, budget.Token);
                if (IsSubscriptionReady(confirmed?.Subscription))
                {
                    subscription = confirmed!.Subscription;
                }
                else
                {
                    var waited = await WaitForSubscriptionByReferenceAsync(
                        claim.Reference,
                        userId,
                        budget.Token);
                    subscription = waited?.Subscription;
                }
            }

            if (!IsSubscriptionReady(subscription))
            {
                throw UnknownOutcome("CreateSubscription", userId);
            }

            await CompleteSubscriptionClaimAsync(claim, subscription!, budget.Token);
            return ToSubscriptionDto(subscription!, plan);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout,
                "The subscription request exceeded its time limit.", outcomeUnknown: true);
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            var user = await _userManager.FindByIdAsync(userId);
            if (user is null)
            {
                throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized,
                    "The account for this token no longer exists.");
            }

            var reference = GetCustomerReference(user.Id);
            var customerResponse = await ReadCustomerByReferenceAsync(reference, userId, budget.Token);
            if (customerResponse?.Customer?.Id is not int customerId)
            {
                var pendingClaim = await _dbContext.MaxioCustomerClaims
                    .AsNoTracking()
                    .SingleOrDefaultAsync(claim => claim.UserId == userId, budget.Token);
                if (pendingClaim is { IsComplete: false })
                {
                    throw UnknownOutcome("CreateCustomer", userId);
                }

                return new MySubscriptionsResponse(Array.Empty<MySubscriptionDto>());
            }

            var subscriptions = await ExecuteReadAsync<IReadOnlyList<SubscriptionResponse>, RawError>(
                "ListCustomerSubscriptions",
                userId,
                ct => _maxio.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct),
                GetCorrelationId,
                budget.Token);

            var result = (subscriptions ?? Array.Empty<SubscriptionResponse>())
                .Where(response => response?.Subscription is not null)
                .Select(response => ToSubscriptionDto(response.Subscription!, plan: null))
                .ToArray();
            return new MySubscriptionsResponse(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout,
                "Your subscriptions did not load in time.");
        }
    }

    public async Task ReconcilePendingClaimsAsync(CancellationToken stoppingToken)
    {
        using var budget = StartBudget(stoppingToken);
        try
        {
            var customers = await _dbContext.MaxioCustomerClaims
                .Where(claim => !claim.IsComplete)
                .OrderBy(claim => claim.LastCheckedAtUtc)
                .Take(ReconciliationBatchSize)
                .ToListAsync(budget.Token);

            foreach (var claim in customers)
            {
                try
                {
                    var response = await ReadCustomerByReferenceAsync(claim.Reference, claim.UserId, budget.Token);
                    if (response?.Customer?.Id is int customerId)
                    {
                        claim.CustomerId = customerId;
                        claim.IsComplete = true;
                    }

                    claim.LastCheckedAtUtc = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
                catch (SubscriptionBillingException)
                {
                    claim.LastCheckedAtUtc = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
            }

            var subscriptions = await _dbContext.MaxioSubscriptionClaims
                .Where(claim => !claim.IsComplete)
                .OrderBy(claim => claim.LastCheckedAtUtc)
                .Take(ReconciliationBatchSize)
                .ToListAsync(budget.Token);

            foreach (var claim in subscriptions)
            {
                try
                {
                    var response = await FindSubscriptionByReferenceAsync(claim.Reference, claim.UserId, budget.Token);
                    if (response?.Subscription is not null)
                    {
                        claim.SubscriptionId = response.Subscription.Id;
                        claim.IsComplete = true;
                    }

                    claim.LastCheckedAtUtc = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
                catch (SubscriptionBillingException)
                {
                    claim.LastCheckedAtUtc = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // The bounded sweep resumes on the next timer tick.
        }
    }

    private async Task<SubscriptionPlansResponse> GetPlanCatalogWithinBudgetAsync(
        CancellationToken cancellationToken,
        string userId)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;

        for (var page = 1; page <= ProductPageLimit; page++)
        {
            var products = await ExecuteReadAsync<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                "ListProductsForProductFamily",
                userId,
                ct => _maxio.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductPageSize
                    },
                    cancellationToken: ct),
                GetCorrelationId,
                cancellationToken);

            var items = products ?? Array.Empty<ProductResponse>();
            foreach (var item in items)
            {
                var product = item?.Product;
                if (product?.Handle is not { Length: > 0 } handle ||
                    product.Name is not { Length: > 0 } name ||
                    product.PriceInCents is not long priceInCents ||
                    product.Interval is not int interval || interval <= 0 ||
                    product.IntervalUnit is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    handle,
                    name,
                    priceInCents,
                    priceInCents / 100m,
                    interval,
                    product.IntervalUnit.Value));
            }

            if (items.Count < ProductPageSize)
            {
                break;
            }

            if (page == ProductPageLimit)
            {
                truncated = true;
            }
        }

        var orderedPlans = plans
            .OrderByDescending(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new SubscriptionPlansResponse(orderedPlans, truncated);
    }

    private async Task<CustomerResponse> EnsureCustomerAsync(
        ApplicationUser user,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        var reference = GetCustomerReference(user.Id);
        var (claim, acquired) = await ClaimCustomerAsync(user.Id, reference, cancellationToken);

        var existing = await ReadCustomerByReferenceAsync(reference, user.Id, cancellationToken);
        if (existing?.Customer?.Id is int existingCustomerId)
        {
            await CompleteCustomerClaimAsync(claim, existingCustomerId, cancellationToken);
            return existing;
        }

        if (!acquired)
        {
            existing = await WaitForCustomerByReferenceAsync(reference, user.Id, cancellationToken);
            if (existing?.Customer?.Id is not int confirmedCustomerId)
            {
                throw UnknownOutcome("CreateCustomer", user.Id);
            }

            await CompleteCustomerClaimAsync(claim, confirmedCustomerId, cancellationToken);
            return existing;
        }

        var firstName = GetFirstNameFromEmail(user.Email!);
        var created = await ExecuteWriteAsync<CustomerResponse, CreateCustomerError>(
            "CreateCustomer",
            user.Id,
            ct => _maxio.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = "Shopper",
                            Email = user.Email!,
                            Reference = reference
                        }
                    }
                },
                new MaxioRequestOptions { MaxRetries = 0 },
                cancellationToken: ct),
            GetCorrelationId,
            ct => ReadCustomerByReferenceAsync(reference, user.Id, ct),
            async ct =>
            {
                _dbContext.MaxioCustomerClaims.Remove(claim);
                await _dbContext.SaveChangesAsync(ct);
            },
            callerToken,
            cancellationToken);

        if (created.Customer?.Id is not int customerId)
        {
            var confirmed = await ReadCustomerByReferenceAsync(reference, user.Id, cancellationToken);
            if (confirmed?.Customer?.Id is not int confirmedCustomerId)
            {
                throw UnknownOutcome("CreateCustomer", user.Id);
            }

            created = confirmed;
            customerId = confirmedCustomerId;
        }

        await CompleteCustomerClaimAsync(claim, customerId, cancellationToken);
        return created;
    }

    private async Task<(MaxioCustomerClaim Claim, bool Acquired)> ClaimCustomerAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioCustomerClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(claim => claim.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            return (_dbContext.MaxioCustomerClaims.Attach(existing).Entity, false);
        }

        var claim = new MaxioCustomerClaim { UserId = userId, Reference = reference };
        _dbContext.MaxioCustomerClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            var raced = await _dbContext.MaxioCustomerClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            return (_dbContext.MaxioCustomerClaims.Attach(raced).Entity, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Acquired)> ClaimSubscriptionAsync(
        string userId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioSubscriptionClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(claim => claim.UserId == userId && claim.ProductHandle == productHandle, cancellationToken);
        if (existing is not null)
        {
            return (_dbContext.MaxioSubscriptionClaims.Attach(existing).Entity, false);
        }

        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = productHandle,
            Reference = $"eshop-sub-{Guid.NewGuid():N}"
        };
        _dbContext.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            var raced = await _dbContext.MaxioSubscriptionClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == productHandle, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            return (_dbContext.MaxioSubscriptionClaims.Attach(raced).Entity, false);
        }
    }

    private async Task<CustomerResponse?> ReadCustomerByReferenceAsync(
        string reference,
        string userId,
        CancellationToken cancellationToken) =>
        await ExecuteReadAsync<CustomerResponse, RawError>(
            "ReadCustomerByReference",
            userId,
            ct => _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct),
            GetCorrelationId,
            cancellationToken,
            isExpectedNotFound: static (statusCode, _) => statusCode == HttpStatusCode.NotFound);

    private async Task<CustomerResponse?> WaitForCustomerByReferenceAsync(
        string reference,
        string userId,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(200);
        var maximumWait = TimeSpan.FromSeconds(8);

        while (elapsed.Elapsed < maximumWait)
        {
            await Task.Delay(delay, cancellationToken);
            var response = await ReadCustomerByReferenceAsync(reference, userId, cancellationToken);
            if (response?.Customer?.Id is not null)
            {
                return response;
            }

            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1_000));
        }

        return null;
    }

    private async Task<SubscriptionResponse?> FindSubscriptionByReferenceAsync(
        string reference,
        string userId,
        CancellationToken cancellationToken) =>
        await ExecuteReadAsync<SubscriptionResponse, FindSubscriptionError>(
            "FindSubscription",
            userId,
            ct => _maxio.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct),
            GetCorrelationId,
            cancellationToken,
            isExpectedNotFound: static (statusCode, error) =>
                statusCode == HttpStatusCode.NotFound && error.TryGetNoContent(out _));

    private async Task<SubscriptionResponse?> WaitForSubscriptionByReferenceAsync(
        string reference,
        string userId,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(200);
        var maximumWait = TimeSpan.FromSeconds(8);

        while (elapsed.Elapsed < maximumWait)
        {
            await Task.Delay(delay, cancellationToken);
            var response = await FindSubscriptionByReferenceAsync(reference, userId, cancellationToken);
            if (IsSubscriptionReady(response?.Subscription))
            {
                return response;
            }

            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1_000));
        }

        return null;
    }

    private static bool IsSubscriptionReady(Subscription? subscription) =>
        subscription?.Id is not null &&
        subscription.NextAssessmentAt is not null &&
        !string.IsNullOrWhiteSpace(subscription.State?.Value) &&
        !string.Equals(subscription.State.Value, "pending", StringComparison.OrdinalIgnoreCase);

    private async Task<TResponse?> ExecuteReadAsync<TResponse, TError>(
        string operation,
        string userId,
        Func<CancellationToken, Task<TResponse>> call,
        Func<TError, string?> correlationId,
        CancellationToken cancellationToken,
        Func<HttpStatusCode, TError, bool>? isExpectedNotFound = null)
        where TResponse : class
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure(operation, userId, ex.StatusCode, correlationId: null, "unreadable response");
            throw MapProviderFailure(operation, ex.StatusCode);
        }
        catch (ApiException<TError> ex)
        {
            if (isExpectedNotFound?.Invoke(ex.StatusCode, ex.Error) == true)
            {
                return null;
            }

            var correlation = correlationId(ex.Error);
            LogProviderFailure(operation, userId, ex.StatusCode, correlation, "API error");
            throw MapProviderFailure(operation, ex.StatusCode);
        }
        catch (ApiException ex)
        {
            LogProviderFailure(operation, userId, ex.StatusCode, correlationId: null, "API error");
            throw MapProviderFailure(operation, ex.StatusCode);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "timeout");
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout,
                "The billing provider did not respond in time.");
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "connection failure");
            throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is temporarily unavailable.");
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "authentication failure");
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway,
                "The billing provider is not configured correctly.");
        }
        catch (SdkException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "SDK failure");
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway,
                "The billing provider could not complete the request.");
        }
    }

    private async Task<TResponse> ExecuteWriteAsync<TResponse, TError>(
        string operation,
        string userId,
        Func<CancellationToken, Task<TResponse>> call,
        Func<TError, string?> correlationId,
        Func<CancellationToken, Task<TResponse?>> reconcile,
        Func<CancellationToken, Task> releaseClaim,
        CancellationToken callerToken,
        CancellationToken budgetToken)
        where TResponse : class
    {
        try
        {
            return await call(budgetToken);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure(operation, userId, ex.StatusCode, correlationId: null, "unreadable response");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            if (IsDefiniteRejection(ex.StatusCode))
            {
                await releaseClaim(budgetToken);
                throw MapDefiniteRejection(ex.StatusCode);
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (ApiException<TError> ex)
        {
            LogProviderFailure(operation, userId, ex.StatusCode, correlationId(ex.Error), "API error");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            if (IsDefiniteRejection(ex.StatusCode))
            {
                await releaseClaim(budgetToken);
                throw MapDefiniteRejection(ex.StatusCode);
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (ApiException ex)
        {
            LogProviderFailure(operation, userId, ex.StatusCode, correlationId: null, "API error");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            if (IsDefiniteRejection(ex.StatusCode))
            {
                await releaseClaim(budgetToken);
                throw MapDefiniteRejection(ex.StatusCode);
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "timeout; outcome unknown");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "connection failure; outcome unknown");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "authentication failure");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (SdkException)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "SDK failure; outcome unknown");
            var recovered = await TryReconcileAsync(reconcile, callerToken, budgetToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw UnknownOutcome(operation, userId);
        }
        catch (OperationCanceledException) when (budgetToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            LogProviderFailure(operation, userId, null, correlationId: null, "request budget elapsed; outcome unknown");
            throw UnknownOutcome(operation, userId);
        }
    }

    private async Task<TResponse?> TryReconcileAsync<TResponse>(
        Func<CancellationToken, Task<TResponse?>> reconcile,
        CancellationToken callerToken,
        CancellationToken budgetToken)
        where TResponse : class
    {
        try
        {
            return await reconcile(budgetToken);
        }
        catch (SubscriptionBillingException)
        {
            return null;
        }
        catch (OperationCanceledException) when (budgetToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task CompleteCustomerClaimAsync(
        MaxioCustomerClaim claim,
        int customerId,
        CancellationToken cancellationToken)
    {
        claim.CustomerId = customerId;
        claim.IsComplete = true;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _logger.LogWarning("Maxio customer {CustomerReference} was confirmed for eShop user {UserId}, but its local claim could not be completed.",
                claim.Reference, claim.UserId);
            throw UnknownOutcome("CreateCustomer", claim.UserId);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        claim.SubscriptionId = subscription.Id;
        claim.IsComplete = true;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _logger.LogWarning("Maxio subscription {SubscriptionReference} was confirmed for eShop user {UserId}, but its local claim could not be completed.",
                claim.Reference, claim.UserId);
            throw UnknownOutcome("CreateSubscription", claim.UserId);
        }
    }

    private static MySubscriptionDto ToSubscriptionDto(Subscription subscription, SubscriptionPlanDto? plan)
    {
        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents;
        return new MySubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle ?? plan?.Handle,
            subscription.Product?.Name ?? plan?.Name,
            priceInCents,
            priceInCents is null ? null : priceInCents.Value / 100m,
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt);
    }

    private static string GetCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string GetFirstNameFromEmail(string email)
    {
        var localPart = email.Split('@', 2)[0];
        var sanitized = new string(localPart
            .Where(character => char.IsLetterOrDigit(character) || character == ' ' || character == '-')
            .ToArray())
            .Trim();

        if (sanitized.Length > 64)
        {
            sanitized = sanitized[..64];
        }

        return string.IsNullOrWhiteSpace(sanitized) ? "Shopper" : sanitized;
    }

    private static string? GetCorrelationId(ListProductsForProductFamilyError error) =>
        error.Match(onString: _ => null, otherwise: raw => GetCorrelationId(raw));

    private static string? GetCorrelationId(CreateCustomerError error) =>
        error.Match(
            onCustomerErrorResponseModel: model => GetCorrelationId(model.AdditionalProperties),
            otherwise: raw => GetCorrelationId(raw));

    private static string? GetCorrelationId(CreateSubscriptionError error) =>
        error.Match(
            onErrorListResponseModel: model => GetCorrelationId(model.AdditionalProperties),
            otherwise: raw => GetCorrelationId(raw));

    private static string? GetCorrelationId(FindSubscriptionError error) =>
        error.Match(
            onNoContent: raw => GetCorrelationId(raw),
            otherwise: raw => GetCorrelationId(raw));

    private static string? GetCorrelationId(AdditionalProperties additionalProperties) =>
        additionalProperties.TryGetValue<string>("correlation_id", out var correlationId)
            ? correlationId
            : null;

    private static string? GetCorrelationId(RawError error)
    {
        try
        {
            using var document = JsonDocument.Parse(error.ReadAsBytes());
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("correlation_id", out var property) &&
                property.ValueKind == JsonValueKind.String)
            {
                return property.GetString();
            }
        }
        catch (JsonException)
        {
            // Error bodies are not logged; malformed bodies simply have no correlation value to record.
        }

        return null;
    }

    private void LogProviderFailure(
        string operation,
        string userId,
        HttpStatusCode? statusCode,
        string? correlationId,
        string failureKind)
    {
        _logger.LogWarning(
            "Maxio {Operation} failed for eShop user {UserId}; kind {FailureKind}, status {StatusCode}, correlation {CorrelationId}.",
            operation,
            userId,
            failureKind,
            statusCode is null ? null : (int)statusCode.Value,
            correlationId);
    }

    private static SubscriptionBillingException MapProviderFailure(string operation, HttpStatusCode statusCode)
    {
        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is temporarily rate limited.");
        }

        if (statusCode == HttpStatusCode.RequestTimeout)
        {
            return new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout,
                "The billing provider did not respond in time.");
        }

        return new SubscriptionBillingException(StatusCodes.Status502BadGateway,
            $"The billing provider could not complete {operation}.");
    }

    private SubscriptionBillingException UnknownOutcome(string operation, string userId)
    {
        _logger.LogWarning("Maxio {Operation} outcome remains unresolved for eShop user {UserId}.", operation, userId);
        return new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable,
            "The billing provider is checking this request. Do not submit it again; check your subscriptions shortly.",
            outcomeUnknown: true);
    }

    private static bool IsDefiniteRejection(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity;

    private static SubscriptionBillingException MapDefiniteRejection(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.UnprocessableEntity
            ? new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity,
                "The billing provider rejected the subscription details.")
            : new SubscriptionBillingException(StatusCodes.Status502BadGateway,
                "The billing provider credentials were rejected.");

    private static CancellationTokenSource StartBudget(CancellationToken callerToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }
}
