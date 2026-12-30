using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int MaximumCatalogPages = 100;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);
    private const string CustomerReferencePrefix = "eshop-c-";
    private const string SubscriptionReferencePrefix = "eshop-s-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(int page, CancellationToken cancellationToken)
    {
        if (page < 1 || page > MaximumCatalogPages)
        {
            throw new SubscriptionBillingException("The requested plan page is outside the supported range.", 400);
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var (familyId, familyHandle) = await ResolveProductFamilyAsync(cancellationToken, budget.Token);
            var products = await ListProductPageAsync(familyId, familyHandle, page, cancellationToken, budget.Token);
            var plans = products
                .Where(item => item?.Product?.Handle is not null)
                .Select(item => new SubscriptionPlanDto(
                    item.Product!.Handle!,
                    item.Product.Name ?? item.Product.Handle!,
                    item.Product.PriceInCents))
                .ToArray();
            var hasMore = products.Count == ProductPageSize;
            return new SubscriptionPlansResponse(plans, hasMore, hasMore && page < MaximumCatalogPages ? page + 1 : null);
        }
        catch (MaxioProviderException ex)
        {
            LogProviderFailure(ex);
            throw ToPublicException(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            LogBudgetExpired("ListSubscriptionPlans", false);
            throw new SubscriptionBillingException("The subscription catalog did not respond in time.", 504, ex);
        }
    }

    public async Task<SubscriptionActionResponse> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionBillingException("The authenticated user could not be identified.", 401);
        }

        if (string.IsNullOrWhiteSpace(planHandle) || planHandle.Length > 255)
        {
            throw new SubscriptionBillingException("A valid plan handle is required.", 400);
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var (familyId, familyHandle) = await ResolveProductFamilyAsync(cancellationToken, budget.Token);
            var plan = await FindPlanInCompleteCatalogAsync(familyId, familyHandle, planHandle, cancellationToken, budget.Token);
            if (plan is null)
            {
                throw new SubscriptionBillingException("The requested plan is not available.", 400);
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user is null)
            {
                throw new SubscriptionBillingException("The authenticated account no longer exists.", 401);
            }

            var customer = await EnsureCustomerAsync(user, cancellationToken, budget.Token);
            if (customer.IsPending)
            {
                return new SubscriptionActionResponse(planHandle, true, null);
            }

            var subscription = await EnsureSubscriptionAsync(
                userId,
                customer.CustomerId,
                plan,
                cancellationToken,
                budget.Token);
            return subscription.IsPending
                ? new SubscriptionActionResponse(planHandle, true, null)
                : new SubscriptionActionResponse(planHandle, false, MapSubscription(subscription.Subscription!));
        }
        catch (MaxioProviderException ex)
        {
            LogProviderFailure(ex);
            throw ToPublicException(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            LogBudgetExpired("CreateSubscription", true);
            throw new SubscriptionBillingException("Subscription billing timed out. Check your subscriptions before retrying.", 504, ex);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionBillingException("The authenticated user could not be identified.", 401);
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var customerReference = BuildCustomerReference(userId);
            var customer = await FindCustomerAsync(customerReference, cancellationToken, budget.Token);
            if (customer is null)
            {
                return Array.Empty<SubscriptionDto>();
            }

            if (customer.Id is not int customerId)
            {
                throw new MaxioProviderException("The Maxio customer record did not include its identifier.", 502, false, false);
            }

            var subscriptions = await ExecuteMaxioAsync(
                "ListCustomerSubscriptions",
                false,
                cancellationToken,
                budget.Token,
                token => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: token));

            return subscriptions
                .Select(response => response?.Subscription)
                .Where(subscription => subscription?.Reference?.StartsWith(SubscriptionReferencePrefix, StringComparison.Ordinal) == true)
                .Select(subscription => MapSubscription(subscription!))
                .ToArray();
        }
        catch (MaxioProviderException ex)
        {
            LogProviderFailure(ex);
            throw ToPublicException(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            LogBudgetExpired("ListMySubscriptions", false);
            throw new SubscriptionBillingException("The subscription account did not respond in time.", 504, ex);
        }
    }

    public async Task ReconcilePendingAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        var customerClaims = await _dbContext.MaxioCustomerLinks
            .Where(link => link.MaxioCustomerId == null)
            .OrderBy(link => link.CreatedAtUtc)
            .Take(25)
            .ToListAsync(budget.Token);

        foreach (var link in customerClaims)
        {
            try
            {
                var customer = await FindCustomerAsync(link.Reference, cancellationToken, budget.Token);
                if (customer?.Id is int customerId)
                {
                    link.MaxioCustomerId = customerId;
                    link.Status = "Ready";
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
            }
            catch (MaxioProviderException ex)
            {
                LogProviderFailure(ex);
                if (budget.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        var subscriptionClaims = await _dbContext.MaxioSubscriptionClaims
            .Where(claim => claim.MaxioSubscriptionId == null)
            .OrderBy(claim => claim.CreatedAtUtc)
            .Take(25)
            .ToListAsync(budget.Token);

        foreach (var claim in subscriptionClaims)
        {
            try
            {
                var subscription = await FindSubscriptionAsync(claim.Reference, cancellationToken, budget.Token, allowNotFound: true);
                if (subscription?.Id is int subscriptionId)
                {
                    claim.MaxioSubscriptionId = subscriptionId;
                    claim.Status = "Ready";
                    await _dbContext.SaveChangesAsync(budget.Token);
                }
            }
            catch (MaxioProviderException ex)
            {
                LogProviderFailure(ex);
                if (budget.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task<(int? CustomerId, bool IsPending)> EnsureCustomerAsync(
        ApplicationUser user,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        var reference = BuildCustomerReference(user.Id);
        var link = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == user.Id, budgetToken);
        var ownsClaim = false;
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = user.Id,
                Reference = reference,
                Status = "Pending",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _dbContext.MaxioCustomerLinks.Add(link);
            try
            {
                await _dbContext.SaveChangesAsync(budgetToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(link).State = EntityState.Detached;
                var winner = await _dbContext.MaxioCustomerLinks
                    .SingleOrDefaultAsync(item => item.UserId == user.Id, budgetToken);
                if (winner is null)
                {
                    throw;
                }

                _logger.LogInformation(
                    "Customer claim already exists. CorrelationId={CorrelationId}",
                    CorrelationId);
                link = winner;
            }
        }

        if (link.MaxioCustomerId is int knownCustomerId)
        {
            return (knownCustomerId, false);
        }

        Customer? remoteCustomer;
        try
        {
            remoteCustomer = await FindCustomerAsync(link.Reference, cancellationToken, budgetToken);
        }
        catch (MaxioProviderException ex) when (!ownsClaim)
        {
            LogProviderFailure(ex);
            return (null, true);
        }
        catch (MaxioProviderException)
        {
            await RemoveCustomerClaimAsync(link);
            throw;
        }
        catch (OperationCanceledException) when (ownsClaim)
        {
            await RemoveCustomerClaimAsync(link);
            throw;
        }

        if (remoteCustomer is not null)
        {
            if (remoteCustomer.Id is not int id)
            {
                return (null, true);
            }

            link.MaxioCustomerId = id;
            link.Status = "Ready";
            await _dbContext.SaveChangesAsync(budgetToken);
            return (id, false);
        }

        if (!ownsClaim)
        {
            return (null, true);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            await RemoveCustomerClaimAsync(link);
            throw new SubscriptionBillingException("The account needs an email address before it can subscribe.", 400);
        }

        CustomerResponse created;
        try
        {
            created = await ExecuteMaxioAsync(
                "CreateCustomer",
                true,
                cancellationToken,
                budgetToken,
                token => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = "eShop",
                                LastName = "Customer",
                                Email = user.Email,
                                Reference = reference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    token));
        }
        catch (MaxioProviderException ex) when (ex.IsUnknownOutcome)
        {
            return await ReconcileCustomerCreateAsync(link, cancellationToken, budgetToken);
        }
        catch (MaxioProviderException)
        {
            await RemoveCustomerClaimAsync(link);
            throw;
        }

        var createdCustomer = created.Customer;
        if (createdCustomer?.Id is not int createdCustomerId)
        {
            return await ReconcileCustomerCreateAsync(link, cancellationToken, budgetToken);
        }

        link.MaxioCustomerId = createdCustomerId;
        link.Status = "Ready";
        await _dbContext.SaveChangesAsync(budgetToken);
        return (createdCustomerId, false);
    }

    private async Task<(int? CustomerId, bool IsPending)> ReconcileCustomerCreateAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        try
        {
            var remoteCustomer = await FindCustomerAsync(link.Reference, cancellationToken, budgetToken);
            if (remoteCustomer?.Id is int id)
            {
                link.MaxioCustomerId = id;
                link.Status = "Ready";
                await _dbContext.SaveChangesAsync(budgetToken);
                return (id, false);
            }
        }
        catch (MaxioProviderException ex)
        {
            LogProviderFailure(ex);
        }

        link.Status = "Pending";
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return (null, true);
    }

    private async Task<(Subscription? Subscription, bool IsPending)> EnsureSubscriptionAsync(
        string userId,
        int? customerId,
        Product plan,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        if (customerId is not int maxioCustomerId || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new MaxioProviderException("The customer or plan record is incomplete.", 502, false, false);
        }

        var reference = BuildSubscriptionReference(userId, plan.Handle);
        var claim = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(item => item.Reference == reference, budgetToken);
        var ownsClaim = false;
        if (claim is null)
        {
            claim = new MaxioSubscriptionClaim
            {
                Reference = reference,
                UserId = userId,
                PlanHandle = plan.Handle,
                Status = "Pending",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _dbContext.MaxioSubscriptionClaims.Add(claim);
            try
            {
                await _dbContext.SaveChangesAsync(budgetToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
                var winner = await _dbContext.MaxioSubscriptionClaims
                    .SingleOrDefaultAsync(item => item.Reference == reference, budgetToken);
                if (winner is null)
                {
                    throw;
                }

                _logger.LogInformation(
                    "Subscription claim already exists. CorrelationId={CorrelationId}",
                    CorrelationId);
                claim = winner;
            }
        }

        Subscription? existing;
        try
        {
            existing = await FindSubscriptionAsync(reference, cancellationToken, budgetToken, allowNotFound: true);
        }
        catch (MaxioProviderException)
        {
            if (ownsClaim)
            {
                await RemoveSubscriptionClaimAsync(claim);
            }
            throw;
        }
        catch (OperationCanceledException) when (ownsClaim)
        {
            await RemoveSubscriptionClaimAsync(claim);
            throw;
        }
        if (existing is not null)
        {
            if (existing.Id is not int existingId)
            {
                return (null, true);
            }

            claim.MaxioSubscriptionId = existingId;
            claim.Status = "Ready";
            await _dbContext.SaveChangesAsync(budgetToken);
            return (existing, false);
        }

        if (!ownsClaim)
        {
            if (claim.MaxioSubscriptionId is not null)
            {
                _dbContext.MaxioSubscriptionClaims.Remove(claim);
                await _dbContext.SaveChangesAsync(budgetToken);
                return await EnsureSubscriptionAsync(userId, customerId, plan, cancellationToken, budgetToken);
            }

            return (null, true);
        }

        SubscriptionResponse created;
        try
        {
            created = await ExecuteMaxioAsync(
                "CreateSubscription",
                true,
                cancellationToken,
                budgetToken,
                token => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = maxioCustomerId,
                                PaymentCollectionMethod = CollectionMethod.Invoice,
                                Reference = reference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    token));
        }
        catch (MaxioProviderException ex) when (ex.IsUnknownOutcome)
        {
            return await ReconcileSubscriptionCreateAsync(claim, cancellationToken, budgetToken);
        }
        catch (MaxioProviderException)
        {
            await RemoveSubscriptionClaimAsync(claim);
            throw;
        }

        var subscription = created.Subscription;
        if (subscription?.Id is not int subscriptionId)
        {
            return await ReconcileSubscriptionCreateAsync(claim, cancellationToken, budgetToken);
        }

        claim.MaxioSubscriptionId = subscriptionId;
        claim.Status = "Ready";
        await _dbContext.SaveChangesAsync(budgetToken);
        return (subscription, false);
    }

    private async Task<(Subscription? Subscription, bool IsPending)> ReconcileSubscriptionCreateAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        try
        {
            var subscription = await FindSubscriptionAsync(claim.Reference, cancellationToken, budgetToken, allowNotFound: true);
            if (subscription?.Id is int id)
            {
                claim.MaxioSubscriptionId = id;
                claim.Status = "Ready";
                await _dbContext.SaveChangesAsync(budgetToken);
                return (subscription, false);
            }
        }
        catch (MaxioProviderException ex)
        {
            LogProviderFailure(ex);
        }

        claim.Status = "Pending";
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return (null, true);
    }

    private async Task<Subscription?> FindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken,
        CancellationToken budgetToken,
        bool allowNotFound)
    {
        try
        {
            var response = await ExecuteMaxioAsync(
                "FindSubscription",
                false,
                cancellationToken,
                budgetToken,
                token => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token));
            return response.Subscription;
        }
        catch (MaxioProviderException ex) when (allowNotFound && ex.IsExpectedNotFound)
        {
            return null;
        }
    }

    private async Task<Customer?> FindCustomerAsync(
        string reference,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        try
        {
            var response = await ExecuteMaxioAsync(
                "ReadCustomerByReference",
                false,
                cancellationToken,
                budgetToken,
                token => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token));
            return response.Customer;
        }
        catch (MaxioProviderException ex) when (ex.StatusCode == 404 && !ex.IsMalformedResponse)
        {
            return null;
        }
    }

    private async Task<(string ProductFamilyId, string ProductFamilyHandle)> ResolveProductFamilyAsync(
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        var families = await ExecuteMaxioAsync(
            "ListProductFamilies",
            false,
            cancellationToken,
            budgetToken,
            token => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: token));

        var family = families
            .Select(item => item?.ProductFamily)
            .FirstOrDefault(item => string.Equals(item?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal));
        if (family is null)
        {
            throw new MaxioProviderException("The configured Maxio product family was not found.", 502, false, false);
        }

        var familyHandle = family.Handle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioProviderException("The configured Maxio product family had no handle.", 502, false, false);
        }

        return (family.Id?.ToString(CultureInfo.InvariantCulture) ?? $"handle:{familyHandle}", familyHandle);
    }

    private async Task<IReadOnlyList<ProductResponse>> ListProductPageAsync(
        string familyId,
        string familyHandle,
        int page,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        return await ExecuteMaxioAsync(
            "ListProductsForProductFamily",
            false,
            cancellationToken,
            budgetToken,
            token => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = page,
                    PerPage = ProductPageSize,
                    IncludeArchived = false
                },
                cancellationToken: token));
    }

    private async Task<Product?> FindPlanInCompleteCatalogAsync(
        string familyId,
        string familyHandle,
        string requestedHandle,
        CancellationToken cancellationToken,
        CancellationToken budgetToken)
    {
        for (var page = 1; page <= MaximumCatalogPages; page++)
        {
            var products = await ListProductPageAsync(familyId, familyHandle, page, cancellationToken, budgetToken);
            var product = products
                .Select(response => response?.Product)
                .FirstOrDefault(item => string.Equals(item?.Handle, requestedHandle, StringComparison.Ordinal));
            if (product is not null)
            {
                return product;
            }

            if (products.Count < ProductPageSize)
            {
                return null;
            }
        }

        throw new SubscriptionBillingException(
            "The available plan catalog is too large to validate safely. Try again after the catalog is narrowed.",
            503);
    }

    private async Task<T> ExecuteMaxioAsync<T>(
        string operation,
        bool isWrite,
        CancellationToken requestToken,
        CancellationToken budgetToken,
        Func<CancellationToken, Task<T>> call)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await call(budgetToken);
            _logger.LogInformation(
                "Maxio operation completed. Operation={Operation} StatusClass={StatusClass} DurationMs={DurationMs} CorrelationId={CorrelationId}",
                operation,
                "2xx",
                stopwatch.ElapsedMilliseconds,
                CorrelationId);
            return response;
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            var unknown = isWrite && status is >= 200 and < 300;
            throw new MaxioProviderException("Maxio returned a response that could not be processed.", status, true, unknown, ex, operation);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var status = (int)ex.StatusCode;
            var isExpectedNotFound = status == 404 && ex.Error.TryGetNoContent(out _);
            throw new MaxioProviderException(
                "Maxio rejected the request.",
                status,
                false,
                false,
                ex,
                operation,
                isExpectedNotFound);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var knownRefusal = status is >= 400 and < 500 || status is 408 or 425 or 429 or 503;
            throw new MaxioProviderException(
                "Maxio rejected the request.",
                status,
                false,
                isWrite && !knownRefusal,
                ex,
                operation);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioProviderException("Maxio did not respond before the attempt timed out.", 504, false, isWrite, ex, operation);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioProviderException("Maxio could not be reached.", null, false, isWrite, ex, operation);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioProviderException("Maxio authentication is not configured correctly.", 502, false, false, ex, operation);
        }
        catch (SdkException ex)
        {
            throw new MaxioProviderException("Maxio could not complete the request.", null, false, isWrite, ex, operation);
        }
        catch (OperationCanceledException ex) when (!requestToken.IsCancellationRequested && budgetToken.IsCancellationRequested)
        {
            throw new MaxioProviderException("The Maxio request budget expired.", 504, false, isWrite, ex, operation);
        }
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerLink link)
    {
        _dbContext.MaxioCustomerLinks.Remove(link);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RemoveSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _dbContext.MaxioSubscriptionClaims.Remove(claim);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        if (subscription.Id is not int id ||
            string.IsNullOrWhiteSpace(subscription.State?.Value) ||
            subscription.ProductPriceInCents is not long price)
        {
            throw new SubscriptionBillingException("Maxio returned an incomplete subscription record.", 502);
        }

        var productHandle = subscription.Product?.Handle ?? string.Empty;
        var productName = subscription.Product?.Name ?? productHandle;
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionBillingException("Maxio returned a subscription without its plan details.", 502);
        }

        return new SubscriptionDto(
            id,
            productHandle,
            productName,
            price,
            subscription.Currency,
            subscription.State.Value,
            subscription.NextAssessmentAt);
    }

    private static string BuildCustomerReference(string userId) =>
        BuildOpaqueReference(CustomerReferencePrefix, "customer", userId);

    private static string BuildSubscriptionReference(string userId, string planHandle) =>
        BuildOpaqueReference(SubscriptionReferencePrefix, "subscription", userId, planHandle);

    private static string BuildOpaqueReference(string prefix, params string[] parts)
    {
        var source = Encoding.UTF8.GetBytes(string.Join("\u001f", parts));
        var hash = SHA256.HashData(source);
        return prefix + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static CancellationTokenSource CreateBudget(CancellationToken requestToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }

    private string CorrelationId =>
        Activity.Current?.TraceId.ToString() ?? "unavailable";

    private void LogProviderFailure(MaxioProviderException exception)
    {
        _logger.LogWarning(
            "Maxio call failed. Operation={Operation} StatusCode={StatusCode} Category={Category} CorrelationId={CorrelationId}",
            exception.Operation,
            exception.StatusCode,
            exception.IsMalformedResponse ? "response_deserialization" : exception.IsUnknownOutcome ? "unknown_outcome" : "provider_error",
            CorrelationId);
    }

    private void LogBudgetExpired(string operation, bool isWrite)
    {
        _logger.LogWarning(
            "Maxio call budget expired. Operation={Operation} Outcome={Outcome} CorrelationId={CorrelationId}",
            operation,
            isWrite ? "unknown" : "timed_out",
            CorrelationId);
    }

    private static SubscriptionBillingException ToPublicException(MaxioProviderException exception)
    {
        var status = exception.StatusCode switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => exception.StatusCode.Value,
            504 => 504,
            _ => 502
        };

        var message = status switch
        {
            503 => "Subscription billing is temporarily unavailable.",
            504 => "Subscription billing timed out.",
            502 => "Subscription billing is unavailable.",
            _ => "The subscription request was rejected."
        };
        return new SubscriptionBillingException(message, status, exception);
    }

    private sealed class MaxioProviderException : Exception
    {
        public MaxioProviderException(
            string message,
            int? statusCode,
            bool isMalformedResponse,
            bool isUnknownOutcome,
            Exception? innerException = null,
            string operation = "Maxio",
            bool isExpectedNotFound = false)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            IsMalformedResponse = isMalformedResponse;
            IsUnknownOutcome = isUnknownOutcome;
            Operation = operation;
            IsExpectedNotFound = isExpectedNotFound;
        }

        public int? StatusCode { get; }
        public bool IsMalformedResponse { get; }
        public bool IsUnknownOutcome { get; }
        public bool IsExpectedNotFound { get; }
        public string Operation { get; }
    }
}
