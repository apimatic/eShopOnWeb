using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private const int PageSize = 200;
    private const int MaximumPlanPages = 50;
    private const int ReconciliationBatchSize = 20;
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _dbContext;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingService> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _dbContext = dbContext;
        _settings = settings.Value;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public Task<SubscriptionPlanListResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        return WithBudgetAsync(
            async token => (await GetPlansCoreAsync(token)).Response,
            cancellationToken);
    }

    public Task<SubscriptionSubscribeResult> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken)
    {
        return WithBudgetAsync(
            budgetToken => SubscribeCoreAsync(user, productHandle, budgetToken, cancellationToken),
            cancellationToken);
    }

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        return WithBudgetAsync(token => GetMySubscriptionsCoreAsync(userId, token), cancellationToken);
    }

    public async Task ReconcilePendingAsync(CancellationToken cancellationToken)
    {
        await WithBudgetAsync(async token =>
        {
            var pendingCustomers = await _dbContext.MaxioCustomerLinks
                .Where(link => link.CustomerId == null)
                .OrderBy(link => link.CreatedAtUtc)
                .Take(ReconciliationBatchSize)
                .ToListAsync(token);

            foreach (var link in pendingCustomers)
            {
                try
                {
                    await ReconcileCustomerLinkAsync(link, token);
                }
                catch (MaxioBillingException exception)
                {
                    LogReconciliationFailure("customer", link.CustomerReference, exception.StatusCode);
                }
            }

            var pendingSubscriptions = await _dbContext.MaxioSubscriptionLinks
                .Where(link => link.SubscriptionId == null)
                .OrderBy(link => link.CreatedAtUtc)
                .Take(ReconciliationBatchSize)
                .ToListAsync(token);

            foreach (var link in pendingSubscriptions)
            {
                try
                {
                    await ReconcileSubscriptionLinkAsync(link, token);
                }
                catch (MaxioBillingException exception)
                {
                    LogReconciliationFailure("subscription", link.SubscriptionReference, exception.StatusCode);
                }
            }

            return true;
        }, cancellationToken);
    }

    private async Task<PlanCatalog> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var site = await ReadMaxioAsync(
            token => _client.Sites.ReadSite(cancellationToken: token),
            "read site currency",
            cancellationToken);
        var currency = site.Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new MaxioBillingException(StatusCodes.Status502BadGateway,
                "The billing provider did not return a site currency.");
        }

        var products = new List<ProductResponse>();
        var isPartial = false;
        for (var page = 1; page <= MaximumPlanPages; page++)
        {
            var pageProducts = await ReadMaxioAsync(
                token => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                "list subscription plans",
                cancellationToken);

            products.AddRange(pageProducts);
            if (pageProducts.Count < PageSize)
            {
                break;
            }

            if (page == MaximumPlanPages)
            {
                isPartial = true;
            }
        }

        var response = new SubscriptionPlanListResponse { IsPartial = isPartial };
        foreach (var result in products)
        {
            var product = result?.Product;
            if (product is null || string.IsNullOrWhiteSpace(product.Handle) ||
                product.RequireCreditCard == true)
            {
                continue;
            }

            response.Plans.Add(new SubscriptionPlan
            {
                Handle = product.Handle,
                Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Price = ToPrice(product.PriceInCents),
                Currency = currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit?.Value
            });
        }

        return new PlanCatalog(response, site.Site!);
    }

    private async Task<SubscriptionSubscribeResult> SubscribeCoreAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken budgetToken,
        CancellationToken callerToken)
    {
        if (string.IsNullOrWhiteSpace(user.Id) || string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioBillingException(StatusCodes.Status422UnprocessableEntity,
                "The account needs a valid email address before it can subscribe.");
        }

        var normalizedHandle = productHandle.Trim();
        var catalog = await GetPlansCoreAsync(budgetToken);
        var plan = catalog.Response.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, normalizedHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.Response.IsPartial)
            {
                throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable,
                    "The plan catalog is incomplete. Retry the subscription request shortly.");
            }

            throw new MaxioBillingException(StatusCodes.Status400BadRequest,
                "The selected plan is not available.");
        }

        if (plan.Handle.Length > 200)
        {
            throw new MaxioBillingException(StatusCodes.Status400BadRequest,
                "The selected plan handle is not supported.");
        }

        var customerId = await EnsureCustomerAsync(user, budgetToken, callerToken);
        if (customerId is null)
        {
            return new SubscriptionSubscribeResult(PendingSubscription(plan), true);
        }

        var (subscriptionLink, isNewClaim) = await ClaimSubscriptionAsync(user.Id, plan.Handle, budgetToken);
        if (!isNewClaim)
        {
            if (subscriptionLink.SubscriptionId is int existingSubscriptionId)
            {
                var existing = await ReadSubscriptionByIdAsync(existingSubscriptionId, budgetToken);
                if (existing?.Subscription is not null)
                {
                    return new SubscriptionSubscribeResult(ToSummary(existing.Subscription, plan), false);
                }
            }

            var existingByReference = await TryFindSubscriptionAsync(subscriptionLink.SubscriptionReference, budgetToken);
            if (existingByReference?.Subscription is not null)
            {
                await SaveSubscriptionIdAsync(subscriptionLink, existingByReference.Subscription.Id, budgetToken);
                if (existingByReference.Subscription.Id is not null)
                {
                    return new SubscriptionSubscribeResult(ToSummary(existingByReference.Subscription, plan), false);
                }

                return new SubscriptionSubscribeResult(PendingSubscription(plan), true);
            }

            return new SubscriptionSubscribeResult(PendingSubscription(plan), true);
        }

        try
        {
            var alreadyCreated = await TryFindSubscriptionAsync(subscriptionLink.SubscriptionReference, budgetToken);
            if (alreadyCreated?.Subscription is not null)
            {
                await SaveSubscriptionIdAsync(subscriptionLink, alreadyCreated.Subscription.Id, budgetToken);
                return alreadyCreated.Subscription.Id is not null
                    ? new SubscriptionSubscribeResult(ToSummary(alreadyCreated.Subscription, plan), false)
                    : new SubscriptionSubscribeResult(PendingSubscription(plan), true);
            }
        }
        catch (MaxioBillingException)
        {
            await RemoveSubscriptionClaimAsync(subscriptionLink, budgetToken);
            throw;
        }

        SubscriptionResponse? created;
        try
        {
            created = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = plan.Handle,
                            PaymentCollectionMethod = GetNoCardCollectionMethod(catalog.Site),
                            Reference = subscriptionLink.SubscriptionReference
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: budgetToken);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            if (IsDefinitiveRejection(exception.StatusCode))
            {
                await RemoveSubscriptionClaimAsync(subscriptionLink, budgetToken);
                throw MapWriteRejection("create subscription", exception.StatusCode, exception);
            }

            LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference,
                (int)exception.StatusCode);
            return await ReconcileSubscriptionOrPendingAsync(subscriptionLink, plan, budgetToken);
        }
        catch (ResponseDeserializationException exception)
        {
            if (IsDefinitiveRejection(exception.StatusCode))
            {
                await RemoveSubscriptionClaimAsync(subscriptionLink, budgetToken);
                throw MapWriteRejection("create subscription", exception.StatusCode, exception);
            }

            LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference,
                (int)exception.StatusCode);
            return await ReconcileSubscriptionOrPendingAsync(subscriptionLink, plan, budgetToken);
        }
        catch (AuthSchemeException exception)
        {
            await RemoveSubscriptionClaimAsync(subscriptionLink, budgetToken);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway,
                "The billing provider is unavailable.", exception);
        }
        catch (SdkConnectionException)
        {
            LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference, null);
            return await ReconcileSubscriptionOrPendingAsync(subscriptionLink, plan, budgetToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference, null);
            return new SubscriptionSubscribeResult(PendingSubscription(plan), true);
        }
        catch (SdkException)
        {
            LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference, null);
            return await ReconcileSubscriptionOrPendingAsync(subscriptionLink, plan, budgetToken);
        }

        if (created.Subscription?.Id is int subscriptionId)
        {
            await SaveSubscriptionIdAsync(subscriptionLink, subscriptionId, budgetToken);
            return new SubscriptionSubscribeResult(ToSummary(created.Subscription, plan), false);
        }

        LogAmbiguousWrite("subscription", subscriptionLink.SubscriptionReference, null);
        return await ReconcileSubscriptionOrPendingAsync(subscriptionLink, plan, budgetToken);
    }

    private async Task<int?> EnsureCustomerAsync(
        ApplicationUser user,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        var customerReference = CustomerReference(user.Id);
        var link = await _dbContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(candidate => candidate.UserId == user.Id, cancellationToken);
        var isNewClaim = link is null;

        if (isNewClaim)
        {
            link = new MaxioCustomerLink
            {
                UserId = user.Id,
                CustomerReference = customerReference,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _dbContext.MaxioCustomerLinks.Add(link);
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(link).State = EntityState.Detached;
                link = await _dbContext.MaxioCustomerLinks
                    .SingleOrDefaultAsync(candidate => candidate.UserId == user.Id, cancellationToken);
                if (link is null)
                {
                    throw;
                }

                isNewClaim = false;
            }
        }

        if (link!.CustomerId is int currentCustomerId)
        {
            return currentCustomerId;
        }

        CustomerResponse? existingCustomer;
        try
        {
            existingCustomer = await TryReadCustomerByReferenceAsync(link.CustomerReference, cancellationToken);
        }
        catch (MaxioBillingException)
        {
            if (isNewClaim)
            {
                await RemoveCustomerClaimAsync(link, cancellationToken);
            }

            throw;
        }

        if (existingCustomer?.Customer?.Id is int foundCustomerId)
        {
            link.CustomerId = foundCustomerId;
            await _dbContext.SaveChangesAsync(cancellationToken);
            return foundCustomerId;
        }

        if (existingCustomer?.Customer is not null)
        {
            return null;
        }

        if (!isNewClaim)
        {
            return null;
        }

        var email = user.Email!;
        var name = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Shopper";
        }

        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = name,
                            LastName = "Shopper",
                            Email = email,
                            Reference = link.CustomerReference
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            if (created.Customer?.Id is int createdCustomerId)
            {
                link.CustomerId = createdCustomerId;
                await _dbContext.SaveChangesAsync(cancellationToken);
                return createdCustomerId;
            }
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            if (IsDefinitiveRejection(exception.StatusCode))
            {
                await RemoveCustomerClaimAsync(link, cancellationToken);
                throw MapWriteRejection("create customer", exception.StatusCode, exception);
            }

            LogAmbiguousWrite("customer", link.CustomerReference, (int)exception.StatusCode);
            return await ReconcileCustomerOrPendingAsync(link, cancellationToken);
        }
        catch (ResponseDeserializationException exception)
        {
            if (IsDefinitiveRejection(exception.StatusCode))
            {
                await RemoveCustomerClaimAsync(link, cancellationToken);
                throw MapWriteRejection("create customer", exception.StatusCode, exception);
            }

            LogAmbiguousWrite("customer", link.CustomerReference, (int)exception.StatusCode);
            return await ReconcileCustomerOrPendingAsync(link, cancellationToken);
        }
        catch (AuthSchemeException exception)
        {
            await RemoveCustomerClaimAsync(link, cancellationToken);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway,
                "The billing provider is unavailable.", exception);
        }
        catch (SdkConnectionException)
        {
            LogAmbiguousWrite("customer", link.CustomerReference, null);
            return await ReconcileCustomerOrPendingAsync(link, cancellationToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            LogAmbiguousWrite("customer", link.CustomerReference, null);
            return null;
        }
        catch (SdkException)
        {
            LogAmbiguousWrite("customer", link.CustomerReference, null);
            return await ReconcileCustomerOrPendingAsync(link, cancellationToken);
        }

        LogAmbiguousWrite("customer", link.CustomerReference, null);
        return await ReconcileCustomerOrPendingAsync(link, cancellationToken);
    }

    private async Task<(MaxioSubscriptionLink Link, bool IsNewClaim)> ClaimSubscriptionAsync(
        string userId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        var claimKey = SubscriptionClaimKey(userId, productHandle);
        var existing = await _dbContext.MaxioSubscriptionLinks
            .SingleOrDefaultAsync(link => link.ClaimKey == claimKey, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var link = new MaxioSubscriptionLink
        {
            ClaimKey = claimKey,
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = SubscriptionReference(claimKey),
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _dbContext.MaxioSubscriptionLinks.Add(link);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(link).State = EntityState.Detached;
            existing = await _dbContext.MaxioSubscriptionLinks
                .SingleOrDefaultAsync(candidate => candidate.ClaimKey == claimKey, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<CustomerResponse?> TryReadCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> exception)
            when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            throw MapSdkFailure("read customer by reference", exception);
        }
    }

    private async Task<SubscriptionResponse?> TryFindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> exception)
            when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            throw MapSdkFailure("find subscription by reference", exception);
        }
    }

    private async Task<SubscriptionResponse?> ReadSubscriptionByIdAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> exception)
            when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            throw MapSdkFailure("read subscription", exception);
        }
    }

    private async Task<SubscriptionSubscribeResult> ReconcileSubscriptionOrPendingAsync(
        MaxioSubscriptionLink link,
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var response = await TryReconcileSubscriptionAsync(link, cancellationToken);
        return response?.Subscription?.Id is not null
            ? new SubscriptionSubscribeResult(ToSummary(response.Subscription, plan), false)
            : new SubscriptionSubscribeResult(PendingSubscription(plan), true);
    }

    private async Task<SubscriptionResponse?> TryReconcileSubscriptionAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await TryFindSubscriptionAsync(link.SubscriptionReference, cancellationToken);
            if (response?.Subscription?.Id is int id)
            {
                await SaveSubscriptionIdAsync(link, id, cancellationToken);
            }

            return response;
        }
        catch (MaxioBillingException exception)
        {
            LogReconciliationFailure("subscription", link.SubscriptionReference, exception.StatusCode);
            return null;
        }
    }

    private async Task<int?> ReconcileCustomerOrPendingAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await TryReadCustomerByReferenceAsync(link.CustomerReference, cancellationToken);
            if (response?.Customer?.Id is int id)
            {
                link.CustomerId = id;
                await _dbContext.SaveChangesAsync(cancellationToken);
                return id;
            }
        }
        catch (MaxioBillingException exception)
        {
            LogReconciliationFailure("customer", link.CustomerReference, exception.StatusCode);
        }

        return null;
    }

    private async Task ReconcileCustomerLinkAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        var response = await TryReadCustomerByReferenceAsync(link.CustomerReference, cancellationToken);
        if (response?.Customer?.Id is int id)
        {
            link.CustomerId = id;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReconcileSubscriptionLinkAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        var response = await TryFindSubscriptionAsync(link.SubscriptionReference, cancellationToken);
        if (response?.Subscription?.Id is int id)
        {
            await SaveSubscriptionIdAsync(link, id, cancellationToken);
        }
    }

    private async Task SaveSubscriptionIdAsync(
        MaxioSubscriptionLink link,
        int? subscriptionId,
        CancellationToken cancellationToken)
    {
        if (subscriptionId is int id)
        {
            link.SubscriptionId = id;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RemoveCustomerClaimAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        _dbContext.MaxioCustomerLinks.Remove(link);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSubscriptionClaimAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        _dbContext.MaxioSubscriptionLinks.Remove(link);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var response = new MySubscriptionsResponse();
        var customerLink = await _dbContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (customerLink is null)
        {
            return response;
        }

        if (customerLink.CustomerId is not int customerId)
        {
            customerId = await ReconcileCustomerOrPendingAsync(customerLink, cancellationToken) ?? 0;
            if (customerId == 0)
            {
                response.IsPending = true;
                return response;
            }
        }

        var subscriptions = await ReadMaxioAsync(
            token => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token),
            "list customer subscriptions",
            cancellationToken);

        foreach (var item in subscriptions)
        {
            if (item?.Subscription is not null)
            {
                response.Subscriptions.Add(ToSummary(item.Subscription, null));
            }
        }

        return response;
    }

    private async Task<T> ReadMaxioAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        string operationName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation(cancellationToken);
        }
        catch (SdkException exception)
        {
            throw MapSdkFailure(operationName, exception);
        }
    }

    private MaxioBillingException MapSdkFailure(string operation, SdkException exception)
    {
        if (exception is ApiException apiException)
        {
            var statusCode = MapProviderStatus(apiException.StatusCode);
            _logger.LogWarning(
                "Maxio {Operation} returned HTTP {ProviderStatus}. Trace {TraceId}.",
                operation,
                (int)apiException.StatusCode,
                TraceId);
            return new MaxioBillingException(statusCode,
                statusCode == StatusCodes.Status503ServiceUnavailable
                    ? "The billing provider is temporarily unavailable."
                    : "The billing provider could not complete the request.", exception);
        }

        var mappedStatus = exception is SdkTimeoutException
            ? StatusCodes.Status504GatewayTimeout
            : StatusCodes.Status502BadGateway;
        _logger.LogWarning(
            "Maxio {Operation} failed before a usable response. Trace {TraceId}.",
            operation,
            TraceId);
        return new MaxioBillingException(mappedStatus,
            mappedStatus == StatusCodes.Status504GatewayTimeout
                ? "The billing provider did not respond in time."
                : "The billing provider is unavailable.", exception);
    }

    private static int MapProviderStatus(HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return StatusCodes.Status502BadGateway;
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return StatusCodes.Status503ServiceUnavailable;
        }

        return numericStatus is >= 400 and < 500
            ? numericStatus
            : StatusCodes.Status502BadGateway;
    }

    private static bool IsDefinitiveRejection(HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        return numericStatus is >= 400 and < 500;
    }

    private static MaxioBillingException MapWriteRejection(
        string operation,
        HttpStatusCode statusCode,
        Exception exception)
    {
        var mappedStatus = MapProviderStatus(statusCode);
        var message = mappedStatus switch
        {
            StatusCodes.Status502BadGateway => "The billing provider is unavailable.",
            StatusCodes.Status503ServiceUnavailable => "The billing provider is temporarily unavailable.",
            _ => operation == "create customer"
                ? "The billing provider rejected the customer details."
                : "The billing provider rejected the subscription request."
        };

        return new MaxioBillingException(mappedStatus, message, exception);
    }

    private async Task<T> WithBudgetAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(OperationBudget);
        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new MaxioBillingException(StatusCodes.Status504GatewayTimeout,
                "The billing request timed out. Retry to check the subscription status.");
        }
    }

    private SubscriptionSummary PendingSubscription(SubscriptionPlan plan)
    {
        return new SubscriptionSummary
        {
            PlanHandle = plan.Handle,
            PlanName = plan.Name,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Currency = plan.Currency,
            State = "pending_confirmation"
        };
    }

    private static SubscriptionSummary ToSummary(Subscription subscription, SubscriptionPlan? fallbackPlan)
    {
        var priceInCents = subscription.ProductPriceInCents ?? fallbackPlan?.PriceInCents;
        return new SubscriptionSummary
        {
            SubscriptionId = subscription.Id,
            PlanHandle = subscription.Product?.Handle ?? fallbackPlan?.Handle,
            PlanName = subscription.Product?.Name ?? fallbackPlan?.Name,
            PriceInCents = priceInCents,
            Price = ToPrice(priceInCents),
            Currency = subscription.Currency ?? fallbackPlan?.Currency,
            State = subscription.State?.Value,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt
        };
    }

    private static CollectionMethod GetNoCardCollectionMethod(Site site)
    {
        return site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
    }

    private static decimal? ToPrice(long? priceInCents)
    {
        return priceInCents is long cents ? cents / 100m : null;
    }

    private static string CustomerReference(string userId)
    {
        return "eshop-user-" + Sha256(userId);
    }

    private static string SubscriptionClaimKey(string userId, string productHandle)
    {
        return Sha256($"{userId}\n{productHandle}");
    }

    private static string SubscriptionReference(string claimKey)
    {
        return "eshop-sub-" + claimKey;
    }

    private static string Sha256(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private string TraceId => _httpContextAccessor.HttpContext?.TraceIdentifier ?? "background";

    private void LogAmbiguousWrite(string kind, string reference, int? statusCode)
    {
        _logger.LogWarning(
            "Maxio {ResourceKind} write outcome is unresolved. Reference {Reference}; provider status {ProviderStatus}; trace {TraceId}.",
            kind,
            reference,
            statusCode,
            TraceId);
    }

    private void LogReconciliationFailure(string kind, string reference, int statusCode)
    {
        _logger.LogWarning(
            "Maxio {ResourceKind} reconciliation lookup failed with HTTP {ProviderStatus}. Reference {Reference}; trace {TraceId}.",
            kind,
            statusCode,
            reference,
            TraceId);
    }

    private sealed record PlanCatalog(SubscriptionPlanListResponse Response, Site Site);
}
