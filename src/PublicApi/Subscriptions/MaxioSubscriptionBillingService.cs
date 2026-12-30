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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using SdkCustomer = MaxioAdvancedBilling.Models.Customer;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;
using SdkSubscriptionEnvelope = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int ProductsPerPage = 200;
    private const int MaximumProductPages = 50;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimRecoveryDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioBillingOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly ICurrentEshopUser _currentUser;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db,
        IOptions<MaxioBillingOptions> options,
        TimeProvider timeProvider,
        ILogger<MaxioSubscriptionBillingService> logger,
        ICurrentEshopUser currentUser)
    {
        _client = client;
        _db = db;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _currentUser = currentUser;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var requestBudget = CreateRequestBudget(cancellationToken);
        try
        {
            return await GetPlansCoreAsync(requestBudget.Token);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException exception)
        {
            throw MapReadFailure(exception, "The subscription plan catalog is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimedOut();
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        using var requestBudget = CreateRequestBudget(cancellationToken);
        CancellationToken token = requestBudget.Token;

        try
        {
            ApplicationUser user = await _currentUser.GetAsync(token);
            ValidateSubscribeRequest(user, request);
            var catalog = await GetPlansCoreAsync(token);
            var plan = catalog.Plans.SingleOrDefault(candidate =>
                string.Equals(candidate.Handle, request.PlanHandle, StringComparison.Ordinal));

            if (plan is null)
            {
                if (catalog.IsTruncated)
                {
                    throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable,
                        "The plan catalog is too large to validate this selection right now.");
                }

                throw new SubscriptionBillingException(HttpStatusCode.NotFound,
                    "The selected subscription plan is not available.");
            }

            CustomerResolution customerResolution = await GetOrCreateCustomerAsync(
                user, request.FirstName, request.LastName, token, cancellationToken);
            if (customerResolution.IsPending || customerResolution.Customer is null)
            {
                return new SubscribeResult(null, IsPending: true);
            }

            return await GetOrCreateSubscriptionAsync(
                user, plan, customerResolution.Customer.Id!.Value, token, cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException exception)
        {
            throw MapReadFailure(exception, "Subscription billing is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimedOut();
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(CancellationToken cancellationToken)
    {
        using var requestBudget = CreateRequestBudget(cancellationToken);
        try
        {
            ApplicationUser user = await _currentUser.GetAsync(requestBudget.Token);
            CustomerResolution customer = await FindCustomerForReadAsync(user, requestBudget.Token);
            if (customer.Customer is null)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionResponse>(), customer.IsPending);
            }

            IReadOnlyList<SdkSubscriptionEnvelope> responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Customer.Id!.Value },
                cancellationToken: requestBudget.Token);

            var subscriptions = responses
                .Where(response => response?.Subscription is not null)
                .Select(response => ToResponse(response!.Subscription!, fallbackHandle: null))
                .ToArray();

            return new MySubscriptionsResponse(subscriptions, customer.IsPending);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException exception)
        {
            throw MapReadFailure(exception, "Your subscriptions are temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimedOut();
        }
    }

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanResponse>();
        bool truncated = false;

        for (int pageNumber = 1; pageNumber <= MaximumProductPages; pageNumber++)
        {
            IReadOnlyList<ProductResponse> page = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                    Page = pageNumber,
                    PerPage = ProductsPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            foreach (ProductResponse envelope in page)
            {
                Product? product = envelope?.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                // The family may contain non-recurring products; only recurring products are plans.
                if (product.Interval is null || product.IntervalUnit is null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle)
                    || string.IsNullOrWhiteSpace(product.Name)
                    || product.PriceInCents is null)
                {
                    throw ProviderDataUnavailable();
                }

                plans.Add(new SubscriptionPlanResponse(
                    product.Handle,
                    product.Name,
                    product.PriceInCents.Value,
                    product.Interval.Value,
                    product.IntervalUnit.Value,
                    product.RequireCreditCard ?? false));
            }

            if (page.Count < ProductsPerPage)
            {
                break;
            }

            if (pageNumber == MaximumProductPages)
            {
                truncated = true;
            }
        }

        return new SubscriptionPlansResponse(plans, truncated);
    }

    private async Task<CustomerResolution> GetOrCreateCustomerAsync(
        ApplicationUser user,
        string firstName,
        string lastName,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        BillingClaim? claim = await FindClaimAsync(user.Id, BillingClaimKind.Customer, string.Empty,
            cancellationToken);

        if (claim is null)
        {
            SdkCustomer? existingCustomer = await ReadCustomerByReferenceAsync(user.Id, cancellationToken);
            if (existingCustomer is not null)
            {
                var completedClaim = NewClaim(user.Id, BillingClaimKind.Customer, string.Empty, user.Id,
                    BillingClaimStatus.Completed);
                completedClaim.ProviderId = existingCustomer.Id;
                (claim, _) = await InsertClaimAsync(completedClaim, cancellationToken);
                if (claim.Status == BillingClaimStatus.Completed && claim.ProviderId is not null)
                {
                    return new CustomerResolution(existingCustomer, IsPending: false);
                }
            }
            else
            {
                var newClaim = NewClaim(user.Id, BillingClaimKind.Customer, string.Empty, user.Id,
                    BillingClaimStatus.Claimed);
                (claim, bool inserted) = await InsertClaimAsync(newClaim, cancellationToken);
                if (inserted && await TryStartWriteAsync(claim, isNew: true, cancellationToken))
                {
                    return await CreateCustomerAsync(claim, user.Email!, firstName, lastName,
                        cancellationToken, callerCancellationToken);
                }
            }
        }

        if (claim is null)
        {
            throw ProviderDataUnavailable();
        }

        if (claim.Status == BillingClaimStatus.Claimed
            && await TryStartWriteAsync(claim, isNew: false, cancellationToken))
        {
            return await CreateCustomerAsync(claim, user.Email!, firstName, lastName,
                cancellationToken, callerCancellationToken);
        }

        var reconciliation = await ReconcileCustomerAsync(claim.Reference, cancellationToken);
        if (reconciliation.Customer is not null)
        {
            await MarkCompletedAsync(claim, reconciliation.Customer.Id, cancellationToken);
            return new CustomerResolution(reconciliation.Customer, IsPending: false);
        }

        if (claim.Status == BillingClaimStatus.Completed)
        {
            // A provider-side deletion should not trigger an automatic second customer create.
            throw ProviderDataUnavailable();
        }

        return new CustomerResolution(null, IsPending: true);
    }

    private async Task<CustomerResolution> FindCustomerForReadAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        BillingClaim? claim = await FindClaimAsync(user.Id, BillingClaimKind.Customer, string.Empty,
            cancellationToken);

        var reconciliation = await ReconcileCustomerAsync(claim?.Reference ?? user.Id, cancellationToken);
        if (reconciliation.Customer is null)
        {
            if (reconciliation.IsIndeterminate
                && (claim is null || claim.Status == BillingClaimStatus.Completed))
            {
                throw ProviderUnavailable("Your subscriptions are temporarily unavailable.");
            }

            return new CustomerResolution(null,
                IsPending: claim is not null && claim.Status != BillingClaimStatus.Completed
                    && reconciliation.IsIndeterminate);
        }

        if (claim is null)
        {
            var recoveredClaim = NewClaim(user.Id, BillingClaimKind.Customer, string.Empty, user.Id,
                BillingClaimStatus.Completed);
            recoveredClaim.ProviderId = reconciliation.Customer.Id;
            (claim, _) = await InsertClaimAsync(recoveredClaim, cancellationToken);
        }
        else
        {
            await MarkCompletedAsync(claim, reconciliation.Customer.Id, cancellationToken);
        }

        return new CustomerResolution(reconciliation.Customer, IsPending: false);
    }

    private async Task<SubscribeResult> GetOrCreateSubscriptionAsync(
        ApplicationUser user,
        SubscriptionPlanResponse plan,
        int customerId,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        string reference = BuildSubscriptionReference(user.Id, plan.Handle);
        BillingClaim? claim = await FindClaimAsync(user.Id, BillingClaimKind.Subscription,
            plan.Handle, cancellationToken);

        if (claim is null)
        {
            var existingSubscription = await ReconcileSubscriptionAsync(reference, cancellationToken);
            if (existingSubscription.Subscription is not null)
            {
                var recoveredClaim = NewClaim(user.Id, BillingClaimKind.Subscription, plan.Handle, reference,
                    BillingClaimStatus.Completed);
                recoveredClaim.ProviderId = existingSubscription.Subscription.Id;
                (claim, _) = await InsertClaimAsync(recoveredClaim, cancellationToken);
                if (claim.Status == BillingClaimStatus.Completed)
                {
                    return new SubscribeResult(ToResponse(existingSubscription.Subscription, plan.Handle),
                        IsPending: false);
                }
            }
            else
            {
                var newClaim = NewClaim(user.Id, BillingClaimKind.Subscription, plan.Handle, reference,
                    BillingClaimStatus.Claimed);
                (claim, bool inserted) = await InsertClaimAsync(newClaim, cancellationToken);
                if (inserted && await TryStartWriteAsync(claim, isNew: true, cancellationToken))
                {
                    return await CreateSubscriptionAsync(claim, plan, customerId,
                        cancellationToken, callerCancellationToken);
                }
            }
        }

        if (claim is null)
        {
            throw ProviderDataUnavailable();
        }

        if (claim.Status == BillingClaimStatus.Claimed
            && await TryStartWriteAsync(claim, isNew: false, cancellationToken))
        {
            return await CreateSubscriptionAsync(claim, plan, customerId,
                cancellationToken, callerCancellationToken);
        }

        var reconciliation = await ReconcileSubscriptionAsync(claim.Reference, cancellationToken);
        if (reconciliation.Subscription is not null)
        {
            await MarkCompletedAsync(claim, reconciliation.Subscription.Id, cancellationToken);
            return new SubscribeResult(ToResponse(reconciliation.Subscription, plan.Handle), IsPending: false);
        }

        if (claim.Status == BillingClaimStatus.Completed)
        {
            throw ProviderDataUnavailable();
        }

        return new SubscribeResult(null, IsPending: true);
    }

    private async Task<CustomerResolution> CreateCustomerAsync(
        BillingClaim claim,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        try
        {
            CustomerResponse response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName.Trim(),
                            LastName = lastName.Trim(),
                            Email = email,
                            Reference = claim.Reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            SdkCustomer customer = response.Customer
                ?? throw ProviderDataUnavailable();
            if (customer.Id is null)
            {
                throw ProviderDataUnavailable();
            }

            await MarkCompletedAsync(claim, customer.Id, cancellationToken);
            return new CustomerResolution(customer, IsPending: false);
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            if ((int)exception.StatusCode == 409)
            {
                var reconciliation = await ReconcileCustomerAsync(claim.Reference, cancellationToken);
                if (reconciliation.Customer is not null)
                {
                    await MarkCompletedAsync(claim, reconciliation.Customer.Id, cancellationToken);
                    return new CustomerResolution(reconciliation.Customer, IsPending: false);
                }

                if (reconciliation.IsIndeterminate)
                {
                    await MarkUnknownAsync(claim, cancellationToken);
                    throw ProviderUnavailable();
                }
            }

            if (IsDefinitelyUnprocessed(exception.StatusCode))
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw MapCallerProviderFailure(exception, "Maxio rejected the billing customer details.");
            }

            return await SettleUnknownCustomerAsync(claim, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await SettleUnknownCustomerAsync(claim, cancellationToken);
        }
        catch (ResponseDeserializationException)
        {
            return await SettleUnknownCustomerAsync(claim, cancellationToken);
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            using var reconciliationBudget = new CancellationTokenSource(ReconciliationBudget);
            CustomerResolution result = await SettleUnknownCustomerAsync(claim, reconciliationBudget.Token);
            if (result.Customer is not null)
            {
                return result;
            }

            throw RequestTimedOut();
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseClaimAsync(claim, CancellationToken.None);
            _logger.LogError(exception, "Maxio authentication is not configured for customer creation.");
            throw ProviderUnavailable();
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(
        BillingClaim claim,
        SubscriptionPlanResponse plan,
        int customerId,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        try
        {
            SdkSubscriptionEnvelope response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.Invoice,
                            Reference = claim.Reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var subscription = response.Subscription
                ?? throw ProviderDataUnavailable();
            if (subscription.Id is null)
            {
                throw ProviderDataUnavailable();
            }

            await MarkCompletedAsync(claim, subscription.Id, cancellationToken);
            return new SubscribeResult(ToResponse(subscription, plan.Handle), IsPending: false);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            if ((int)exception.StatusCode == 409)
            {
                var reconciliation = await ReconcileSubscriptionAsync(claim.Reference, cancellationToken);
                if (reconciliation.Subscription is not null)
                {
                    await MarkCompletedAsync(claim, reconciliation.Subscription.Id, cancellationToken);
                    return new SubscribeResult(ToResponse(reconciliation.Subscription, plan.Handle),
                        IsPending: false);
                }

                if (reconciliation.IsIndeterminate)
                {
                    await MarkUnknownAsync(claim, cancellationToken);
                    throw ProviderUnavailable();
                }
            }

            if (IsDefinitelyUnprocessed(exception.StatusCode))
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                throw MapCallerProviderFailure(exception, "Maxio rejected the subscription request.");
            }

            return await SettleUnknownSubscriptionAsync(claim, plan.Handle, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await SettleUnknownSubscriptionAsync(claim, plan.Handle, cancellationToken);
        }
        catch (ResponseDeserializationException)
        {
            return await SettleUnknownSubscriptionAsync(claim, plan.Handle, cancellationToken);
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            using var reconciliationBudget = new CancellationTokenSource(ReconciliationBudget);
            SubscribeResult result = await SettleUnknownSubscriptionAsync(claim, plan.Handle,
                reconciliationBudget.Token);
            if (result.Subscription is not null)
            {
                return result;
            }

            throw RequestTimedOut();
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseClaimAsync(claim, CancellationToken.None);
            _logger.LogError(exception, "Maxio authentication is not configured for subscription creation.");
            throw ProviderUnavailable();
        }
    }

    private async Task<CustomerResolution> SettleUnknownCustomerAsync(
        BillingClaim claim,
        CancellationToken cancellationToken)
    {
        CustomerReconciliation result = await ReconcileCustomerAsync(claim.Reference, cancellationToken);
        if (result.Customer is not null)
        {
            await MarkCompletedAsync(claim, result.Customer.Id, cancellationToken);
            return new CustomerResolution(result.Customer, IsPending: false);
        }

        await MarkUnknownAsync(claim, cancellationToken);
        return new CustomerResolution(null, IsPending: true);
    }

    private async Task<SubscribeResult> SettleUnknownSubscriptionAsync(
        BillingClaim claim,
        string planHandle,
        CancellationToken cancellationToken)
    {
        SubscriptionReconciliation result = await ReconcileSubscriptionAsync(claim.Reference, cancellationToken);
        if (result.Subscription is not null)
        {
            await MarkCompletedAsync(claim, result.Subscription.Id, cancellationToken);
            return new SubscribeResult(ToResponse(result.Subscription, planHandle), IsPending: false);
        }

        await MarkUnknownAsync(claim, cancellationToken);
        return new SubscribeResult(null, IsPending: true);
    }

    private async Task<CustomerReconciliation> ReconcileCustomerAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            SdkCustomer? customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            return new CustomerReconciliation(customer, IsIndeterminate: false);
        }
        catch (SdkException exception)
        {
            _logger.LogWarning(exception, "Customer reference reconciliation is still unresolved.");
            return new CustomerReconciliation(null, IsIndeterminate: true);
        }
    }

    private async Task<SubscriptionReconciliation> ReconcileSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            SdkSubscription? subscription = await FindSubscriptionByReferenceAsync(reference,
                cancellationToken);
            return new SubscriptionReconciliation(subscription, IsIndeterminate: false);
        }
        catch (SdkException exception)
        {
            _logger.LogWarning(exception, "Subscription reference reconciliation is still unresolved.");
            return new SubscriptionReconciliation(null, IsIndeterminate: true);
        }
    }

    private async Task<SdkCustomer?> ReadCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            CustomerResponse response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<SdkSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            SdkSubscriptionEnvelope response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
            when (exception.StatusCode == HttpStatusCode.NotFound
                && exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task<BillingClaim?> FindClaimAsync(
        string userId,
        BillingClaimKind kind,
        string planHandle,
        CancellationToken cancellationToken)
    {
        return await _db.BillingClaims.SingleOrDefaultAsync(claim =>
            claim.UserId == userId && claim.Kind == kind && claim.PlanHandle == planHandle,
            cancellationToken);
    }

    private async Task<(BillingClaim Claim, bool Inserted)> InsertClaimAsync(
        BillingClaim claim,
        CancellationToken cancellationToken)
    {
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (
            exception is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            BillingClaim? existing = await FindClaimAsync(claim.UserId, claim.Kind, claim.PlanHandle,
                cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }

            throw;
        }
    }

    private async Task<bool> TryStartWriteAsync(
        BillingClaim claim,
        bool isNew,
        CancellationToken cancellationToken)
    {
        if (claim.Status != BillingClaimStatus.Claimed)
        {
            return false;
        }

        if (!isNew && _timeProvider.GetUtcNow() - claim.UpdatedAt < ClaimRecoveryDelay)
        {
            return false;
        }

        claim.Status = BillingClaimStatus.Writing;
        claim.Version++;
        claim.UpdatedAt = _timeProvider.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(claim).ReloadAsync(cancellationToken);
            return false;
        }
    }

    private async Task MarkCompletedAsync(
        BillingClaim claim,
        int? providerId,
        CancellationToken cancellationToken)
    {
        if (providerId is null)
        {
            throw ProviderDataUnavailable();
        }

        claim.Status = BillingClaimStatus.Completed;
        claim.ProviderId = providerId;
        claim.Version++;
        claim.UpdatedAt = _timeProvider.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(claim).ReloadAsync(cancellationToken);
            if (claim.Status != BillingClaimStatus.Completed || claim.ProviderId != providerId)
            {
                throw;
            }
        }
    }

    private async Task MarkUnknownAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        claim.Status = BillingClaimStatus.Unknown;
        claim.Version++;
        claim.UpdatedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private BillingClaim NewClaim(
        string userId,
        BillingClaimKind kind,
        string planHandle,
        string reference,
        BillingClaimStatus status)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return new BillingClaim
        {
            UserId = userId,
            Kind = kind,
            PlanHandle = planHandle,
            Reference = reference,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private SubscriptionResponse ToResponse(SdkSubscription subscription, string? fallbackHandle)
    {
        if (subscription.Id is null || subscription.ProductPriceInCents is null
            || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw ProviderDataUnavailable();
        }

        string? handle = subscription.Product?.Handle ?? fallbackHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw ProviderDataUnavailable();
        }

        string name = subscription.Product?.Name ?? handle;
        return new SubscriptionResponse(
            subscription.Id.Value,
            handle,
            name,
            subscription.ProductPriceInCents.Value,
            subscription.Currency,
            subscription.State?.Value ?? "unknown",
            subscription.CurrentPeriodEndsAt);
    }

    private string BuildSubscriptionReference(string userId, string planHandle)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\n{planHandle}"));
        return $"eshop-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private static CancellationTokenSource CreateRequestBudget(CancellationToken callerToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }

    private static void ValidateSubscribeRequest(ApplicationUser user, SubscribeRequest request)
    {
        if (string.IsNullOrWhiteSpace(user.Id) || string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingException(HttpStatusCode.Conflict,
                "The account needs an email address before it can subscribe.");
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200
            || string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 255
            || string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 255)
        {
            throw new SubscriptionBillingException(HttpStatusCode.BadRequest,
                "Plan handle, first name, and last name are required.");
        }
    }

    private static bool IsDefinitelyUnprocessed(HttpStatusCode statusCode)
    {
        int status = (int)statusCode;
        return status < 500 || statusCode == HttpStatusCode.ServiceUnavailable;
    }

    private static SubscriptionBillingException MapReadFailure(SdkException exception, string safeMessage)
    {
        if (exception is ApiException apiException)
        {
            if (apiException.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable,
                    "Subscription billing is temporarily busy.");
            }

            if ((int)apiException.StatusCode is >= 400 and < 500)
            {
                return new SubscriptionBillingException(HttpStatusCode.BadGateway, safeMessage);
            }
        }

        return ProviderUnavailable(safeMessage);
    }

    private static SubscriptionBillingException MapCallerProviderFailure(
        ApiException exception,
        string safeMessage)
    {
        if (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return ProviderUnavailable("Subscription billing is not configured correctly.");
        }

        if (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable,
                "Subscription billing is temporarily busy.");
        }

        if ((int)exception.StatusCode is >= 400 and < 500)
        {
            return new SubscriptionBillingException(exception.StatusCode, safeMessage);
        }

        return ProviderUnavailable();
    }

    private static SubscriptionBillingException RequestTimedOut() =>
        new(HttpStatusCode.GatewayTimeout, "Subscription billing took too long to respond.");

    private static SubscriptionBillingException ProviderDataUnavailable() =>
        new(HttpStatusCode.BadGateway, "Maxio returned incomplete subscription billing data.");

    private static SubscriptionBillingException ProviderUnavailable(string? message = null) =>
        new(HttpStatusCode.BadGateway, message ?? "Subscription billing is temporarily unavailable.");

    private sealed record CustomerResolution(SdkCustomer? Customer, bool IsPending);
    private sealed record CustomerReconciliation(SdkCustomer? Customer, bool IsIndeterminate);
    private sealed record SubscriptionReconciliation(SdkSubscription? Subscription, bool IsIndeterminate);
}
