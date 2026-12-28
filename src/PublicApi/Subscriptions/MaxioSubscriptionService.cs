using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxProductPages = 10;
    private static readonly TimeSpan WorkflowBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingOptions _settings;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioBillingOptions> settings,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> ListPlansAsync() =>
        WithinBudgetAsync("list-plans", ListPlansCoreAsync);

    public Task<SubscribeOperationResult> SubscribeAsync(SubscribeToPlanRequest request) =>
        WithinBudgetAsync("subscribe", cancellationToken => SubscribeCoreAsync(request, cancellationToken));

    public Task<MySubscriptionsOperationResult> ListMySubscriptionsAsync() =>
        WithinBudgetAsync("list-my-subscriptions", ListMySubscriptionsCoreAsync);

    public async Task ReconcilePendingAsync(CancellationToken cancellationToken)
    {
        await WithinBudgetAsync(
            "reconcile-pending",
            async token =>
            {
                await ReconcilePendingCoreAsync(token);
                return true;
            },
            cancellationToken);
    }

    private async Task<T> WithinBudgetAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> action,
        CancellationToken? outerCancellation = null)
    {
        var requestCancellation = outerCancellation ?? _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        budget.CancelAfter(WorkflowBudget);

        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            LogProviderFailure(operation, "workflow-timeout", null);
            throw new MaxioBillingException(504, "Billing request timed out", "Maxio did not complete the billing request before the request budget expired.");
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure(operation, "provider-timeout", null);
            throw new MaxioBillingException(504, "Billing provider timed out", "Maxio did not respond in time. Retry the request later.");
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure(operation, "connection-failure", null);
            throw new MaxioBillingException(502, "Billing provider unavailable", "Maxio could not be reached. Retry the request later.");
        }
        catch (SdkException exception)
        {
            var statusCode = exception is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
            LogProviderFailure(operation, "provider-error", statusCode);
            throw new MaxioBillingException(502, "Billing provider error", "Maxio could not complete the billing request.");
        }
    }

    private async Task<SubscriptionPlansResponse> ListPlansCoreAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var pagesRead = 0;
        var isTruncated = false;

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var pageProducts = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            pagesRead++;
            products.AddRange(pageProducts
                .Where(item => item.Product is not null)
                .Select(item => item.Product));

            if (pageProducts.Count < PageSize)
            {
                break;
            }

            if (page == MaxProductPages)
            {
                isTruncated = true;
            }
        }

        var plans = products
            .Where(product =>
                product.ArchivedAt is null &&
                !string.IsNullOrWhiteSpace(product.Handle) &&
                !string.IsNullOrWhiteSpace(product.Name) &&
                product.Interval.HasValue &&
                product.IntervalUnit is not null)
            .Select(ToPlanResponse)
            .ToArray();

        _logger.LogInformation(
            "Loaded {PlanCount} subscription plans across {PageCount} Maxio pages; truncated={IsTruncated}; trace={TraceId}",
            plans.Length,
            pagesRead,
            isTruncated,
            TraceId);

        return new SubscriptionPlansResponse(plans, pagesRead, isTruncated);
    }

    private async Task<SubscribeOperationResult> SubscribeCoreAsync(
        SubscribeToPlanRequest request,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        var requestedHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrWhiteSpace(requestedHandle) || requestedHandle.Length > 100)
        {
            throw new MaxioBillingException(400, "Invalid plan", "Provide a valid plan handle from the subscription plan list.");
        }

        var planList = await ListPlansCoreAsync(cancellationToken);
        if (planList.IsTruncated)
        {
            throw new MaxioBillingException(503, "Plan catalog is incomplete", "The configured Maxio plan catalog exceeded the safe read limit; subscription creation was not attempted.");
        }

        var plan = planList.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioBillingException(404, "Plan not found", "Choose a plan returned by GET /api/subscription-plans.");
        }

        var customerReference = CustomerReference(user.Id);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        if (customer.CustomerId is null)
        {
            return new SubscribeOperationResult(null, IsPending: true);
        }

        var claimId = SubscriptionClaimId(user.Id, plan.Handle);
        var claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            existing => existing.ClaimId == claimId,
            cancellationToken);
        var ownsClaim = false;

        if (claim is null)
        {
            var now = DateTimeOffset.UtcNow;
            claim = new MaxioSubscriptionClaim
            {
                ClaimId = claimId,
                UserId = user.Id,
                PlanHandle = plan.Handle,
                SubscriptionReference = SubscriptionReference(user.Id, plan.Handle),
                CustomerId = customer.CustomerId,
                Status = "Pending",
                PlanName = plan.Name,
                PriceInCents = plan.PriceInCents,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            _db.MaxioSubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                    existing => existing.ClaimId == claimId,
                    cancellationToken);
                if (claim is null)
                {
                    throw;
                }
            }
        }

        if (!ownsClaim)
        {
            return await ResolveExistingClaimAsync(claim!, plan, cancellationToken);
        }

        // A prior write may have reached Maxio before local persistence was lost.
        var priorSubscription = await FindSubscriptionByReferenceAsync(claim!.SubscriptionReference, cancellationToken);
        if (priorSubscription.LookupUnavailable)
        {
            return new SubscribeOperationResult(null, IsPending: true);
        }
        if (priorSubscription.Subscription is not null)
        {
            await RecordSubscriptionAsync(claim, priorSubscription.Subscription, plan, customer.CustomerId.Value, cancellationToken);
            return new SubscribeOperationResult(ToSubscribeResponse(claim, isExisting: true), IsPending: false);
        }

        var created = await CreateSubscriptionAsync(claim, plan, customer.CustomerId.Value, cancellationToken);
        if (created is null)
        {
            return new SubscribeOperationResult(null, IsPending: true);
        }

        await RecordSubscriptionAsync(claim, created, plan, customer.CustomerId.Value, cancellationToken);
        _logger.LogInformation(
            "Maxio subscription recorded; operation={Operation}; subscriptionId={SubscriptionId}; trace={TraceId}",
            "subscribe",
            claim.SubscriptionId,
            TraceId);

        return new SubscribeOperationResult(ToSubscribeResponse(claim, isExisting: false), IsPending: false);
    }

    private async Task<SubscribeOperationResult> ResolveExistingClaimAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanResponse plan,
        CancellationToken cancellationToken)
    {
        if (string.Equals(claim.Status, "Complete", StringComparison.Ordinal) && claim.SubscriptionId.HasValue)
        {
            return new SubscribeOperationResult(ToSubscribeResponse(claim, isExisting: true), IsPending: false);
        }

        var lookup = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference, cancellationToken);
        if (lookup.Subscription is null)
        {
            return new SubscribeOperationResult(null, IsPending: true);
        }

        await RecordSubscriptionAsync(claim, lookup.Subscription, plan, claim.CustomerId ?? 0, cancellationToken);
        return new SubscribeOperationResult(ToSubscribeResponse(claim, isExisting: true), IsPending: false);
    }

    private async Task<MySubscriptionsOperationResult> ListMySubscriptionsCoreAsync(CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        var mapping = await _db.MaxioCustomerMappings.SingleOrDefaultAsync(
            existing => existing.UserId == user.Id,
            cancellationToken);

        if (mapping is null)
        {
            var lookup = await FindCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
            if (lookup.LookupUnavailable)
            {
                throw new MaxioBillingException(502, "Billing provider unavailable", "Maxio could not confirm this account's subscriptions.");
            }
            if (lookup.Customer is null || !lookup.Customer.Id.HasValue)
            {
                return new MySubscriptionsOperationResult(new MySubscriptionsResponse([]), IsPending: false);
            }

            mapping = new MaxioCustomerMapping
            {
                UserId = user.Id,
                CustomerReference = CustomerReference(user.Id),
                CustomerId = lookup.Customer.Id,
                Status = "Ready",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerMappings.Add(mapping);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _db.Entry(mapping).State = EntityState.Detached;
                mapping = await _db.MaxioCustomerMappings.SingleOrDefaultAsync(
                    existing => existing.UserId == user.Id,
                    cancellationToken);
                if (mapping is null)
                {
                    throw;
                }
                if (!mapping.CustomerId.HasValue)
                {
                    await RecordCustomerAsync(mapping, lookup.Customer.Id.Value, cancellationToken);
                }
            }
        }
        else if (!mapping.CustomerId.HasValue)
        {
            var lookup = await FindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
            if (lookup.Customer?.Id is int customerId)
            {
                await RecordCustomerAsync(mapping, customerId, cancellationToken);
            }
            else
            {
                return new MySubscriptionsOperationResult(null, IsPending: true);
            }
        }

        var providerSubscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = mapping.CustomerId!.Value },
            cancellationToken: cancellationToken);

        var subscriptions = providerSubscriptions
            .Where(item => item.Subscription?.Id is not null)
            .Select(item => ToSubscriptionDetails(item.Subscription!))
            .ToArray();

        return new MySubscriptionsOperationResult(new MySubscriptionsResponse(subscriptions), IsPending: false);
    }

    private async Task<CustomerResolution> EnsureCustomerAsync(
        ApplicationUser user,
        string reference,
        CancellationToken cancellationToken)
    {
        var mapping = await _db.MaxioCustomerMappings.SingleOrDefaultAsync(
            existing => existing.UserId == user.Id,
            cancellationToken);
        var ownsClaim = false;

        if (mapping is null)
        {
            var now = DateTimeOffset.UtcNow;
            mapping = new MaxioCustomerMapping
            {
                UserId = user.Id,
                CustomerReference = reference,
                Status = "Pending",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _db.MaxioCustomerMappings.Add(mapping);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _db.Entry(mapping).State = EntityState.Detached;
                mapping = await _db.MaxioCustomerMappings.SingleOrDefaultAsync(
                    existing => existing.UserId == user.Id,
                    cancellationToken);
                if (mapping is null)
                {
                    throw;
                }
            }
        }

        if (mapping.CustomerId.HasValue)
        {
            return new CustomerResolution(mapping.CustomerId, IsPending: false);
        }

        // Reconcile before creating. This also repairs a local mapping lost after an earlier provider write.
        var lookup = await FindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
        if (lookup.Customer?.Id is int foundCustomerId)
        {
            await RecordCustomerAsync(mapping, foundCustomerId, cancellationToken);
            return new CustomerResolution(foundCustomerId, IsPending: false);
        }

        if (lookup.LookupUnavailable || !ownsClaim)
        {
            return new CustomerResolution(null, IsPending: true);
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            await RemoveCustomerClaimAsync(mapping, cancellationToken);
            throw new MaxioBillingException(422, "Account email required", "A verified eShop email address is required to create a billing account.");
        }

        var localPart = email.Split('@', 2)[0];
        var createRequest = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart,
                    LastName = "Shopper",
                    Email = email,
                    Reference = reference
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(
                createRequest,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
            if (response.Customer?.Id is int customerId)
            {
                await RecordCustomerAsync(mapping, customerId, cancellationToken);
                return new CustomerResolution(customerId, IsPending: false);
            }
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveCustomerClaimAsync(mapping, cancellationToken);
                _logger.LogWarning(
                    "Maxio rejected customer creation; status={StatusCode}; trace={TraceId}",
                    (int)exception.StatusCode,
                    TraceId);
                throw new MaxioBillingException(
                    (int)exception.StatusCode == 422 ? 422 : 502,
                    "Billing customer could not be created",
                    "Maxio rejected the customer details. Check the eShop account and retry.");
            }

            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (ResponseDeserializationException exception) when ((int)exception.StatusCode is >= 400 and < 500)
        {
            await RemoveCustomerClaimAsync(mapping, cancellationToken);
            throw new MaxioBillingException(422, "Billing customer could not be created", "Maxio rejected the customer details.");
        }
        catch (ResponseDeserializationException)
        {
            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (OperationCanceledException) when (!RequestWasCanceled)
        {
            _logger.LogWarning("Maxio customer create is pending reconciliation after the request budget expired; trace={TraceId}", TraceId);
            return new CustomerResolution(null, IsPending: true);
        }

        return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
    }

    private async Task<CustomerResolution> ReconcileCustomerWriteAsync(
        MaxioCustomerMapping mapping,
        CancellationToken cancellationToken)
    {
        var lookup = await FindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
        if (lookup.Customer?.Id is int customerId)
        {
            await RecordCustomerAsync(mapping, customerId, cancellationToken);
            return new CustomerResolution(customerId, IsPending: false);
        }

        _logger.LogWarning(
            "Maxio customer create outcome remains pending; trace={TraceId}",
            TraceId);
        return new CustomerResolution(null, IsPending: true);
    }

    private async Task<Subscription?> CreateSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanResponse plan,
        int customerId,
        CancellationToken cancellationToken)
    {
        var site = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        var collectionMethod = GetNoCardCollectionMethod(site.Site);
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    Reference = claim.SubscriptionReference,
                    PaymentCollectionMethod = collectionMethod
                }
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
            if (response.Subscription?.Id is not null)
            {
                return response.Subscription;
            }
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveSubscriptionClaimAsync(claim, cancellationToken);
                _logger.LogWarning(
                    "Maxio rejected subscription creation; status={StatusCode}; trace={TraceId}",
                    (int)exception.StatusCode,
                    TraceId);
                throw new MaxioBillingException(
                    (int)exception.StatusCode == 422 ? 422 : 502,
                    "Subscription could not be created",
                    "Maxio rejected the subscription request. Confirm the plan is still available and retry.");
            }

            return await ReconcileSubscriptionWriteAsync(claim, cancellationToken);
        }
        catch (ResponseDeserializationException exception) when ((int)exception.StatusCode is >= 400 and < 500)
        {
            await RemoveSubscriptionClaimAsync(claim, cancellationToken);
            throw new MaxioBillingException(422, "Subscription could not be created", "Maxio rejected the subscription request.");
        }
        catch (ResponseDeserializationException)
        {
            return await ReconcileSubscriptionWriteAsync(claim, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileSubscriptionWriteAsync(claim, cancellationToken);
        }
        catch (OperationCanceledException) when (!RequestWasCanceled)
        {
            _logger.LogWarning("Maxio subscription create is pending reconciliation after the request budget expired; trace={TraceId}", TraceId);
            return null;
        }

        return await ReconcileSubscriptionWriteAsync(claim, cancellationToken);
    }

    private async Task<Subscription?> ReconcileSubscriptionWriteAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        var lookup = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference, cancellationToken);
        return lookup.Subscription;
    }

    private async Task<CustomerLookup> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer?.Id is not null
                ? new CustomerLookup(response.Customer, LookupUnavailable: false)
                : new CustomerLookup(null, LookupUnavailable: true);
        }
        catch (ApiException<RawError> exception) when ((int)exception.StatusCode == 404)
        {
            return new CustomerLookup(null, LookupUnavailable: false);
        }
        catch (SdkException exception)
        {
            _logger.LogWarning(
                "Maxio customer lookup failed; status={StatusCode}; trace={TraceId}",
                exception is ApiException apiException ? (int)apiException.StatusCode : null,
                TraceId);
            return new CustomerLookup(null, LookupUnavailable: true);
        }
    }

    private async Task<SubscriptionLookup> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription?.Id is not null
                ? new SubscriptionLookup(response.Subscription, LookupUnavailable: false)
                : new SubscriptionLookup(null, LookupUnavailable: true);
        }
        catch (ApiException<FindSubscriptionError> exception) when ((int)exception.StatusCode == 404)
        {
            return new SubscriptionLookup(null, LookupUnavailable: false);
        }
        catch (SdkException exception)
        {
            _logger.LogWarning(
                "Maxio subscription lookup failed; status={StatusCode}; trace={TraceId}",
                exception is ApiException apiException ? (int)apiException.StatusCode : null,
                TraceId);
            return new SubscriptionLookup(null, LookupUnavailable: true);
        }
    }

    private async Task RecordCustomerAsync(
        MaxioCustomerMapping mapping,
        int customerId,
        CancellationToken cancellationToken)
    {
        mapping.CustomerId = customerId;
        mapping.Status = "Ready";
        mapping.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        Subscription subscription,
        SubscriptionPlanResponse plan,
        int customerId,
        CancellationToken cancellationToken)
    {
        claim.CustomerId = customerId;
        claim.SubscriptionId = subscription.Id;
        claim.Status = "Complete";
        claim.PlanName = subscription.Product?.Name ?? plan.Name;
        claim.PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? plan.PriceInCents;
        claim.Interval = subscription.Product?.Interval ?? plan.Interval;
        claim.IntervalUnit = subscription.Product?.IntervalUnit?.Value ?? plan.IntervalUnit;
        claim.SubscriptionState = subscription.State?.Value;
        claim.NextBillingDate = subscription.CurrentPeriodEndsAt;
        claim.NextAssessmentAt = subscription.NextAssessmentAt;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerMapping mapping, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerMappings.Remove(mapping);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReconcilePendingCoreAsync(CancellationToken cancellationToken)
    {
        const int MaxRowsPerPass = 2;
        var processed = 0;
        var pendingCustomers = await _db.MaxioCustomerMappings
            .Where(mapping => mapping.CustomerId == null)
            .OrderBy(mapping => mapping.UpdatedAtUtc)
            .Take(MaxRowsPerPass)
            .ToListAsync(cancellationToken);

        foreach (var mapping in pendingCustomers)
        {
            var lookup = await FindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
            if (lookup.Customer?.Id is int customerId)
            {
                await RecordCustomerAsync(mapping, customerId, cancellationToken);
            }
            processed++;
        }

        var remaining = MaxRowsPerPass - processed;
        if (remaining <= 0)
        {
            return;
        }

        var pendingSubscriptions = await _db.MaxioSubscriptionClaims
            .Where(claim => claim.Status == "Pending")
            .OrderBy(claim => claim.UpdatedAtUtc)
            .Take(remaining)
            .ToListAsync(cancellationToken);

        foreach (var claim in pendingSubscriptions)
        {
            var lookup = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference, cancellationToken);
            if (lookup.Subscription is null)
            {
                continue;
            }

            var customerId = claim.CustomerId ?? await _db.MaxioCustomerMappings
                .Where(mapping => mapping.UserId == claim.UserId)
                .Select(mapping => mapping.CustomerId)
                .SingleOrDefaultAsync(cancellationToken);
            if (customerId is null)
            {
                continue;
            }

            var fallbackPlan = new SubscriptionPlanResponse(
                claim.PlanHandle,
                claim.PlanName ?? claim.PlanHandle,
                Description: null,
                claim.PriceInCents,
                claim.Interval,
                claim.IntervalUnit,
                PaymentMethodRequired: null,
                Taxable: null);
            await RecordSubscriptionAsync(claim, lookup.Subscription, fallbackPlan, customerId.Value, cancellationToken);
        }
    }

    private async Task<ApplicationUser> GetCurrentUserAsync()
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        var userId = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new MaxioBillingException(401, "Authentication required", "Sign in again to use subscription billing.");
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new MaxioBillingException(401, "Authentication required", "The authenticated eShop account is no longer available.");
        }

        return user;
    }

    private static SubscriptionPlanResponse ToPlanResponse(Product product) =>
        new(
            product.Handle!,
            product.Name!,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit?.Value,
            product.RequireCreditCard,
            product.Taxable);

    private static CollectionMethod GetNoCardCollectionMethod(Site site)
    {
        if (site.RelationshipInvoicingEnabled is true ||
            (site.RelationshipInvoicingEnabled is null && string.Equals(
                site.DefaultPaymentCollectionMethod,
                CollectionMethod.Remittance.Value,
                StringComparison.OrdinalIgnoreCase)))
        {
            return CollectionMethod.Remittance;
        }

        if (site.RelationshipInvoicingEnabled is false ||
            (site.RelationshipInvoicingEnabled is null && string.Equals(
                site.DefaultPaymentCollectionMethod,
                CollectionMethod.Invoice.Value,
                StringComparison.OrdinalIgnoreCase)))
        {
            return CollectionMethod.Invoice;
        }

        throw new MaxioBillingException(
            503,
            "Subscription billing configuration unavailable",
            "Maxio did not report a supported invoice collection mode for this site.");
    }

    private static SubscriptionDetailsResponse ToSubscriptionDetails(Subscription subscription)
    {
        var product = subscription.Product;
        return new SubscriptionDetailsResponse(
            subscription.Id!.Value,
            product?.Handle ?? string.Empty,
            product?.Name ?? string.Empty,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            product?.Interval,
            product?.IntervalUnit?.Value,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt);
    }

    private static SubscribeToPlanResponse ToSubscribeResponse(MaxioSubscriptionClaim claim, bool isExisting) =>
        new(
            claim.SubscriptionId,
            claim.PlanHandle,
            claim.PlanName ?? claim.PlanHandle,
            claim.PriceInCents,
            claim.Interval,
            claim.IntervalUnit,
            claim.SubscriptionState,
            claim.NextBillingDate,
            claim.NextAssessmentAt,
            isExisting);

    private void LogProviderFailure(string operation, string category, int? statusCode) =>
        _logger.LogWarning(
            "Maxio billing operation failed; operation={Operation}; category={Category}; status={StatusCode}; trace={TraceId}",
            operation,
            category,
            statusCode,
            TraceId);

    private string? TraceId => _httpContextAccessor.HttpContext?.TraceIdentifier;

    private bool RequestWasCanceled => _httpContextAccessor.HttpContext?.RequestAborted.IsCancellationRequested == true;

    private static string CustomerReference(string userId) => $"eshop-{Hash(userId)}";

    private static string SubscriptionClaimId(string userId, string planHandle) =>
        Hash($"{userId}\n{planHandle.ToUpperInvariant()}");

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-sub-{SubscriptionClaimId(userId, planHandle)}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record CustomerResolution(int? CustomerId, bool IsPending);

    private sealed record CustomerLookup(Customer? Customer, bool LookupUnavailable);

    private sealed record SubscriptionLookup(Subscription? Subscription, bool LookupUnavailable);
}
