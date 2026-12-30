using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaximumPages = 10;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions ReadOptions = new() { MaxRetries = 1 };
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingSettings> settings,
        ILogger<MaxioBillingService> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<SubscriptionPlanListResponse> GetPlansAsync(string traceId, CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var catalog = await ReadCatalogAsync(traceId, deadline.Token);
        var ordered = catalog.Products
            .OrderByDescending(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .Select((product, index) => new SubscriptionPlanDto(
                product.Handle,
                product.Name,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit,
                index == 0))
            .ToArray();

        _logger.LogInformation("Listed Maxio subscription plans. TraceId {TraceId} Count {Count} IsTruncated {IsTruncated}", traceId, ordered.Length, catalog.IsTruncated);
        return new SubscriptionPlanListResponse(ordered, catalog.IsTruncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        ClaimsPrincipal principal,
        SubscribeRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        ValidateSubscribeRequest(request);
        var user = await ResolveUserAsync(principal, deadline.Token);
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingException(400, "account_email_required", "The authenticated eShop account needs an email address before it can subscribe.");
        }

        var catalog = await ReadCatalogAsync(traceId, deadline.Token);
        if (catalog.IsTruncated)
        {
            throw new SubscriptionBillingException(503, "plan_catalog_truncated", "The configured plan catalog exceeds the supported safety limit. Subscription is temporarily unavailable.");
        }

        var plan = catalog.Products.SingleOrDefault(product => string.Equals(product.Handle, request.PlanHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionBillingException(400, "plan_not_offered", "The selected plan is not currently offered.");
        }

        var (claim, ownsClaim) = await ClaimSubscriptionAsync(user.Id, plan.Handle, deadline.Token);
        if (!ownsClaim)
        {
            var existing = await ReconcileSubscriptionAsync(claim, plan, traceId, deadline.Token);
            _logger.LogInformation("Subscription request reused a durable claim. TraceId {TraceId} Pending {Pending}", traceId, existing.IsPending);
            return existing;
        }

        int? customerId;
        try
        {
            customerId = await EnsureCustomerAsync(user, request.FirstName!, request.LastName!, traceId, deadline.Token);
        }
        catch
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw;
        }

        if (customerId is null)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            return PendingSubscription(plan);
        }

        claim.CustomerId = customerId;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveClaimAsync(claim, deadline.Token);

        try
        {
            var response = await CreateSubscriptionAtProviderAsync(plan, customerId.Value, claim.Reference, traceId, deadline.Token);

            if (response.Subscription is null || response.Subscription.Id is null)
            {
                return await ReconcileSubscriptionAsync(claim, plan, traceId, deadline.Token);
            }

            var completed = await CompleteSubscriptionClaimAsync(claim, response.Subscription, plan, deadline.Token);
            _logger.LogInformation("Maxio subscription created. PlanHandle {PlanHandle} State {State} TraceId {TraceId}", completed.PlanHandle, completed.State, traceId);
            return completed;
        }
        catch (ApiException<CreateSubscriptionError> exception) when (IsDefinitiveRefusal(exception.StatusCode))
        {
            if (exception.Error.TryGetErrorListResponseModel(out var errorList) && errorList is not null)
            {
                var safeErrors = errorList.Errors.Select(error => error
                    .Replace(user.Email, "[redacted]", StringComparison.OrdinalIgnoreCase)
                    .Replace(request.FirstName!, "[redacted]", StringComparison.OrdinalIgnoreCase)
                    .Replace(request.LastName!, "[redacted]", StringComparison.OrdinalIgnoreCase)
                    .Replace(user.Id, "[redacted]", StringComparison.OrdinalIgnoreCase)
                    .Replace(plan.Handle, "[redacted]", StringComparison.OrdinalIgnoreCase)
                    .Replace(customerId.Value.ToString(), "[redacted]", StringComparison.OrdinalIgnoreCase));
                _logger.LogWarning("Maxio rejected subscription creation. Status {Status} ValidationErrors {ValidationErrors} TraceId {TraceId}",
                    (int)exception.StatusCode,
                    string.Join(" | ", safeErrors),
                    traceId);
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw MapProviderError("CreateSubscription", exception);
        }
        catch (ResponseDeserializationException exception) when (IsDefinitiveRefusal(exception.StatusCode))
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw MapProviderError("CreateSubscription", exception);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionUnknownAsync(claim);
            throw;
        }
        catch (SdkException exception)
        {
            return await ReconcileSubscriptionAsync(claim, plan, traceId, deadline.Token, exception);
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        string traceId,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var user = await ResolveUserAsync(principal, deadline.Token);
        var customerLink = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == user.Id, deadline.Token);
        int? customerId = customerLink is { State: MaxioClaimState.Completed, CustomerId: not null }
            ? customerLink.CustomerId
            : await ReadCustomerByReferenceAsync(user.Id, traceId, deadline.Token);

        if (customerId is null)
        {
            if (customerLink is null)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
            }

            throw new SubscriptionBillingException(503, "customer_resolution_pending", "The billing account is still being reconciled. Retry shortly.", outcomeUnknown: true);
        }

        if (customerLink is null || customerLink.CustomerId != customerId || customerLink.State != MaxioClaimState.Completed)
        {
            customerLink ??= new MaxioCustomerLink { UserId = user.Id };
            customerLink.CustomerId = customerId;
            customerLink.State = MaxioClaimState.Completed;
            customerLink.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveCustomerLinkAsync(customerLink, deadline.Token);
        }

        IReadOnlyList<SubscriptionResponse> subscriptions;
        try
        {
            subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                requestOptions: ReadOptions,
                cancellationToken: deadline.Token);
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            var refreshedCustomerId = await ReadCustomerByReferenceAsync(user.Id, traceId, deadline.Token);
            if (refreshedCustomerId is null)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
            }

            customerLink.CustomerId = refreshedCustomerId;
            customerLink.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveCustomerLinkAsync(customerLink, deadline.Token);
            subscriptions = await ReadCustomerSubscriptionsAsync(refreshedCustomerId.Value, traceId, deadline.Token);
        }
        catch (ApiException<RawError> exception)
        {
            throw MapProviderError("ListCustomerSubscriptions", exception);
        }
        catch (ResponseDeserializationException exception)
        {
            throw MapProviderError("ListCustomerSubscriptions", exception);
        }
        catch (SdkException exception)
        {
            throw MapSdkError("ListCustomerSubscriptions", exception);
        }

        var claims = await _db.MaxioSubscriptionClaims
            .Where(claim => claim.UserId == user.Id)
            .ToDictionaryAsync(claim => claim.Reference, StringComparer.Ordinal, deadline.Token);

        var results = new List<SubscriptionDto>(subscriptions.Count);
        foreach (var item in subscriptions)
        {
            var subscription = item.Subscription;
            if (subscription is null)
            {
                throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned an incomplete subscription record.");
            }

            claims.TryGetValue(subscription.Reference ?? string.Empty, out var localClaim);
            var handle = subscription.Product?.Handle ?? localClaim?.ProductHandle;
            if (string.IsNullOrWhiteSpace(handle))
            {
                throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned a subscription without a plan handle.");
            }

            var name = subscription.Product?.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = handle;
            }

            var price = subscription.ProductPriceInCents ?? localClaim?.PriceInCents;
            if (price is null)
            {
                throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned a subscription without a price.");
            }

            if (subscription.State is null)
            {
                throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned a subscription without a state.");
            }

            results.Add(new SubscriptionDto(
                subscription.Id,
                handle,
                name,
                price,
                subscription.Currency,
                subscription.State.Value,
                subscription.CurrentPeriodEndsAt,
                subscription.NextAssessmentAt,
                false));
        }

        _logger.LogInformation("Listed Maxio subscriptions. TraceId {TraceId} Count {Count}", traceId, results.Count);
        return new MySubscriptionsResponse(results);
    }

    private async Task<SubscriptionResponse> CreateSubscriptionAtProviderAsync(
        PlanProduct plan,
        int customerId,
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.CreateSubscription(
                BuildSubscriptionRequest(plan, customerId, reference, MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice),
                requestOptions: WriteOptions,
                cancellationToken: cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> exception) when (
            IsDefinitiveRefusal(exception.StatusCode) && IsCollectionMethodValidationError(exception.Error))
        {
            _logger.LogWarning("The sandbox rejected invoice collection for this site after a definitive validation response; retrying with remittance. TraceId {TraceId}", traceId);
            return await _client.Subscriptions.CreateSubscription(
                BuildSubscriptionRequest(plan, customerId, reference, MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance),
                requestOptions: WriteOptions,
                cancellationToken: cancellationToken);
        }
    }

    private static CreateSubscriptionOperationRequest BuildSubscriptionRequest(
        PlanProduct plan,
        int customerId,
        string reference,
        MaxioAdvancedBilling.Models.Enums.CollectionMethod collectionMethod) =>
        new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = collectionMethod
                }
            }
        };

    private static bool IsCollectionMethodValidationError(CreateSubscriptionError error)
    {
        if (!error.TryGetErrorListResponseModel(out var errorList) || errorList is null)
        {
            return false;
        }

        return errorList.Errors.Any(message =>
            message.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("payment collection method", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<CatalogResult> ReadCatalogAsync(string traceId, CancellationToken cancellationToken)
    {
        var products = new List<PlanProduct>();
        for (var page = 1; page <= MaximumPages; page++)
        {
            var pageProducts = await ReadProductPageAsync(page, traceId, cancellationToken);
            foreach (var productResponse in pageProducts)
            {
                var product = productResponse.Product;
                if (product is null)
                {
                    throw new SubscriptionBillingException(502, "plan_catalog_invalid", "The billing provider returned an incomplete plan record.");
                }

                if (product.ArchivedAt is not null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is null or <= 0 || product.Interval is null or <= 0 || product.IntervalUnit is null)
                {
                    throw new SubscriptionBillingException(502, "plan_catalog_invalid", "The configured billing catalog has a plan missing required display information.");
                }

                if (product.InitialChargeInCents is not null and not 0 ||
                    product.TrialPriceInCents is not null and not 0 ||
                    product.TrialInterval is not null and not 0 ||
                    product.TrialIntervalUnit is not null ||
                    product.RequireCreditCard != false ||
                    product.Taxable != false ||
                    product.ExpirationInterval is not null and not 0 ||
                    (product.ExpirationIntervalUnit is not null && product.ExpirationIntervalUnit.Value != "never"))
                {
                    _logger.LogInformation("Skipping a Maxio family product that is not an eligible no-card, no-trial subscription plan. Handle {PlanHandle}", product.Handle);
                    continue;
                }

                products.Add(new PlanProduct(
                    product.Handle,
                    product.Name,
                    product.PriceInCents.Value,
                    product.Interval.Value,
                    product.IntervalUnit.Value));
            }

            if (pageProducts.Count < PageSize)
            {
                return MakeCatalog(products, isTruncated: false);
            }
        }

        var probe = await ReadProductPageAsync(MaximumPages + 1, traceId, cancellationToken);
        return MakeCatalog(products, isTruncated: probe.Count > 0);
    }

    private async Task<IReadOnlyList<ProductResponse>> ReadProductPageAsync(int page, string traceId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                },
                requestOptions: ReadOptions,
                cancellationToken: cancellationToken);
        }
        catch (ApiException<ListProductsForProductFamilyError> exception)
        {
            _logger.LogWarning("Maxio plan read failed. Operation {Operation} Status {Status} TraceId {TraceId}", "ListProductsForProductFamily", (int)exception.StatusCode, traceId);
            throw MapProviderError("ListProductsForProductFamily", exception);
        }
        catch (ResponseDeserializationException exception)
        {
            throw MapProviderError("ListProductsForProductFamily", exception);
        }
        catch (SdkException exception)
        {
            throw MapSdkError("ListProductsForProductFamily", exception);
        }
    }

    private static CatalogResult MakeCatalog(List<PlanProduct> products, bool isTruncated)
    {
        if (products.GroupBy(product => product.Handle, StringComparer.Ordinal).Any(group => group.Count() > 1))
        {
            throw new SubscriptionBillingException(502, "plan_catalog_invalid", "The billing provider returned duplicate plan handles.");
        }

        return new CatalogResult(products, isTruncated);
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(401, "authenticated_user_required", "A valid authenticated eShop account is required.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        cancellationToken.ThrowIfCancellationRequested();
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
        {
            throw new SubscriptionBillingException(401, "authenticated_user_required", "A valid authenticated eShop account is required.");
        }

        return user;
    }

    private async Task<int?> EnsureCustomerAsync(ApplicationUser user, string firstName, string lastName, string traceId, CancellationToken cancellationToken)
    {
        var (link, ownsClaim) = await ClaimCustomerAsync(user.Id, cancellationToken);
        if (!ownsClaim)
        {
            if (link.State == MaxioClaimState.Completed && link.CustomerId is not null)
            {
                return link.CustomerId;
            }

            return await ReconcileCustomerAsync(link, traceId, cancellationToken);
        }

        int? existingCustomerId;
        try
        {
            existingCustomerId = await ReadCustomerByReferenceAsync(user.Id, traceId, cancellationToken);
        }
        catch
        {
            await ReleaseCustomerClaimAsync(link);
            throw;
        }

        if (existingCustomerId is not null)
        {
            await CompleteCustomerLinkAsync(link, existingCustomerId.Value, cancellationToken);
            return existingCustomerId;
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = user.Email!,
                            Reference = user.Id
                        }
                    }
                },
                requestOptions: WriteOptions,
                cancellationToken: cancellationToken);

            if (response.Customer?.Id is int customerId && string.Equals(response.Customer.Reference, user.Id, StringComparison.Ordinal))
            {
                await CompleteCustomerLinkAsync(link, customerId, cancellationToken);
                return customerId;
            }

            return await ReconcileCustomerAsync(link, traceId, cancellationToken);
        }
        catch (ApiException<CreateCustomerError> exception) when (IsDefinitiveRefusal(exception.StatusCode))
        {
            await ReleaseCustomerClaimAsync(link);
            throw MapProviderError("CreateCustomer", exception);
        }
        catch (ResponseDeserializationException exception) when (IsDefinitiveRefusal(exception.StatusCode))
        {
            await ReleaseCustomerClaimAsync(link);
            throw MapProviderError("CreateCustomer", exception);
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseCustomerClaimAsync(link);
            throw MapSdkError("CreateCustomer", exception);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerUnknownAsync(link);
            throw;
        }
        catch (SdkException exception)
        {
            return await ReconcileCustomerAsync(link, traceId, cancellationToken, exception);
        }
    }

    private async Task<int?> ReadCustomerByReferenceAsync(string reference, string traceId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                requestOptions: ReadOptions,
                cancellationToken: cancellationToken);

            if (response.Customer?.Id is not int customerId || !string.Equals(response.Customer.Reference, reference, StringComparison.Ordinal))
            {
                throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned an incomplete customer record.");
            }

            return customerId;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> exception)
        {
            _logger.LogWarning("Maxio customer lookup failed. Operation {Operation} Status {Status} TraceId {TraceId}", "ReadCustomerByReference", (int)exception.StatusCode, traceId);
            throw MapProviderError("ReadCustomerByReference", exception);
        }
        catch (ResponseDeserializationException exception)
        {
            throw MapProviderError("ReadCustomerByReference", exception);
        }
        catch (SdkException exception)
        {
            throw MapSdkError("ReadCustomerByReference", exception);
        }
    }

    private async Task<int?> ReconcileCustomerAsync(
        MaxioCustomerLink link,
        string traceId,
        CancellationToken cancellationToken,
        Exception? originalFailure = null)
    {
        try
        {
            var customerId = await ReadCustomerByReferenceAsync(link.UserId, traceId, cancellationToken);
            if (customerId is not null)
            {
                await CompleteCustomerLinkAsync(link, customerId.Value, cancellationToken);
                return customerId;
            }
        }
        catch (Exception exception) when (exception is SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning("Maxio customer outcome remains unresolved. TraceId {TraceId} FailureType {FailureType}", traceId, originalFailure?.GetType().Name ?? exception.GetType().Name);
        }

        link.CustomerId = null;
        link.State = MaxioClaimState.Unknown;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveCustomerLinkAsync(link, CancellationToken.None);
        _logger.LogWarning("Maxio customer creation outcome is unknown and will be reconciled before a later write. TraceId {TraceId}", traceId);
        return null;
    }

    private async Task<(MaxioCustomerLink Link, bool OwnsClaim)> ClaimCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        var link = new MaxioCustomerLink
        {
            UserId = userId,
            State = MaxioClaimState.Pending,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task CompleteCustomerLinkAsync(MaxioCustomerLink link, int customerId, CancellationToken cancellationToken)
    {
        link.CustomerId = customerId;
        link.State = MaxioClaimState.Completed;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _db.Update(link);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task SaveCustomerLinkAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        var entry = _db.Entry(link);
        if (entry.State == EntityState.Detached)
        {
            var exists = await _db.MaxioCustomerLinks.AnyAsync(item => item.UserId == link.UserId, cancellationToken);
            if (exists)
            {
                _db.Update(link);
            }
            else
            {
                _db.MaxioCustomerLinks.Add(link);
            }
        }
        else if (entry.State != EntityState.Added)
        {
            _db.Update(link);
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == link.UserId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            existing.CustomerId = link.CustomerId;
            existing.State = link.State;
            existing.UpdatedAtUtc = link.UpdatedAtUtc;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link)
    {
        _db.MaxioCustomerLinks.Remove(link);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerLink link)
    {
        link.CustomerId = null;
        link.State = MaxioClaimState.Unknown;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveCustomerLinkAsync(link, CancellationToken.None);
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool OwnsClaim)> ClaimSubscriptionAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = productHandle,
            Reference = Guid.NewGuid().ToString("N"),
            State = MaxioClaimState.Pending,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        PlanProduct plan,
        string traceId,
        CancellationToken cancellationToken,
        Exception? originalFailure = null)
    {
        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(claim.Reference, traceId, cancellationToken);
            if (subscription is not null && subscription.Id is int subscriptionId &&
                string.Equals(subscription.Reference, claim.Reference, StringComparison.Ordinal))
            {
                var completed = await CompleteSubscriptionClaimAsync(claim, subscription, plan, cancellationToken);
                _logger.LogInformation("Reconciled Maxio subscription outcome. PlanHandle {PlanHandle} State {State} TraceId {TraceId}", completed.PlanHandle, completed.State, traceId);
                return completed;
            }
        }
        catch (Exception exception) when (exception is SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning("Maxio subscription outcome remains unresolved. TraceId {TraceId} FailureType {FailureType}", traceId, originalFailure?.GetType().Name ?? exception.GetType().Name);
        }

        await MarkSubscriptionUnknownAsync(claim);
        _logger.LogWarning("Maxio subscription outcome is unknown; no second create was sent. TraceId {TraceId}", traceId);
        return PendingSubscription(plan);
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, string traceId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                requestOptions: ReadOptions,
                cancellationToken: cancellationToken);
            return response.Subscription ?? throw new SubscriptionBillingException(502, "billing_response_invalid", "The billing provider returned an incomplete subscription record.");
        }
        catch (ApiException<FindSubscriptionError> exception) when (exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> exception)
        {
            _logger.LogWarning("Maxio subscription lookup failed. Operation {Operation} Status {Status} TraceId {TraceId}", "FindSubscription", (int)exception.StatusCode, traceId);
            throw MapProviderError("FindSubscription", exception);
        }
        catch (ResponseDeserializationException exception)
        {
            throw MapProviderError("FindSubscription", exception);
        }
        catch (SdkException exception)
        {
            throw MapSdkError("FindSubscription", exception);
        }
    }

    private async Task<SubscriptionDto> CompleteSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        Subscription subscription,
        PlanProduct plan,
        CancellationToken cancellationToken)
    {
        if (subscription.Id is not int subscriptionId || string.IsNullOrWhiteSpace(subscription.State?.Value))
        {
            await MarkSubscriptionUnknownAsync(claim);
            return PendingSubscription(plan);
        }

        claim.State = MaxioClaimState.Completed;
        claim.SubscriptionId = subscriptionId;
        claim.CustomerId = claim.CustomerId;
        claim.ProviderState = subscription.State.Value;
        claim.PriceInCents = subscription.ProductPriceInCents ?? plan.PriceInCents;
        claim.Currency = subscription.Currency;
        claim.CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt;
        claim.NextAssessmentAt = subscription.NextAssessmentAt;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveClaimAsync(claim, cancellationToken);

        var name = string.IsNullOrWhiteSpace(subscription.Product?.Name) ? plan.Name : subscription.Product.Name;
        var handle = string.IsNullOrWhiteSpace(subscription.Product?.Handle) ? plan.Handle : subscription.Product.Handle;
        return new SubscriptionDto(
            subscriptionId,
            handle,
            name,
            subscription.ProductPriceInCents ?? plan.PriceInCents,
            subscription.Currency,
            subscription.State.Value,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            false);
    }

    private async Task SaveClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.Update(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionUnknownAsync(MaxioSubscriptionClaim claim)
    {
        claim.State = MaxioClaimState.Unknown;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveClaimAsync(claim, CancellationToken.None);
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ReadCustomerSubscriptionsAsync(int customerId, string traceId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                requestOptions: ReadOptions,
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> exception)
        {
            _logger.LogWarning("Maxio subscription list failed. Operation {Operation} Status {Status} TraceId {TraceId}", "ListCustomerSubscriptions", (int)exception.StatusCode, traceId);
            throw MapProviderError("ListCustomerSubscriptions", exception);
        }
        catch (ResponseDeserializationException exception)
        {
            throw MapProviderError("ListCustomerSubscriptions", exception);
        }
        catch (SdkException exception)
        {
            throw MapSdkError("ListCustomerSubscriptions", exception);
        }
    }

    private static SubscriptionDto PendingSubscription(PlanProduct plan) => new(
        null,
        plan.Handle,
        plan.Name,
        plan.PriceInCents,
        null,
        "pending",
        null,
        null,
        true);

    private static bool IsDefinitiveRefusal(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;
        return status >= 400 && status < 500;
    }

    private string CurrentTraceId => _httpContextAccessor.HttpContext?.TraceIdentifier ?? "unknown";

    private SubscriptionBillingException MapProviderError(string operation, ApiException exception) =>
        MapProviderError(operation, exception, CurrentTraceId);

    private SubscriptionBillingException MapProviderError(string operation, ApiException exception, string traceId)
    {
        var status = (int)exception.StatusCode;
        var mappedStatus = status switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 200 and < 400 => 502,
            >= 500 => 502,
            _ => status
        };

        _logger.LogWarning("Maxio request failed. Operation {Operation} Status {Status} TraceId {TraceId}", operation, status, traceId);
        return new SubscriptionBillingException(
            mappedStatus,
            $"provider_{operation.ToLowerInvariant()}_failed",
            "The billing provider could not complete the request.",
            outcomeUnknown: status >= 500 || status is >= 200 and < 300,
            innerException: exception);
    }

    private SubscriptionBillingException MapSdkError(string operation, SdkException exception) =>
        MapSdkError(operation, exception, CurrentTraceId);

    private SubscriptionBillingException MapSdkError(string operation, SdkException exception, string traceId)
    {
        _logger.LogError("Maxio SDK call failed. Operation {Operation} FailureType {FailureType} TraceId {TraceId}", operation, exception.GetType().Name, traceId);
        return new SubscriptionBillingException(
            502,
            $"provider_{operation.ToLowerInvariant()}_unavailable",
            "The billing provider is temporarily unavailable.",
            outcomeUnknown: false,
            innerException: exception);
    }

    private static CancellationTokenSource CreateDeadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestBudget);
        return deadline;
    }

    private static void ValidateSubscribeRequest(SubscribeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
        {
            throw new SubscriptionBillingException(400, "plan_handle_required", "A valid plan handle is required.");
        }

        if (string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 100)
        {
            throw new SubscriptionBillingException(400, "first_name_required", "A first name of at most 100 characters is required.");
        }

        if (string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 100)
        {
            throw new SubscriptionBillingException(400, "last_name_required", "A last name of at most 100 characters is required.");
        }
    }

    private sealed record PlanProduct(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
    private sealed record CatalogResult(IReadOnlyList<PlanProduct> Products, bool IsTruncated);
}
