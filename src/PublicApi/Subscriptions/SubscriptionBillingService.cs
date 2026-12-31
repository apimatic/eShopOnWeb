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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBillingService
{
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private static readonly int ProductsPerPage = 200;
    private static readonly int ProductPageLimit = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            return await ListPlansCoreAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(StatusCodes.GatewayTimeout,
                "Maxio did not respond before the request deadline.");
        }
    }

    private async Task<SubscriptionPlansResponse> ListPlansCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var plans = new List<SubscriptionPlanDto>();
            var isTruncated = false;

            for (var page = 1; page <= ProductPageLimit; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        IncludeArchived = false,
                        Page = page,
                        PerPage = ProductsPerPage
                    },
                    cancellationToken: cancellationToken);

                foreach (var item in products)
                {
                    var product = item.Product;
                    if (product is null || string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name))
                    {
                        continue;
                    }

                    plans.Add(new SubscriptionPlanDto(
                        product.Handle,
                        product.Name,
                        product.PriceInCents,
                        product.Interval,
                        product.IntervalUnit?.Value));
                }

                if (products.Count < ProductsPerPage)
                {
                    break;
                }

                if (page == ProductPageLimit && products.Count > 0)
                {
                    isTruncated = true;
                }
            }

            return new SubscriptionPlansResponse(plans, isTruncated);
        }
        catch (SdkException exception)
        {
            LogProviderFailure("list products", exception);
            throw new SubscriptionBillingException(StatusCodes.ServiceUnavailable,
                "Subscription plans are temporarily unavailable.");
        }
    }

    public async Task<SubscribeResponse> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        cancellationToken = budget.Token;
        var plans = await ListPlansCoreAsync(cancellationToken);
        var plan = plans.Plans.FirstOrDefault(item =>
            string.Equals(item.Handle, productHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (plans.IsTruncated)
            {
                throw new SubscriptionBillingException(StatusCodes.ServiceUnavailable,
                    "The subscription catalog is incomplete. Try again shortly.");
            }

            throw new SubscriptionBillingException(StatusCodes.BadRequest,
                "The requested subscription plan is not available.");
        }

        var userId = user.Id;
        var customerReference = CustomerReference(user);
        var subscriptionReference = SubscriptionReference(customerReference, productHandle);

        var (customerLink, ownsCustomerClaim) = await AcquireCustomerClaimAsync(
            userId, customerReference, cancellationToken);
        var (subscriptionClaim, ownsSubscriptionClaim) = await AcquireSubscriptionClaimAsync(
            userId, productHandle, subscriptionReference, cancellationToken);

        try
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing?.Id is int existingId)
            {
                subscriptionClaim.MaxioSubscriptionId = existingId;
                await SaveAsync(cancellationToken);
                return new SubscribeResponse(MapSubscription(existing, productHandle), false, true);
            }
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }

        if (subscriptionClaim.MaxioSubscriptionId.HasValue)
        {
            throw new SubscriptionBillingException(StatusCodes.Conflict,
                "The existing subscription reference could not be found in Maxio.");
        }

        if (!ownsSubscriptionClaim)
        {
            ownsSubscriptionClaim = await TryTakeSubscriptionLeaseAsync(subscriptionClaim, cancellationToken);
            if (!ownsSubscriptionClaim)
            {
                return new SubscribeResponse(null, true, false);
            }
        }

        var customerId = await EnsureCustomerAsync(user, customerLink, ownsCustomerClaim, cancellationToken);
        if (!customerId.HasValue)
        {
            return new SubscribeResponse(null, true, false);
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId.Value,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Subscription?.Id is not int subscriptionId)
            {
                return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                    subscriptionClaim, productHandle, cancellationToken);
            }

            subscriptionClaim.MaxioSubscriptionId = subscriptionId;
            await SaveAsync(cancellationToken);
            return new SubscribeResponse(MapSubscription(response.Subscription, productHandle), false, false);
        }
        catch (ApiException<CreateSubscriptionError> exception)
            when (exception.Error.TryGetErrorListResponseModel(out _))
        {
            await ReleaseSubscriptionClaimAsync(subscriptionClaim);
            var category = exception.Error.TryGetErrorListResponseModel(out var errorList)
                ? ClassifySubscriptionValidation(errorList.Errors)
                : "unknown";
            _logger.LogWarning(
                "Maxio create subscription was rejected. Provider status: {StatusCode}; validation category: {ValidationCategory}.",
                (int)exception.StatusCode, category);
            throw new SubscriptionBillingException(StatusCodes.UnprocessableEntity,
                "Maxio rejected the subscription request.");
        }
        catch (ApiException exception) when (IsDefinitiveClientRejection(exception.StatusCode))
        {
            await ReleaseSubscriptionClaimAsync(subscriptionClaim);
            LogProviderFailure("create subscription rejected", exception);
            throw new SubscriptionBillingException(StatusCodes.BadRequest,
                "Maxio rejected the subscription request.");
        }
        catch (SdkException exception)
        {
            LogProviderFailure("create subscription outcome unknown", exception);
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                subscriptionClaim, productHandle, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                subscriptionClaim, productHandle, cancellationToken);
        }
    }

    public async Task<MySubscriptionsResponse> ListMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        cancellationToken = budget.Token;
        var reference = CustomerReference(user);
        var link = await _db.Set<MaxioCustomerLink>().SingleOrDefaultAsync(
            row => row.UserId == user.Id, cancellationToken);

        int? customerId = link?.MaxioCustomerId;
        if (!customerId.HasValue)
        {
            var customer = await FindCustomerAsync(reference, cancellationToken);
            if (customer?.Id is not int resolvedCustomerId)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
            }

            customerId = resolvedCustomerId;
            if (link is null)
            {
                link = new MaxioCustomerLink
                {
                    UserId = user.Id,
                    Reference = reference,
                    MaxioCustomerId = customerId,
                    LeaseUntilUtc = DateTimeOffset.UtcNow,
                    Version = 0
                };
                _db.Add(link);
                try
                {
                    await SaveAsync(cancellationToken);
                }
                catch (Exception exception) when (IsClaimConflict(exception))
                {
                    _db.Entry(link).State = EntityState.Detached;
                }
            }
            else
            {
                link.MaxioCustomerId = customerId;
                await SaveAsync(cancellationToken);
            }
        }

        try
        {
            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: cancellationToken);

            return new MySubscriptionsResponse(subscriptions
                .Where(item => item.Subscription is not null)
                .Select(item => MapSubscription(item.Subscription!, null))
                .ToArray());
        }
        catch (SdkException exception)
        {
            LogProviderFailure("list customer subscriptions", exception);
            throw new SubscriptionBillingException(StatusCodes.ServiceUnavailable,
                "Your subscriptions are temporarily unavailable.");
        }
    }

    private async Task<int?> EnsureCustomerAsync(
        ApplicationUser user,
        MaxioCustomerLink link,
        bool ownsClaim,
        CancellationToken cancellationToken)
    {
        if (link.MaxioCustomerId is int currentId)
        {
            return currentId;
        }

        var existing = await FindCustomerAsync(link.Reference, cancellationToken);
        if (existing?.Id is int existingId)
        {
            link.MaxioCustomerId = existingId;
            await SaveAsync(cancellationToken);
            return existingId;
        }

        if (!ownsClaim)
        {
            ownsClaim = await TryTakeCustomerLeaseAsync(link, cancellationToken);
            if (!ownsClaim)
            {
                return null;
            }
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            await ReleaseCustomerClaimAsync(link);
            throw new SubscriptionBillingException(StatusCodes.UnprocessableEntity,
                "A valid email address is required to create a Maxio customer.");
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
                            FirstName = string.IsNullOrWhiteSpace(user.FirstName) ? "eShop" : user.FirstName.Trim(),
                            LastName = string.IsNullOrWhiteSpace(user.LastName) ? "Customer" : user.LastName.Trim(),
                            Email = email,
                            Reference = link.Reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Customer.Id is not int customerId)
            {
                return await ReconcileCustomerAfterAmbiguousWriteAsync(link, cancellationToken);
            }

            link.MaxioCustomerId = customerId;
            await SaveAsync(cancellationToken);
            return customerId;
        }
        catch (ApiException<CreateCustomerError> exception)
            when (exception.Error.TryGetCustomerErrorResponseModel(out _))
        {
            await ReleaseCustomerClaimAsync(link);
            LogProviderFailure("create customer rejected", exception);
            throw new SubscriptionBillingException(StatusCodes.UnprocessableEntity,
                "Maxio rejected the customer details.");
        }
        catch (ApiException exception) when (IsDefinitiveClientRejection(exception.StatusCode))
        {
            await ReleaseCustomerClaimAsync(link);
            LogProviderFailure("create customer rejected", exception);
            throw new SubscriptionBillingException(StatusCodes.BadRequest,
                "Maxio rejected the customer request.");
        }
        catch (SdkException exception)
        {
            LogProviderFailure("create customer outcome unknown", exception);
            return await ReconcileCustomerAfterAmbiguousWriteAsync(link, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return await ReconcileCustomerAfterAmbiguousWriteAsync(link, cancellationToken);
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("read customer by reference", exception);
            throw new SubscriptionBillingException(StatusCodes.ServiceUnavailable,
                "Maxio customer details are temporarily unavailable.");
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
            when (exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("find subscription by reference", exception);
            throw new SubscriptionBillingException(StatusCodes.ServiceUnavailable,
                "Maxio subscription details are temporarily unavailable.");
        }
    }

    private async Task<SubscribeResponse> ReconcileSubscriptionAfterAmbiguousWriteAsync(
        MaxioSubscriptionClaim claim,
        string productHandle,
        CancellationToken cancellationToken)
    {
        using var reconciliation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var existing = await FindSubscriptionAsync(claim.Reference, reconciliation.Token);
            if (existing?.Id is int subscriptionId)
            {
                claim.MaxioSubscriptionId = subscriptionId;
                await SaveAsync(CancellationToken.None);
                return new SubscribeResponse(MapSubscription(existing, productHandle), false, true);
            }
        }
        catch (SubscriptionBillingException)
        {
            // The provider could not settle the result. Leave the claim pending for a later lookup.
        }

        await ExtendSubscriptionLeaseAsync(claim);
        return new SubscribeResponse(null, true, false);
    }

    private async Task<int?> ReconcileCustomerAfterAmbiguousWriteAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        using var reconciliation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var existing = await FindCustomerAsync(link.Reference, reconciliation.Token);
            if (existing?.Id is int customerId)
            {
                link.MaxioCustomerId = customerId;
                await SaveAsync(CancellationToken.None);
                return customerId;
            }
        }
        catch (SubscriptionBillingException)
        {
            // The provider could not settle the result. Leave the claim pending for a later lookup.
        }

        await ExtendCustomerLeaseAsync(link);
        return null;
    }

    private async Task<(MaxioCustomerLink Link, bool OwnsClaim)> AcquireCustomerClaimAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _db.Set<MaxioCustomerLink>().SingleOrDefaultAsync(
            row => row.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = new MaxioCustomerLink
        {
            UserId = userId,
            Reference = reference,
            LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease),
            Version = 0
        };
        _db.Add(claim);
        try
        {
            await SaveAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (IsClaimConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            existing = await _db.Set<MaxioCustomerLink>().SingleOrDefaultAsync(
                row => row.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool OwnsClaim)> AcquireSubscriptionClaimAsync(
        string userId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var claimId = SubscriptionClaimId(userId, productHandle);
        var existing = await _db.Set<MaxioSubscriptionClaim>().SingleOrDefaultAsync(
            row => row.ClaimId == claimId, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = new MaxioSubscriptionClaim
        {
            ClaimId = claimId,
            UserId = userId,
            ProductHandle = productHandle,
            Reference = reference,
            LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease),
            Version = 0
        };
        _db.Add(claim);
        try
        {
            await SaveAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (IsClaimConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            existing = await _db.Set<MaxioSubscriptionClaim>().SingleOrDefaultAsync(
                row => row.ClaimId == claimId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<bool> TryTakeCustomerLeaseAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        if (link.LeaseUntilUtc > DateTimeOffset.UtcNow)
        {
            return false;
        }

        link.Version++;
        link.LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease);
        try
        {
            await SaveAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(link).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<bool> TryTakeSubscriptionLeaseAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        if (claim.LeaseUntilUtc > DateTimeOffset.UtcNow)
        {
            return false;
        }

        claim.Version++;
        claim.LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease);
        try
        {
            await SaveAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ExtendCustomerLeaseAsync(MaxioCustomerLink link)
    {
        link.Version++;
        link.LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease);
        await SaveAsync(CancellationToken.None);
    }

    private async Task ExtendSubscriptionLeaseAsync(MaxioSubscriptionClaim claim)
    {
        claim.Version++;
        claim.LeaseUntilUtc = DateTimeOffset.UtcNow.Add(ClaimLease);
        await SaveAsync(CancellationToken.None);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link)
    {
        _db.Remove(link);
        await SaveAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _db.Remove(claim);
        await SaveAsync(CancellationToken.None);
    }

    private Task<int> SaveAsync(CancellationToken cancellationToken) => _db.SaveChangesAsync(cancellationToken);

    private static CancellationTokenSource CreateBudget(CancellationToken requestToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        return budget;
    }

    private void LogProviderFailure(string operation, Exception exception)
    {
        int? status = exception is ApiException apiException ? (int)apiException.StatusCode : null;
        _logger.LogWarning("Maxio {Operation} failed. Provider status: {StatusCode}; exception: {ExceptionType}.",
            operation, status, exception.GetType().Name);
    }

    private static bool IsClaimConflict(Exception exception) =>
        exception is DbUpdateException or InvalidOperationException or ArgumentException;

    private static bool IsDefinitiveClientRejection(HttpStatusCode statusCode) =>
        (int)statusCode is >= 400 and < 500 &&
        statusCode is not HttpStatusCode.RequestTimeout and
            not HttpStatusCode.Conflict and
            not HttpStatusCode.TooManyRequests;

    private static string ClassifySubscriptionValidation(IReadOnlyList<string> errors)
    {
        var joined = string.Join(" ", errors).ToLowerInvariant();
        if (joined.Contains("payment", StringComparison.Ordinal) || joined.Contains("card", StringComparison.Ordinal))
        {
            return "payment";
        }

        if (joined.Contains("customer", StringComparison.Ordinal))
        {
            return "customer";
        }

        if (joined.Contains("product", StringComparison.Ordinal) || joined.Contains("plan", StringComparison.Ordinal))
        {
            return "plan";
        }

        if (joined.Contains("reference", StringComparison.Ordinal))
        {
            return "reference";
        }

        return "other";
    }

    private static SubscriptionDto MapSubscription(
        MaxioAdvancedBilling.Models.Subscription subscription,
        string? fallbackPlanHandle)
    {
        return new SubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle ?? fallbackPlanHandle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt);
    }

    private static string CustomerReference(ApplicationUser user)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(user.Id));
        return "eshop-user-" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string SubscriptionReference(string customerReference, string productHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(customerReference + "\0" + productHandle));
        return "eshop-subscription-" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string SubscriptionClaimId(string userId, string productHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\0" + productHandle));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static class StatusCodes
    {
        public const int BadRequest = 400;
        public const int Conflict = 409;
        public const int GatewayTimeout = 504;
        public const int ServiceUnavailable = 503;
        public const int UnprocessableEntity = 422;
    }
}
