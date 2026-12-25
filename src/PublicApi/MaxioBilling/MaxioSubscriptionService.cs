using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.MaxioBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed class MaxioSubscriptionService
{
    private const int ProductsPerPage = 200;
    private const int MaximumProductPages = 10;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(45);
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingSettings _settings;
    private readonly CatalogContext _catalogContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioBillingSettings> settings,
        CatalogContext catalogContext,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _catalogContext = catalogContext;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(
        string correlationId,
        CancellationToken requestAborted)
    {
        using var budget = CreateRequestBudget(requestAborted);
        var catalog = await GetPlanCatalogAsync(correlationId, budget.Token);
        return new SubscriptionPlansResponse(catalog.Plans, catalog.Truncated);
    }

    public async Task<SubscriptionCommandResult> SubscribeAsync(
        ClaimsPrincipal principal,
        SubscribeRequest request,
        string? idempotencyKey,
        string correlationId,
        CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            throw new MaxioBillingException(400, "A plan is required", "Provide a product handle from the available plans.");
        }

        var productHandle = request.ProductHandle.Trim();
        if (!IsValidIdempotencyKey(idempotencyKey))
        {
            throw new MaxioBillingException(400, "An idempotency key is required",
                "Send an Idempotency-Key header and reuse it for retries of this subscription request.");
        }

        var user = await GetCurrentUserAsync(principal);
        using var budget = CreateRequestBudget(requestAborted);
        var catalog = await GetPlanCatalogAsync(correlationId, budget.Token);
        var plan = catalog.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            if (catalog.Truncated)
            {
                throw new MaxioBillingException(503, "Plans could not be validated",
                    "The billing catalog exceeds the listing limit. Try again after the catalog is reviewed.");
            }

            throw new MaxioBillingException(400, "Unknown subscription plan",
                "Choose a plan returned by GET /api/subscription-plans.");
        }

        var keyHash = HashReference(user.Id + "\0" + idempotencyKey);
        var subscriptionReference = "eshop-subscription-" + HashReference(user.Id + "\0" + keyHash);
        var claimResult = await TryClaimSubscriptionAsync(
            user.Id, keyHash, productHandle, subscriptionReference, budget.Token);

        if (!claimResult.Created)
        {
            if (!string.Equals(claimResult.Claim.ProductHandle, productHandle, StringComparison.Ordinal))
            {
                throw new MaxioBillingException(409, "Idempotency key already used",
                    "Use a new Idempotency-Key for a different plan.");
            }

            var existingSubscription = await TryFindSubscriptionAsync(
                claimResult.Claim.Reference, correlationId, budget.Token, tolerateLookupFailure: true);
            if (existingSubscription?.Id is int existingId)
            {
                await ConfirmSubscriptionClaimAsync(claimResult.Claim, existingId);
                return new SubscriptionCommandResult(
                    false,
                    false,
                    MapSubscription(existingSubscription, claimResult.Claim.ProductHandle, plan));
            }

            await MarkSubscriptionUnknownAsync(claimResult.Claim);
            return new SubscriptionCommandResult(false, true, null);
        }

        CustomerResolution customer;
        try
        {
            customer = await EnsureCustomerAsync(user, correlationId, budget.Token);
        }
        catch
        {
            await RemoveSubscriptionClaimAsync(claimResult.Claim);
            throw;
        }

        if (!customer.Ready || customer.CustomerId is null)
        {
            await RemoveSubscriptionClaimAsync(claimResult.Claim);
            return new SubscriptionCommandResult(false, true, null);
        }

        var requestBody = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customer.CustomerId,
                PaymentCollectionMethod = CollectionMethod.Invoice,
                Reference = claimResult.Claim.Reference
            }
        };

        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest { Body = requestBody },
                new RequestOptions { MaxRetries = 0 },
                budget.Token);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionUnknownAsync(claimResult.Claim);
            throw;
        }
        catch (SdkException exception)
        {
            return await RecoverSubscriptionWriteAsync(
                claimResult.Claim, exception, plan, correlationId, budget.Token);
        }

        var subscription = response?.Subscription;
        if (subscription?.Id is not int subscriptionId)
        {
            await MarkSubscriptionUnknownAsync(claimResult.Claim);
            var recovered = await TryFindSubscriptionAsync(
                claimResult.Claim.Reference, correlationId, budget.Token, tolerateLookupFailure: true);
            if (recovered?.Id is int recoveredId)
            {
                await ConfirmSubscriptionClaimAsync(claimResult.Claim, recoveredId);
                return new SubscriptionCommandResult(true, false,
                    MapSubscription(recovered, plan.Handle, plan));
            }

            return new SubscriptionCommandResult(false, true, null);
        }

        await ConfirmSubscriptionClaimAsync(claimResult.Claim, subscriptionId);
        return new SubscriptionCommandResult(true, false,
            MapSubscription(subscription, plan.Handle, plan));
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        string correlationId,
        CancellationToken requestAborted)
    {
        var user = await GetCurrentUserAsync(principal);
        using var budget = CreateRequestBudget(requestAborted);
        var customerClaim = await _catalogContext.MaxioCustomerClaims
            .SingleOrDefaultAsync(claim => claim.UserId == user.Id, budget.Token);

        int? customerId = customerClaim?.State == MaxioBillingClaimState.Confirmed
            ? customerClaim.MaxioCustomerId
            : null;

        if (customerId is null)
        {
            var reference = CustomerReference(user.Id);
            customerId = await TryFindCustomerIdByReferenceAsync(reference, correlationId, budget.Token);
            if (customerId is int foundCustomerId)
            {
                customerClaim = customerClaim ?? new MaxioCustomerClaim
                {
                    UserId = user.Id,
                    Reference = reference,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                customerClaim.MaxioCustomerId = foundCustomerId;
                customerClaim.State = MaxioBillingClaimState.Confirmed;
                customerClaim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await SaveBestEffortAsync(customerClaim, correlationId, "customer mapping");
            }
        }

        IReadOnlyList<SubscriptionResponse> providerSubscriptions = Array.Empty<SubscriptionResponse>();
        if (customerId is int maxioCustomerId)
        {
            providerSubscriptions = await ReadProviderAsync(
                () => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = maxioCustomerId },
                    cancellationToken: budget.Token),
                "list customer subscriptions",
                correlationId);
        }

        var claims = await _catalogContext.MaxioSubscriptionClaims
            .Where(claim => claim.UserId == user.Id)
            .ToListAsync(budget.Token);
        var claimsBySubscriptionId = claims
            .Where(claim => claim.MaxioSubscriptionId.HasValue)
            .GroupBy(claim => claim.MaxioSubscriptionId!.Value)
            .ToDictionary(group => group.Key, group => group.First());

        var subscriptions = new List<SubscriptionDto>();
        foreach (var item in providerSubscriptions)
        {
            var providerSubscription = item?.Subscription;
            if (providerSubscription?.Id is not int id)
            {
                continue;
            }

            claimsBySubscriptionId.TryGetValue(id, out var localClaim);
            subscriptions.Add(MapSubscription(providerSubscription, localClaim?.ProductHandle, null));
        }

        var pendingSubscriptions = claims
            .Where(claim => claim.State != MaxioBillingClaimState.Confirmed)
            .OrderBy(claim => claim.UpdatedAtUtc)
            .Select(claim => new PendingSubscriptionDto(claim.ProductHandle, claim.State))
            .ToArray();

        return new MySubscriptionsResponse(subscriptions, pendingSubscriptions);
    }

    public async Task ReconcilePendingClaimsAsync(CancellationToken stoppingToken)
    {
        var staleBefore = DateTimeOffset.UtcNow.AddMinutes(-1);
        var customerClaims = await _catalogContext.MaxioCustomerClaims
            .Where(claim => claim.State != MaxioBillingClaimState.Confirmed && claim.UpdatedAtUtc <= staleBefore)
            .OrderBy(claim => claim.UpdatedAtUtc)
            .Take(25)
            .ToListAsync(stoppingToken);

        foreach (var claim in customerClaims)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            callBudget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var customerId = await TryFindCustomerIdByReferenceAsync(
                    claim.Reference, "background-reconciliation", callBudget.Token);
                if (customerId is int id)
                {
                    claim.MaxioCustomerId = id;
                    claim.State = MaxioBillingClaimState.Confirmed;
                }
                else
                {
                    claim.State = MaxioBillingClaimState.Unknown;
                }
            }
            catch (MaxioBillingException)
            {
                claim.State = MaxioBillingClaimState.Unknown;
            }

            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _catalogContext.SaveChangesAsync(stoppingToken);
        }

        var subscriptionClaims = await _catalogContext.MaxioSubscriptionClaims
            .Where(claim => claim.State != MaxioBillingClaimState.Confirmed && claim.UpdatedAtUtc <= staleBefore)
            .OrderBy(claim => claim.UpdatedAtUtc)
            .Take(25)
            .ToListAsync(stoppingToken);

        foreach (var claim in subscriptionClaims)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            callBudget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var subscription = await TryFindSubscriptionAsync(
                    claim.Reference, "background-reconciliation", callBudget.Token, tolerateLookupFailure: false);
                if (subscription?.Id is int id)
                {
                    claim.MaxioSubscriptionId = id;
                    claim.State = MaxioBillingClaimState.Confirmed;
                }
                else
                {
                    claim.State = MaxioBillingClaimState.Unknown;
                }
            }
            catch (MaxioBillingException)
            {
                claim.State = MaxioBillingClaimState.Unknown;
            }

            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _catalogContext.SaveChangesAsync(stoppingToken);
        }
    }

    private async Task<ProductCatalog> GetPlanCatalogAsync(string correlationId, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var productFamilyId = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; page <= MaximumProductPages; page++)
        {
            var products = await ReadProviderAsync(
                () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken),
                "list subscription plans",
                correlationId);

            AddPlans(plans, products);
            if (products.Count < ProductsPerPage)
            {
                return new ProductCatalog(plans, false);
            }
        }

        var probe = await ReadProviderAsync(
            () => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = productFamilyId,
                    Page = MaximumProductPages + 1,
                    PerPage = ProductsPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken),
            "check subscription plan listing limit",
            correlationId);

        return new ProductCatalog(plans, probe.Count > 0);
    }

    private static void AddPlans(List<SubscriptionPlanDto> plans, IReadOnlyList<ProductResponse> products)
    {
        foreach (var response in products)
        {
            var product = response?.Product;
            if (product?.Handle is not string handle ||
                string.IsNullOrWhiteSpace(product.Name) ||
                product.PriceInCents is not long priceInCents || priceInCents < 0 ||
                product.Interval is not int interval || interval <= 0 ||
                product.IntervalUnit is null)
            {
                continue;
            }

            plans.Add(new SubscriptionPlanDto(
                handle,
                product.Name,
                priceInCents,
                priceInCents / 100m,
                interval,
                product.IntervalUnit.Value));
        }
    }

    private async Task<CustomerResolution> EnsureCustomerAsync(
        ApplicationUser user,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new MaxioBillingException(422, "Customer email is required",
                "The eShop account needs an email address before it can subscribe.");
        }

        var reference = CustomerReference(user.Id);
        var claimResult = await TryClaimCustomerAsync(user.Id, reference, cancellationToken);
        var claim = claimResult.Claim;

        if (!claimResult.Created && claim.State == MaxioBillingClaimState.Confirmed && claim.MaxioCustomerId is int savedId)
        {
            return new CustomerResolution(true, savedId);
        }

        if (!claimResult.Created)
        {
            var existingCustomerId = await TryFindCustomerIdByReferenceAsync(
                claim.Reference, correlationId, cancellationToken, tolerateLookupFailure: true);
            if (existingCustomerId is int recoveredId)
            {
                await ConfirmCustomerClaimAsync(claim, recoveredId);
                return new CustomerResolution(true, recoveredId);
            }

            await MarkCustomerUnknownAsync(claim);
            return new CustomerResolution(false, null);
        }

        int? customerId;
        try
        {
            customerId = await TryFindCustomerIdByReferenceAsync(claim.Reference, correlationId, cancellationToken);
        }
        catch
        {
            await RemoveCustomerClaimAsync(claim);
            throw;
        }

        if (customerId is int existingId)
        {
            await ConfirmCustomerClaimAsync(claim, existingId);
            return new CustomerResolution(true, existingId);
        }

        var firstName = GetFirstName(email, user.UserName);
        var requestBody = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = firstName,
                LastName = "Customer",
                Email = email,
                Reference = claim.Reference
            }
        };

        CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest { Body = requestBody },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerUnknownAsync(claim);
            throw;
        }
        catch (AuthSchemeException exception)
        {
            await RemoveCustomerClaimAsync(claim);
            throw ToBillingException(exception, "create customer", correlationId);
        }
        catch (SdkException exception)
        {
            return await RecoverCustomerWriteAsync(claim, exception, correlationId, cancellationToken);
        }

        if (response?.Customer?.Id is int createdCustomerId)
        {
            await ConfirmCustomerClaimAsync(claim, createdCustomerId);
            return new CustomerResolution(true, createdCustomerId);
        }

        await MarkCustomerUnknownAsync(claim);
        var recoveredCustomerId = await TryFindCustomerIdByReferenceAsync(
            claim.Reference, correlationId, cancellationToken, tolerateLookupFailure: true);
        if (recoveredCustomerId is int recovered)
        {
            await ConfirmCustomerClaimAsync(claim, recovered);
            return new CustomerResolution(true, recovered);
        }

        return new CustomerResolution(false, null);
    }

    private async Task<SubscriptionCommandResult> RecoverSubscriptionWriteAsync(
        MaxioSubscriptionClaim claim,
        SdkException exception,
        SubscriptionPlanDto plan,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (exception is AuthSchemeException)
        {
            await RemoveSubscriptionClaimAsync(claim);
            throw ToBillingException(exception, "create subscription", correlationId);
        }

        await MarkSubscriptionUnknownAsync(claim);
        var subscription = await TryFindSubscriptionAsync(
            claim.Reference, correlationId, cancellationToken, tolerateLookupFailure: true);

        if (subscription?.Id is int recoveredId)
        {
            await ConfirmSubscriptionClaimAsync(claim, recoveredId);
            return new SubscriptionCommandResult(false, false,
                MapSubscription(subscription, plan.Handle, plan));
        }

        if (IsDefiniteProviderRejection(exception))
        {
            await RemoveSubscriptionClaimAsync(claim);
            throw ToBillingException(exception, "create subscription", correlationId);
        }

        return new SubscriptionCommandResult(false, true, null);
    }

    private async Task<CustomerResolution> RecoverCustomerWriteAsync(
        MaxioCustomerClaim claim,
        SdkException exception,
        string correlationId,
        CancellationToken cancellationToken)
    {
        await MarkCustomerUnknownAsync(claim);
        var customerId = await TryFindCustomerIdByReferenceAsync(
            claim.Reference, correlationId, cancellationToken, tolerateLookupFailure: true);

        if (customerId is int recoveredId)
        {
            await ConfirmCustomerClaimAsync(claim, recoveredId);
            return new CustomerResolution(true, recoveredId);
        }

        if (IsDefiniteProviderRejection(exception))
        {
            await RemoveCustomerClaimAsync(claim);
            throw ToBillingException(exception, "create customer", correlationId);
        }

        return new CustomerResolution(false, null);
    }

    private async Task<int?> TryFindCustomerIdByReferenceAsync(
        string reference,
        string correlationId,
        CancellationToken cancellationToken,
        bool tolerateLookupFailure = false)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            if (response?.Customer?.Id is int customerId)
            {
                return customerId;
            }

            throw new MaxioBillingException(502, "Billing response was incomplete",
                "The billing provider did not return a customer identifier.");
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            if (tolerateLookupFailure)
            {
                LogProviderFailure("look up customer", exception, correlationId);
                return null;
            }

            throw ToBillingException(exception, "look up customer", correlationId);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> TryFindSubscriptionAsync(
        string reference,
        string correlationId,
        CancellationToken cancellationToken,
        bool tolerateLookupFailure)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response?.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
        {
            if (exception.StatusCode == HttpStatusCode.NotFound &&
                exception.Error.TryGetNoContent(out _))
            {
                return null;
            }

            if (tolerateLookupFailure)
            {
                LogProviderFailure("look up subscription", exception, correlationId);
                return null;
            }

            throw ToBillingException(exception, "look up subscription", correlationId);
        }
        catch (SdkException exception)
        {
            if (tolerateLookupFailure)
            {
                LogProviderFailure("look up subscription", exception, correlationId);
                return null;
            }

            throw ToBillingException(exception, "look up subscription", correlationId);
        }
    }

    private async Task<T> ReadProviderAsync<T>(
        Func<Task<T>> call,
        string operation,
        string correlationId)
    {
        try
        {
            return await call();
        }
        catch (SdkException exception)
        {
            throw ToBillingException(exception, operation, correlationId);
        }
    }

    private async Task<ApplicationUser> GetCurrentUserAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            throw new MaxioBillingException(401, "Authentication required", "Sign in before using subscription billing.");
        }

        var userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var byId = await _userManager.FindByIdAsync(userId);
            if (byId is null)
            {
                throw new MaxioBillingException(401, "Account is unavailable", "The authenticated account could not be found.");
            }

            return byId;
        }

        var userName = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "Authentication required", "The token does not identify an eShop account.");
        }

        var byName = await _userManager.FindByNameAsync(userName);
        if (byName is null)
        {
            throw new MaxioBillingException(401, "Account is unavailable", "The authenticated account could not be found.");
        }

        return byName;
    }

    private async Task<(MaxioCustomerClaim Claim, bool Created)> TryClaimCustomerAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var existingClaim = await _catalogContext.MaxioCustomerClaims.FindAsync(
            new object[] { userId }, cancellationToken);
        if (existingClaim is not null)
        {
            return (existingClaim, false);
        }

        var now = DateTimeOffset.UtcNow;
        var candidate = new MaxioCustomerClaim
        {
            UserId = userId,
            Reference = reference,
            State = MaxioBillingClaimState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _catalogContext.MaxioCustomerClaims.Add(candidate);
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
            return (candidate, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _catalogContext.Entry(candidate).State = EntityState.Detached;
            var existing = await _catalogContext.MaxioCustomerClaims
                .SingleOrDefaultAsync(claim => claim.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Created)> TryClaimSubscriptionAsync(
        string userId,
        string idempotencyKeyHash,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var existingClaim = await _catalogContext.MaxioSubscriptionClaims.FindAsync(
            new object[] { userId, idempotencyKeyHash }, cancellationToken);
        if (existingClaim is not null)
        {
            return (existingClaim, false);
        }

        var now = DateTimeOffset.UtcNow;
        var candidate = new MaxioSubscriptionClaim
        {
            UserId = userId,
            IdempotencyKeyHash = idempotencyKeyHash,
            ProductHandle = productHandle,
            Reference = reference,
            State = MaxioBillingClaimState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _catalogContext.MaxioSubscriptionClaims.Add(candidate);
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
            return (candidate, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _catalogContext.Entry(candidate).State = EntityState.Detached;
            var existing = await _catalogContext.MaxioSubscriptionClaims
                .SingleOrDefaultAsync(claim =>
                    claim.UserId == userId && claim.IdempotencyKeyHash == idempotencyKeyHash,
                    cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task ConfirmCustomerClaimAsync(MaxioCustomerClaim claim, int customerId)
    {
        claim.MaxioCustomerId = customerId;
        claim.State = MaxioBillingClaimState.Confirmed;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveBestEffortAsync(claim, "background-reconciliation", "customer claim");
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerClaim claim)
    {
        claim.State = MaxioBillingClaimState.Unknown;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveBestEffortAsync(claim, "background-reconciliation", "customer claim");
    }

    private async Task ConfirmSubscriptionClaimAsync(MaxioSubscriptionClaim claim, int subscriptionId)
    {
        claim.MaxioSubscriptionId = subscriptionId;
        claim.State = MaxioBillingClaimState.Confirmed;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveBestEffortAsync(claim, "background-reconciliation", "subscription claim");
    }

    private async Task MarkSubscriptionUnknownAsync(MaxioSubscriptionClaim claim)
    {
        claim.State = MaxioBillingClaimState.Unknown;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveBestEffortAsync(claim, "background-reconciliation", "subscription claim");
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        _catalogContext.MaxioCustomerClaims.Remove(claim);
        await SaveBestEffortAsync("background-reconciliation", "remove customer claim");
    }

    private async Task RemoveSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _catalogContext.MaxioSubscriptionClaims.Remove(claim);
        await SaveBestEffortAsync("background-reconciliation", "remove subscription claim");
    }

    private async Task SaveBestEffortAsync(object entity, string correlationId, string operation)
    {
        try
        {
            await _catalogContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception)
        {
            LogPersistenceFailure(operation, correlationId, exception);
        }
    }

    private async Task SaveBestEffortAsync(string correlationId, string operation)
    {
        try
        {
            await _catalogContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception)
        {
            LogPersistenceFailure(operation, correlationId, exception);
        }
    }

    private void LogPersistenceFailure(string operation, string correlationId, Exception exception)
    {
        _logger.LogError(
            "Maxio local {Operation} persistence failed for correlation {CorrelationId} ({ExceptionType}).",
            operation,
            correlationId,
            exception.GetType().Name);
    }

    private void LogProviderFailure(string operation, Exception exception, string correlationId)
    {
        var statusCode = exception is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
        _logger.LogWarning(
            "Maxio {Operation} failed for correlation {CorrelationId}; status {StatusCode}, exception {ExceptionType}.",
            operation,
            correlationId,
            statusCode,
            exception.GetType().Name);
    }

    private MaxioBillingException ToBillingException(Exception exception, string operation, string correlationId)
    {
        var providerStatus = exception is ApiException apiException ? apiException.StatusCode : (HttpStatusCode?)null;
        var statusCode = providerStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? 502
            : providerStatus == (HttpStatusCode)429
                ? 503
                : providerStatus is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                    ? (int)providerStatus.Value
                    : exception is SdkTimeoutException
                        ? 504
                        : 502;

        var detail = HasKnownValidationPayload(exception)
            ? "The billing provider rejected the customer or subscription details."
            : statusCode < 500
                ? "The billing provider rejected the request."
                : "The billing provider could not complete the request.";

        LogProviderFailure(operation, exception, correlationId);
        LogSubscriptionValidationSummary(exception, operation, correlationId);
        return new MaxioBillingException(statusCode, "Billing service error", detail, exception);
    }

    private void LogSubscriptionValidationSummary(Exception exception, string operation, string correlationId)
    {
        if (exception is not ApiException<CreateSubscriptionError> subscriptionError ||
            subscriptionError.StatusCode != HttpStatusCode.UnprocessableEntity ||
            !subscriptionError.Error.TryGetErrorListResponseModel(out var response))
        {
            return;
        }

        var categories = new List<string>();
        var issueText = string.Join(" ", response.Errors).ToLowerInvariant();
        if (issueText.Contains("payment", StringComparison.Ordinal) ||
            issueText.Contains("credit card", StringComparison.Ordinal) ||
            issueText.Contains("payment profile", StringComparison.Ordinal))
        {
            categories.Add("payment");
        }

        if (issueText.Contains("customer", StringComparison.Ordinal) ||
            issueText.Contains("email", StringComparison.Ordinal) ||
            issueText.Contains("first name", StringComparison.Ordinal) ||
            issueText.Contains("last name", StringComparison.Ordinal))
        {
            categories.Add("customer");
        }

        if (issueText.Contains("product", StringComparison.Ordinal) ||
            issueText.Contains("plan", StringComparison.Ordinal) ||
            issueText.Contains("price", StringComparison.Ordinal))
        {
            categories.Add("plan");
        }

        if (issueText.Contains("reference", StringComparison.Ordinal))
        {
            categories.Add("reference");
        }

        if (issueText.Contains("billing", StringComparison.Ordinal) ||
            issueText.Contains("invoice", StringComparison.Ordinal))
        {
            categories.Add("billing");
        }

        _logger.LogWarning(
            "Maxio {Operation} validation response for correlation {CorrelationId} contained {IssueCount} issue(s) in categories {Categories}.",
            operation,
            correlationId,
            response.Errors.Count,
            categories.Count == 0 ? "unclassified" : string.Join(",", categories));
    }

    private static bool HasKnownValidationPayload(Exception exception)
    {
        if (exception is ApiException<CreateCustomerError> customerError &&
            customerError.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return customerError.Error.TryGetCustomerErrorResponseModel(out _);
        }

        if (exception is ApiException<CreateSubscriptionError> subscriptionError &&
            subscriptionError.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return subscriptionError.Error.TryGetErrorListResponseModel(out _);
        }

        return false;
    }

    private static bool IsDefiniteProviderRejection(Exception exception)
    {
        if (exception is not ApiException apiException)
        {
            return false;
        }

        var status = (int)apiException.StatusCode;
        if (status is 408 or 425 or 429 || status >= 500 || status is >= 200 and < 300)
        {
            return false;
        }

        return status is >= 400 and < 500;
    }

    private static SubscriptionDto MapSubscription(
        MaxioAdvancedBilling.Models.Subscription subscription,
        string? fallbackHandle,
        SubscriptionPlanDto? fallbackPlan)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? fallbackPlan?.PriceInCents;
        var handle = product?.Handle ?? fallbackHandle ?? fallbackPlan?.Handle;
        var name = product?.Name ?? fallbackPlan?.Name ?? handle;
        var interval = product?.Interval ?? fallbackPlan?.Interval;
        var intervalUnit = product?.IntervalUnit?.Value ?? fallbackPlan?.IntervalUnit;

        return new SubscriptionDto(
            subscription.Id ?? 0,
            handle,
            name,
            priceInCents,
            priceInCents is long cents ? cents / 100m : null,
            subscription.Currency,
            interval,
            intervalUnit,
            subscription.State?.Value ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static string GetFirstName(string email, string? userName)
    {
        var separator = email.IndexOf('@');
        var localPart = separator > 0 ? email.Substring(0, separator) : email;
        return string.IsNullOrWhiteSpace(localPart) ? userName ?? "eShop" : localPart;
    }

    private static bool IsValidIdempotencyKey(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               value.Length is >= 8 and <= 128 &&
               string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
               !value.Any(char.IsControl);
    }

    private static string CustomerReference(string userId) => "eshop-customer-" + HashReference(userId);

    private static string HashReference(string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static CancellationTokenSource CreateRequestBudget(CancellationToken requestAborted)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        source.CancelAfter(RequestBudget);
        return source;
    }

    private sealed record ProductCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);
    private sealed record CustomerResolution(bool Ready, int? CustomerId);
}
