using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProviderAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(5);
    private const int ProductPageSize = 200;
    private const int ProductPageCap = 100;

    private readonly MaxioAdvancedBilling.MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingOptions _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBilling.MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _userManager = userManager;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var requestCts = CreateRequestToken(cancellationToken);
        var (products, truncated) = await GetProductsAsync(requestCts.Token);
        var plans = products
            .Where(product => product.ArchivedAt is null
                && !string.IsNullOrWhiteSpace(product.Handle)
                && !string.IsNullOrWhiteSpace(product.Name)
                && product.PriceInCents.HasValue
                && product.Interval is > 0
                && product.IntervalUnit is not null)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name!,
                product.PriceInCents!.Value,
                product.Interval!.Value,
                product.IntervalUnit!.Value,
                product.RequireCreditCard ?? true))
            .ToArray();

        return new SubscriptionPlansResponse(plans, truncated);
    }

    public async Task<CreateSubscriptionResponse> SubscribeAsync(
        ClaimsPrincipal principal,
        string productHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionBillingException(400, "A plan is required", "ProductHandle is required.");
        }

        using var requestCts = CreateRequestToken(cancellationToken);
        var token = requestCts.Token;
        var user = await FindAuthenticatedUserAsync(principal);
        var products = await GetProductsAsync(token);
        var product = products.Products.SingleOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal));

        if (product is null || product.ArchivedAt is not null || product.Id is null)
        {
            throw new SubscriptionBillingException(404, "Plan not found", "The selected plan is not available.");
        }

        if (product.RequireCreditCard != false)
        {
            throw new SubscriptionBillingException(
                422,
                "Payment method required",
                "This subscription flow supports plans that do not require payment method collection.");
        }

        var firstBillingAt = GetFirstBillingAt(product);
        var customerId = await EnsureCustomerAsync(user, token);
        var (subscription, created) = await CreateOrGetSubscriptionAsync(user, product, customerId, firstBillingAt, token);
        return new CreateSubscriptionResponse(created, ToSubscriptionDto(subscription, product.Handle));
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        using var requestCts = CreateRequestToken(cancellationToken);
        var token = requestCts.Token;
        var user = await FindAuthenticatedUserAsync(principal);
        var customer = await ResolveCustomerForReadAsync(user, token);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest
                {
                    CustomerId = customer.Id!.Value
                },
                ReadRequestOptions(),
                token);

            return response
                .Where(item => item.Subscription is not null)
                .Select(item => ToSubscriptionDto(item.Subscription!, null))
                .ToArray();
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions failed for eShop user {UserId}.", user.Id);
            throw ProviderUnavailable("Subscription lookup is temporarily unavailable.");
        }
    }

    private async Task<(IReadOnlyList<MaxioAdvancedBilling.Models.Product> Products, bool Truncated)> GetProductsAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioAdvancedBilling.Models.Product>();
        var truncated = false;

        for (var page = 1; page <= ProductPageCap; page++)
        {
            IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = ProductPageSize,
                        IncludeArchived = false
                    },
                    ReadRequestOptions(),
                    cancellationToken);
            }
            catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> ex)
            {
                if (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetString(out _))
                {
                    _logger.LogError("Configured Maxio product family was not found (HTTP {StatusCode}).", (int)ex.StatusCode);
                    throw ProviderUnavailable("The configured subscription catalog is unavailable.");
                }

                _logger.LogError(ex, "Maxio ListProductsForProductFamily failed with HTTP {StatusCode}.", (int)ex.StatusCode);
                throw ProviderUnavailable("The subscription catalog is temporarily unavailable.");
            }
            catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
            {
                _logger.LogError(ex, "Maxio ListProductsForProductFamily failed.");
                throw ProviderUnavailable("The subscription catalog is temporarily unavailable.");
            }

            products.AddRange(response.Select(item => item.Product));
            if (response.Count < ProductPageSize)
            {
                break;
            }

            if (page == ProductPageCap)
            {
                truncated = true;
            }
        }

        return (products, truncated);
    }

    private async Task<ApplicationUser> FindAuthenticatedUserAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(401, "Authentication required", "A valid PublicApi bearer token is required.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new SubscriptionBillingException(401, "Authentication required", "The authenticated eShop user no longer exists.");
        }

        return user;
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var (link, owner) = await GetOrClaimCustomerLinkAsync(user.Id, reference, cancellationToken);

        MaxioAdvancedBilling.Models.Customer? current;
        try
        {
            current = await FindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            if (owner)
            {
                await RemoveCustomerClaimAsync(link);
            }

            throw;
        }

        if (current?.Id is int currentId)
        {
            await MarkCustomerCreatedAsync(link, currentId, cancellationToken);
            return currentId;
        }

        if (!owner)
        {
            throw link.State == MaxioClaimStates.Unknown
                ? ReconciliationPending("Customer creation is still being reconciled.")
                : RequestInProgress("Customer creation is already in progress.");
        }

        if (link.State != MaxioClaimStates.Pending)
        {
            throw ReconciliationPending("The existing Maxio customer link could not be confirmed.");
        }

        return await CreateCustomerAsync(user, link, cancellationToken);
    }

    private async Task<(MaxioCustomerLink Link, bool Owner)> GetOrClaimCustomerLinkAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            return await TryAcquireCustomerClaimAsync(existing, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerLink
        {
            UserId = userId,
            Reference = reference,
            State = MaxioClaimStates.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        _dbContext.MaxioCustomerLinks.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return (winner, false);
        }
    }

    private async Task<(MaxioCustomerLink Link, bool Owner)> TryAcquireCustomerClaimAsync(
        MaxioCustomerLink existing,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (existing.State != MaxioClaimStates.Pending || existing.UpdatedAt > now - ClaimLeaseDuration)
        {
            return (existing, false);
        }

        existing.UpdatedAt = now;
        existing.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (existing, true);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(
                link => link.UserId == existing.UserId,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return (winner, false);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                ReadRequestOptions(),
                cancellationToken);
            return response.Customer;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex)
            when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference failed.");
            throw ProviderUnavailable("Customer details are temporarily unavailable.");
        }
    }

    private async Task<int> CreateCustomerAsync(
        ApplicationUser user,
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            await RemoveCustomerClaimAsync(link);
            throw new SubscriptionBillingException(422, "Customer email required", "The eShop account has no email address for billing.");
        }

        var accountName = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(accountName) ? "eShop" : accountName;
        var request = new MaxioAdvancedBilling.Models.CreateCustomerRequest
        {
            Customer = new MaxioAdvancedBilling.Models.CreateCustomer
            {
                FirstName = firstName,
                LastName = "Customer",
                Email = email,
                Reference = link.Reference
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest { Body = request },
                WriteRequestOptions(),
                cancellationToken);

            if (response.Customer.Id is int customerId)
            {
                await MarkCustomerCreatedAsync(link, customerId, cancellationToken);
                return customerId;
            }

            return await ReconcileCustomerAsync(link);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
            when (ex.Error.TryGetCustomerErrorResponseModel(out _)
                && !IsAmbiguousStatus(ex.StatusCode))
        {
            await RemoveCustomerClaimAsync(link);
            _logger.LogWarning("Maxio rejected customer creation with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new SubscriptionBillingException(422, "Customer could not be created", "Maxio rejected the billing customer details.");
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
            when (IsAmbiguousStatus(ex.StatusCode))
        {
            return await ReconcileCustomerAsync(link);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer returned an unknown outcome.");
            return await ReconcileCustomerAsync(link);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable response.");
            return await ReconcileCustomerAsync(link);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerUnknownAsync(link);
            var resolved = await TryReconcileCustomerAsync(link);
            if (resolved is int customerId)
            {
                return customerId;
            }

            throw;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            await RemoveCustomerClaimAsync(link);
            _logger.LogError(ex, "Maxio CreateCustomer failed before a customer could be confirmed.");
            throw ProviderUnavailable("The billing customer could not be created.");
        }
    }

    private async Task<int> ReconcileCustomerAsync(MaxioCustomerLink link)
    {
        await MarkCustomerUnknownAsync(link);
        var customerId = await TryReconcileCustomerAsync(link);
        if (customerId is int id)
        {
            return id;
        }

        throw ReconciliationPending("Customer creation is being reconciled. Retry the same subscription request shortly.");
    }

    private async Task<int?> TryReconcileCustomerAsync(MaxioCustomerLink link)
    {
        using var reconciliationCts = new CancellationTokenSource(ProviderAttemptTimeout);
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = link.Reference },
                SingleAttemptReadOptions(),
                reconciliationCts.Token);
            if (response.Customer.Id is int customerId)
            {
                await MarkCustomerCreatedAsync(link, customerId, CancellationToken.None);
                return customerId;
            }
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex)
            when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio customer reconciliation could not complete.");
        }

        await MarkCustomerUnknownAsync(link);
        return null;
    }

    private async Task MarkCustomerCreatedAsync(MaxioCustomerLink link, int customerId, CancellationToken cancellationToken)
    {
        link.CustomerId = customerId;
        link.State = MaxioClaimStates.Created;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(
                item => item.UserId == link.UserId,
                CancellationToken.None);
            if (winner?.State != MaxioClaimStates.Created || winner.CustomerId != customerId)
            {
                throw;
            }
        }
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerLink link)
    {
        link.CustomerId = null;
        link.State = MaxioClaimStates.Unknown;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(
                item => item.UserId == link.UserId,
                CancellationToken.None);
            if (winner?.State is not (MaxioClaimStates.Unknown or MaxioClaimStates.Created))
            {
                throw;
            }
        }
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerLink link)
    {
        _dbContext.MaxioCustomerLinks.Remove(link);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<(MaxioAdvancedBilling.Models.Subscription Subscription, bool Created)> CreateOrGetSubscriptionAsync(
        ApplicationUser user,
        MaxioAdvancedBilling.Models.Product product,
        int customerId,
        DateTimeOffset firstBillingAt,
        CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(user.Id, product.Handle!);
        var (claim, owner) = await GetOrClaimSubscriptionAsync(user.Id, product.Handle!, reference, cancellationToken);

        MaxioAdvancedBilling.Models.Subscription? current;
        try
        {
            current = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            if (owner)
            {
                await RemoveSubscriptionClaimAsync(claim);
            }

            throw;
        }

        if (current is not null)
        {
            if (current.Id is int currentId)
            {
                await MarkSubscriptionCreatedAsync(claim, currentId, cancellationToken);
            }

            return (current, false);
        }

        if (!owner)
        {
            throw claim.State == MaxioClaimStates.Unknown
                ? ReconciliationPending("Subscription creation is still being reconciled.")
                : RequestInProgress("A subscription request for this plan is already in progress.");
        }

        if (claim.State != MaxioClaimStates.Pending)
        {
            throw ReconciliationPending("The existing subscription claim could not be confirmed.");
        }

        var request = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
        {
            Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
            {
                ProductId = product.Id,
                CustomerId = customerId,
                Reference = reference,
                NextBillingAt = firstBillingAt
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest { Body = request },
                WriteRequestOptions(),
                cancellationToken);

            if (response.Subscription?.Id is int subscriptionId && response.Subscription.State is not null)
            {
                await MarkSubscriptionCreatedAsync(claim, subscriptionId, cancellationToken);
                return (response.Subscription, true);
            }

            var reconciled = await ReconcileSubscriptionAsync(claim);
            return (reconciled, true);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            when (ex.Error.TryGetErrorListResponseModel(out _)
                && !IsAmbiguousStatus(ex.StatusCode))
        {
            await RemoveSubscriptionClaimAsync(claim);
            var summary = ex.Error.TryGetErrorListResponseModel(out var errorList)
                ? SummarizeValidationErrors(errorList.Errors)
                : (Count: 0, Categories: "unknown");
            _logger.LogWarning(
                "Maxio rejected subscription creation with HTTP {StatusCode}; {ErrorCount} validation messages in categories {ErrorCategories}.",
                (int)ex.StatusCode,
                summary.Count,
                summary.Categories);
            throw new SubscriptionBillingException(422, "Subscription could not be created", "Maxio rejected the selected subscription plan.");
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            when (IsAmbiguousStatus(ex.StatusCode))
        {
            return (await ReconcileSubscriptionAsync(claim), true);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription returned an unknown outcome.");
            return (await ReconcileSubscriptionAsync(claim), true);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable response.");
            return (await ReconcileSubscriptionAsync(claim), true);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionUnknownAsync(claim);
            var resolved = await TryReconcileSubscriptionAsync(claim);
            if (resolved is not null)
            {
                return (resolved, true);
            }

            throw;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            await RemoveSubscriptionClaimAsync(claim);
            _logger.LogError(ex, "Maxio CreateSubscription failed before a subscription could be confirmed.");
            throw ProviderUnavailable("The subscription could not be created.");
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Owner)> GetOrClaimSubscriptionAsync(
        string userId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            claim => claim.Reference == reference,
            cancellationToken);
        if (existing is not null)
        {
            return await TryAcquireSubscriptionClaimAsync(existing, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = productHandle,
            Reference = reference,
            State = MaxioClaimStates.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        _dbContext.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.Reference == reference,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return (winner, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Owner)> TryAcquireSubscriptionClaimAsync(
        MaxioSubscriptionClaim existing,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (existing.State != MaxioClaimStates.Pending || existing.UpdatedAt > now - ClaimLeaseDuration)
        {
            return (existing, false);
        }

        existing.UpdatedAt = now;
        existing.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (existing, true);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                claim => claim.Reference == existing.Reference,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return (winner, false);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                ReadRequestOptions(),
                cancellationToken);
            return response.Subscription;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            _logger.LogError(ex, "Maxio FindSubscription failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw ProviderUnavailable("Subscription details are temporarily unavailable.");
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription failed.");
            throw ProviderUnavailable("Subscription details are temporarily unavailable.");
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReconcileSubscriptionAsync(MaxioSubscriptionClaim claim)
    {
        await MarkSubscriptionUnknownAsync(claim);
        var subscription = await TryReconcileSubscriptionAsync(claim);
        if (subscription is not null)
        {
            return subscription;
        }

        throw ReconciliationPending("Subscription creation is being reconciled. Retry the same plan request shortly.");
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> TryReconcileSubscriptionAsync(MaxioSubscriptionClaim claim)
    {
        using var reconciliationCts = new CancellationTokenSource(ProviderAttemptTimeout);
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = claim.Reference },
                SingleAttemptReadOptions(),
                reconciliationCts.Token);
            if (response.Subscription?.Id is int subscriptionId)
            {
                await MarkSubscriptionCreatedAsync(claim, subscriptionId, CancellationToken.None);
                return response.Subscription;
            }
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            _logger.LogWarning(ex, "Maxio subscription reconciliation returned HTTP {StatusCode}.", (int)ex.StatusCode);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription reconciliation could not complete.");
        }

        await MarkSubscriptionUnknownAsync(claim);
        return null;
    }

    private async Task MarkSubscriptionCreatedAsync(
        MaxioSubscriptionClaim claim,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        claim.SubscriptionId = subscriptionId;
        claim.State = MaxioClaimStates.Created;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        claim.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.Reference == claim.Reference,
                CancellationToken.None);
            if (winner?.State != MaxioClaimStates.Created || winner.SubscriptionId != subscriptionId)
            {
                throw;
            }
        }
    }

    private async Task MarkSubscriptionUnknownAsync(MaxioSubscriptionClaim claim)
    {
        claim.SubscriptionId = null;
        claim.State = MaxioClaimStates.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        claim.Revision++;
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            var winner = await _dbContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.Reference == claim.Reference,
                CancellationToken.None);
            if (winner?.State is not (MaxioClaimStates.Unknown or MaxioClaimStates.Created))
            {
                throw;
            }
        }
    }

    private async Task RemoveSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _dbContext.MaxioSubscriptionClaims.Remove(claim);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> ResolveCustomerForReadAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var link = await _dbContext.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
        var customer = await FindCustomerByReferenceAsync(reference, cancellationToken);

        if (customer?.Id is int customerId)
        {
            if (link is null)
            {
                var now = DateTimeOffset.UtcNow;
                link = new MaxioCustomerLink
                {
                    UserId = user.Id,
                    Reference = reference,
                    CustomerId = customerId,
                    State = MaxioClaimStates.Created,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _dbContext.MaxioCustomerLinks.Add(link);
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    _dbContext.ChangeTracker.Clear();
                }
            }
            else
            {
                await MarkCustomerCreatedAsync(link, customerId, cancellationToken);
            }

            return customer;
        }

        if (link is null)
        {
            return null;
        }

        throw link.State == MaxioClaimStates.Unknown
            ? ReconciliationPending("The billing customer is still being reconciled.")
            : ProviderUnavailable("The linked billing customer could not be found.");
    }

    private static SubscriptionDto ToSubscriptionDto(
        MaxioAdvancedBilling.Models.Subscription subscription,
        string? fallbackHandle)
    {
        return new SubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle ?? fallbackHandle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value,
            subscription.NextAssessmentAt);
    }

    private static CancellationTokenSource CreateRequestToken(CancellationToken cancellationToken)
    {
        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(RequestBudget);
        return requestCts;
    }

    private static MaxioAdvancedBilling.Core.RequestOptions ReadRequestOptions() => new()
    {
        Timeout = ProviderAttemptTimeout,
        MaxRetries = 3
    };

    private static MaxioAdvancedBilling.Core.RequestOptions SingleAttemptReadOptions() => new()
    {
        Timeout = ProviderAttemptTimeout,
        MaxRetries = 0
    };

    private static MaxioAdvancedBilling.Core.RequestOptions WriteRequestOptions() => new()
    {
        Timeout = ProviderAttemptTimeout,
        MaxRetries = 0
    };

    private static bool IsAmbiguousStatus(HttpStatusCode statusCode)
    {
        return (int)statusCode >= 500;
    }

    private static (int Count, string Categories) SummarizeValidationErrors(IReadOnlyList<string> errors)
    {
        var categories = new List<string>();
        if (errors.Any(error => error.Contains("product", StringComparison.OrdinalIgnoreCase)
            || error.Contains("plan", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("catalog");
        }

        if (errors.Any(error => error.Contains("customer", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("customer");
        }

        if (errors.Any(error => error.Contains("payment", StringComparison.OrdinalIgnoreCase)
            || error.Contains("card", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("payment");
        }

        if (errors.Any(error => error.Contains("payment method", StringComparison.OrdinalIgnoreCase)
            || error.Contains("payment_method", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("payment-method");
        }

        if (errors.Any(error => error.Contains("credit card", StringComparison.OrdinalIgnoreCase)
            || error.Contains("credit_card", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("credit-card");
        }

        if (errors.Any(error => error.Contains("collection method", StringComparison.OrdinalIgnoreCase)
            || error.Contains("collection_method", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("collection-method");
        }

        if (errors.Any(error => error.Contains("required", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("required");
        }

        if (errors.Any(error => error.Contains("reference", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("reference");
        }

        if (errors.Any(error => error.Contains("subscription", StringComparison.OrdinalIgnoreCase)))
        {
            categories.Add("subscription");
        }

        if (categories.Count == 0)
        {
            categories.Add("other");
        }

        return (errors.Count, string.Join(",", categories));
    }

    private static DateTimeOffset GetFirstBillingAt(MaxioAdvancedBilling.Models.Product product)
    {
        if (product.Interval is not int interval || interval <= 0 || product.IntervalUnit is null)
        {
            throw new SubscriptionBillingException(422, "Plan interval unavailable", "The selected plan does not have a supported billing interval.");
        }

        var now = DateTimeOffset.UtcNow;
        return product.IntervalUnit.Value.ToLowerInvariant() switch
        {
            "day" => now.AddDays(interval),
            "month" => now.AddMonths(interval),
            _ => throw new SubscriptionBillingException(422, "Plan interval unsupported", "The selected plan uses a billing interval that this flow does not support.")
        };
    }

    private static string CustomerReference(string userId) => "eshop-user:" + StableReference(userId);

    private static string SubscriptionReference(string userId, string productHandle) =>
        "eshop-subscription:" + StableReference(userId + "\0" + productHandle);

    private static string StableReference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static SubscriptionBillingException RequestInProgress(string detail) =>
        new(409, "Subscription request in progress", detail);

    private static SubscriptionBillingException ReconciliationPending(string detail) =>
        new(503, "Billing request is being reconciled", detail);

    private static SubscriptionBillingException ProviderUnavailable(string detail) =>
        new(502, "Billing service unavailable", detail);
}
