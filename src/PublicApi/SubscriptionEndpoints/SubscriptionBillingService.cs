using System;
using System.Collections.Generic;
using System.Diagnostics;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int ProductPageLimit = 5;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReservedSubscriptionLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReservedCustomerLease = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _identityContext;
    private readonly MaxioOptions _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext identityContext,
        IOptions<MaxioOptions> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _identityContext = identityContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(GetPlansCoreAsync, cancellationToken);

    public Task<SubscribeResponse> SubscribeAsync(
        ApplicationUser user,
        string planHandle,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(ct => SubscribeCoreAsync(user, planHandle, ct), cancellationToken);

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(ct => GetMySubscriptionsCoreAsync(user, ct), cancellationToken);

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isComplete = false;

        for (var pageNumber = 1; pageNumber <= ProductPageLimit; pageNumber++)
        {
            var page = await ListProductsPageAsync(pageNumber, cancellationToken);
            products.AddRange(page.Select(item => item.Product).Where(product => product.ArchivedAt is null));

            if (page.Count < ProductPageSize)
            {
                isComplete = true;
                break;
            }
        }

        var plans = products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit?.Value))
            .ToArray();

        return new SubscriptionPlansResponse(plans, isComplete);
    }

    private async Task<IReadOnlyList<ProductResponse>> ListProductsPageAsync(int pageNumber, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = pageNumber,
                    PerPage = ProductPageSize,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            _ = ex.Error.TryGetString(out _);
            _ = ex.Error.TryGetRawError(out _);
            throw ProviderFailure("list subscription plans", ex, isCallerError: false);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderFailure("list subscription plans", ex, isCallerError: false);
        }
        catch (ApiException ex)
        {
            throw ProviderFailure("list subscription plans", ex, isCallerError: false);
        }
        catch (SdkConnectionException ex)
        {
            throw ProviderFailure("list subscription plans", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw ProviderFailure("list subscription plans", ex);
        }
    }

    private async Task<SubscribeResponse> SubscribeCoreAsync(
        ApplicationUser user,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "A plan handle is required.", isCallerError: true);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioBillingException(422, "The signed-in account needs an email address before it can subscribe.", isCallerError: true);
        }

        var subscriptionReference = BuildReference("eshop-subscription", user.Id);
        var (link, ownsClaim) = await ClaimSubscriptionAsync(user.Id, planHandle, subscriptionReference, cancellationToken);

        if (!string.Equals(link.PlanHandle, planHandle, StringComparison.Ordinal))
        {
            throw new MaxioBillingException(409, "This account already has a subscription enrollment in progress or completed.", isCallerError: true);
        }

        if (!ownsClaim)
        {
            if (link.State == MaxioLinkState.Reserved &&
                DateTimeOffset.UtcNow - link.UpdatedAt >= ReservedSubscriptionLease)
            {
                link.UpdatedAt = DateTimeOffset.UtcNow;
                link.ConcurrencyToken = Guid.NewGuid();
                try
                {
                    await _identityContext.SaveChangesAsync(cancellationToken);
                    ownsClaim = true;
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _identityContext.Entry(link).ReloadAsync(cancellationToken);
                    return new SubscribeResponse(true, null, "Your subscription request is being reconciled. Check your account shortly.");
                }
            }
        }

        if (!ownsClaim)
        {
            var existing = await FindSubscriptionOrNullAsync(subscriptionReference, cancellationToken);
            if (existing?.Subscription is not null)
            {
                await SaveSubscriptionResultAsync(link, existing.Subscription, cancellationToken);
                return new SubscribeResponse(false, ToDto(existing.Subscription, link.PlanHandle), null);
            }

            return new SubscribeResponse(true, null, "Your subscription request is being reconciled. Check your account shortly.");
        }

        SubscriptionPlanDto selectedPlan;
        int customerId;
        try
        {
            var catalog = await GetPlansCoreAsync(cancellationToken);
            if (!catalog.IsComplete)
            {
                throw new MaxioBillingException(503, "The plan catalog is temporarily incomplete. Try again shortly.", isCallerError: false);
            }

            selectedPlan = catalog.Plans.FirstOrDefault(plan =>
                string.Equals(plan.Handle, planHandle, StringComparison.Ordinal))!;
            if (selectedPlan is null)
            {
                throw new MaxioBillingException(400, "That plan is not currently available.", isCallerError: true);
            }

            var (resolvedCustomerId, customerPending) = await EnsureCustomerAsync(user, cancellationToken);
            if (customerPending || resolvedCustomerId is null)
            {
                await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                return new SubscribeResponse(true, null, "Your billing account is being reconciled. Check your account shortly.");
            }

            customerId = resolvedCustomerId.Value;
            var currentSubscriptions = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            var alreadyEnrolled = currentSubscriptions
                .Select(item => item.Subscription)
                .FirstOrDefault(subscription => subscription is not null);

            if (alreadyEnrolled is not null)
            {
                if (string.Equals(alreadyEnrolled.Reference, subscriptionReference, StringComparison.Ordinal))
                {
                    await SaveSubscriptionResultAsync(link, alreadyEnrolled, cancellationToken);
                    return new SubscribeResponse(false, ToDto(alreadyEnrolled, link.PlanHandle), null);
                }

                throw new MaxioBillingException(409, "This account already has a Maxio subscription.", isCallerError: true);
            }
        }
        catch
        {
            if (link.State == MaxioLinkState.Reserved)
            {
                try
                {
                    await ReleaseSubscriptionClaimAsync(link, CancellationToken.None);
                }
                catch
                {
                    _logger.LogError("Unable to release a subscription claim before provider enrollment. TraceId {TraceId}",
                        Activity.Current?.TraceId.ToString());
                }
            }

            throw;
        }

        link.State = MaxioLinkState.Creating;
        link.ConcurrencyToken = Guid.NewGuid();
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityContext.SaveChangesAsync(cancellationToken);

        try
        {
            var response = await CreateSubscriptionWithCompatibleCollectionMethodAsync(
                selectedPlan.Handle,
                customerId,
                subscriptionReference,
                cancellationToken);

            if (response.Subscription is not null)
            {
                var created = await FindSubscriptionOrNullAsync(subscriptionReference, cancellationToken);
                if (created?.Subscription is not null)
                {
                    await SaveSubscriptionResultAsync(link, created.Subscription, cancellationToken);
                    return new SubscribeResponse(false, ToDto(created.Subscription, link.PlanHandle), null);
                }
            }
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var isValidationResponse = ex.Error.TryGetErrorListResponseModel(out _);
            if (!isValidationResponse)
            {
                _ = ex.Error.TryGetRawError(out _);
            }

            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                throw ProviderFailure("create subscription", ex, isCallerError: (int)ex.StatusCode == 422);
            }

            var reconciled = await FindSubscriptionAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled is not null)
            {
                return new SubscribeResponse(false, ToDto(reconciled, link.PlanHandle), null);
            }

            return PendingSubscriptionResponse();
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                throw ProviderFailure("create subscription", ex, isCallerError: (int)ex.StatusCode == 422);
            }

            var reconciled = await FindSubscriptionAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled is not null)
            {
                return new SubscribeResponse(false, ToDto(reconciled, link.PlanHandle), null);
            }

            return PendingSubscriptionResponse();
        }
        catch (SdkConnectionException)
        {
            var reconciled = await FindSubscriptionAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled is not null)
            {
                return new SubscribeResponse(false, ToDto(reconciled, link.PlanHandle), null);
            }

            return PendingSubscriptionResponse();
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(link, cancellationToken);
            throw ProviderFailure("create subscription", ex);
        }

        var finalResult = await FindSubscriptionAfterUnknownWriteAsync(link, cancellationToken);
        return finalResult is null
            ? PendingSubscriptionResponse()
            : new SubscribeResponse(false, ToDto(finalResult, link.PlanHandle), null);
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customerReference = BuildReference("eshop-customer", user.Id);
        var customer = await FindCustomerOrNullAsync(customerReference, cancellationToken);
        var subscriptionLink = await _identityContext.MaxioSubscriptionLinks
            .SingleOrDefaultAsync(link => link.UserId == user.Id, cancellationToken);
        var customerLink = await _identityContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(link => link.UserId == user.Id, cancellationToken);

        if (customer is null)
        {
            var hasPendingEnrollment = subscriptionLink?.State is MaxioLinkState.Reserved or MaxioLinkState.Creating ||
                                      customerLink?.State is MaxioLinkState.Reserved or MaxioLinkState.Creating;
            return new MySubscriptionsResponse(
                Array.Empty<SubscriptionDto>(),
                hasPendingEnrollment,
                subscriptionLink?.State is MaxioLinkState.Reserved or MaxioLinkState.Creating ? subscriptionLink.PlanHandle : null);
        }

        if (customer.Id is null)
        {
            throw new MaxioBillingException(502, "The billing service returned an incomplete customer record.", isCallerError: false);
        }

        if (customerLink is not null)
        {
            await SaveCustomerResultAsync(customerLink, customer.Id.Value, cancellationToken);
        }

        var remoteSubscriptions = await ListCustomerSubscriptionsAsync(customer.Id.Value, cancellationToken);
        var subscriptions = remoteSubscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => ToDto(item.Subscription!, null))
            .ToList();

        var matchedReference = remoteSubscriptions
            .Select(item => item.Subscription)
            .FirstOrDefault(item => item is not null &&
                string.Equals(item.Reference, subscriptionLink?.SubscriptionReference, StringComparison.Ordinal));

        if (subscriptionLink is not null && matchedReference is not null)
        {
            await SaveSubscriptionResultAsync(subscriptionLink, matchedReference, cancellationToken);
        }
        else if (subscriptionLink?.State == MaxioLinkState.Creating)
        {
            var reconciled = await FindSubscriptionOrNullAsync(subscriptionLink.SubscriptionReference, cancellationToken);
            if (reconciled?.Subscription is not null)
            {
                await SaveSubscriptionResultAsync(subscriptionLink, reconciled.Subscription, cancellationToken);
                if (!subscriptions.Any(item => item.SubscriptionId == reconciled.Subscription.Id))
                {
                    subscriptions.Add(ToDto(reconciled.Subscription, subscriptionLink.PlanHandle));
                }
            }
        }

        var stillPending = (subscriptionLink?.State is MaxioLinkState.Reserved or MaxioLinkState.Creating) && matchedReference is null;
        return new MySubscriptionsResponse(
            subscriptions,
            stillPending || customerLink?.State is MaxioLinkState.Reserved or MaxioLinkState.Creating,
            stillPending ? subscriptionLink!.PlanHandle : null);
    }

    private async Task<(int? CustomerId, bool IsPending)> EnsureCustomerAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var reference = BuildReference("eshop-customer", user.Id);
        var (link, ownsClaim) = await ClaimCustomerAsync(user.Id, reference, cancellationToken);

        var existing = await FindCustomerOrNullAsync(reference, cancellationToken);
        if (existing?.Id is not null)
        {
            await SaveCustomerResultAsync(link, existing.Id.Value, cancellationToken);
            return (existing.Id, false);
        }

        if (!ownsClaim && link.State == MaxioLinkState.Reserved &&
            DateTimeOffset.UtcNow - link.UpdatedAt >= ReservedCustomerLease)
        {
            link.UpdatedAt = DateTimeOffset.UtcNow;
            link.ConcurrencyToken = Guid.NewGuid();
            try
            {
                await _identityContext.SaveChangesAsync(cancellationToken);
                ownsClaim = true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await _identityContext.Entry(link).ReloadAsync(cancellationToken);
                return (null, true);
            }
        }

        if (!ownsClaim)
        {
            return (null, true);
        }

        link.State = MaxioLinkState.Creating;
        link.ConcurrencyToken = Guid.NewGuid();
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityContext.SaveChangesAsync(cancellationToken);

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Customer",
                            Email = user.Email!,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            if (response.Customer.Id is not null)
            {
                await SaveCustomerResultAsync(link, response.Customer.Id.Value, cancellationToken);
                return (response.Customer.Id, false);
            }
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var isValidationResponse = ex.Error.TryGetCustomerErrorResponseModel(out _);
            if (!isValidationResponse)
            {
                _ = ex.Error.TryGetRawError(out _);
            }

            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ResetCustomerClaimAsync(link, cancellationToken);
                throw ProviderFailure("create customer", ex, isCallerError: (int)ex.StatusCode == 422);
            }

            var reconciled = await FindCustomerAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled?.Id is not null)
            {
                return (reconciled.Id, false);
            }

            return (null, true);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ResetCustomerClaimAsync(link, cancellationToken);
                throw ProviderFailure("create customer", ex, isCallerError: (int)ex.StatusCode == 422);
            }

            var reconciled = await FindCustomerAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled?.Id is not null)
            {
                return (reconciled.Id, false);
            }

            return (null, true);
        }
        catch (SdkConnectionException)
        {
            var reconciled = await FindCustomerAfterUnknownWriteAsync(link, cancellationToken);
            if (reconciled?.Id is not null)
            {
                return (reconciled.Id, false);
            }

            return (null, true);
        }
        catch (AuthSchemeException ex)
        {
            await ResetCustomerClaimAsync(link, cancellationToken);
            throw ProviderFailure("create customer", ex);
        }

        var finalResult = await FindCustomerAfterUnknownWriteAsync(link, cancellationToken);
        return finalResult?.Id is not null ? (finalResult.Id, false) : (null, true);
    }

    private async Task<(MaxioSubscriptionLink Link, bool OwnsClaim)> ClaimSubscriptionAsync(
        string userId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var existing = await _identityContext.MaxioSubscriptionLinks
            .SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var link = new MaxioSubscriptionLink
        {
            UserId = userId,
            PlanHandle = planHandle,
            SubscriptionReference = subscriptionReference,
            State = MaxioLinkState.Reserved,
            ConcurrencyToken = Guid.NewGuid(),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _identityContext.MaxioSubscriptionLinks.Add(link);

        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityContext.Entry(link).State = EntityState.Detached;
            var concurrentClaim = await _identityContext.MaxioSubscriptionLinks
                .SingleOrDefaultAsync(existingLink => existingLink.UserId == userId, cancellationToken);
            if (concurrentClaim is null)
            {
                throw;
            }

            return (concurrentClaim, false);
        }
    }

    private async Task<(MaxioCustomerLink Link, bool OwnsClaim)> ClaimCustomerAsync(
        string userId,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var existing = await _identityContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var link = new MaxioCustomerLink
        {
            UserId = userId,
            CustomerReference = customerReference,
            State = MaxioLinkState.Reserved,
            ConcurrencyToken = Guid.NewGuid(),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _identityContext.MaxioCustomerLinks.Add(link);

        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityContext.Entry(link).State = EntityState.Detached;
            var concurrentClaim = await _identityContext.MaxioCustomerLinks
                .SingleOrDefaultAsync(existingLink => existingLink.UserId == userId, cancellationToken);
            if (concurrentClaim is null)
            {
                throw;
            }

            return (concurrentClaim, false);
        }
    }

    private async Task<Customer?> FindCustomerOrNullAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw ProviderFailure("read customer by reference", ex, isCallerError: false);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderFailure("read customer by reference", ex, isCallerError: false);
        }
        catch (ApiException ex)
        {
            throw ProviderFailure("read customer by reference", ex, isCallerError: false);
        }
        catch (SdkConnectionException ex)
        {
            throw ProviderFailure("read customer by reference", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw ProviderFailure("read customer by reference", ex);
        }
    }

    private async Task<SubscriptionResponse?> FindSubscriptionOrNullAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            _ = ex.Error.TryGetRawError(out _);
            throw ProviderFailure("find subscription by reference", ex, isCallerError: false);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderFailure("find subscription by reference", ex, isCallerError: false);
        }
        catch (ApiException ex)
        {
            throw ProviderFailure("find subscription by reference", ex, isCallerError: false);
        }
        catch (SdkConnectionException ex)
        {
            throw ProviderFailure("find subscription by reference", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw ProviderFailure("find subscription by reference", ex);
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            throw ProviderFailure("list customer subscriptions", ex, isCallerError: false);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderFailure("list customer subscriptions", ex, isCallerError: false);
        }
        catch (ApiException ex)
        {
            throw ProviderFailure("list customer subscriptions", ex, isCallerError: false);
        }
        catch (SdkConnectionException ex)
        {
            throw ProviderFailure("list customer subscriptions", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw ProviderFailure("list customer subscriptions", ex);
        }
    }

    private async Task<SubscriptionResponse> CreateSubscriptionWithCompatibleCollectionMethodAsync(
        string productHandle,
        int customerId,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CreateSubscriptionAsync(
                productHandle,
                customerId,
                subscriptionReference,
                CollectionMethod.Remittance,
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (
            ex.StatusCode == HttpStatusCode.UnprocessableEntity && IsCollectionMethodValidation(ex.Error))
        {
            _logger.LogInformation(
                "Maxio rejected remittance collection for this site; retrying with invoice collection. TraceId {TraceId}",
                Activity.Current?.TraceId.ToString());

            return await CreateSubscriptionAsync(
                productHandle,
                customerId,
                subscriptionReference,
                CollectionMethod.Invoice,
                cancellationToken);
        }
    }

    private Task<SubscriptionResponse> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string subscriptionReference,
        CollectionMethod collectionMethod,
        CancellationToken cancellationToken) =>
        _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = productHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collectionMethod,
                        Reference = subscriptionReference
                    }
                }
            },
            new RequestOptions { MaxRetries = 0 },
            cancellationToken: cancellationToken);

    private static bool IsCollectionMethodValidation(CreateSubscriptionError error)
    {
        if (!error.TryGetErrorListResponseModel(out var errorList))
        {
            return false;
        }

        return errorList.Errors.Any(message =>
            message.Contains("collection method", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Customer?> FindCustomerAfterUnknownWriteAsync(
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Maxio customer creation has an unknown outcome; reconciling by reference. TraceId {TraceId}",
            Activity.Current?.TraceId.ToString());

        try
        {
            var customer = await FindCustomerOrNullAsync(link.CustomerReference, cancellationToken);
            if (customer?.Id is not null)
            {
                await SaveCustomerResultAsync(link, customer.Id.Value, cancellationToken);
            }

            return customer;
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "Maxio customer reconciliation remains pending with HTTP status {StatusCode}. TraceId {TraceId}",
                ex.StatusCode,
                Activity.Current?.TraceId.ToString());
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAfterUnknownWriteAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Maxio subscription creation has an unknown outcome; reconciling by reference. TraceId {TraceId}",
            Activity.Current?.TraceId.ToString());

        try
        {
            var response = await FindSubscriptionOrNullAsync(link.SubscriptionReference, cancellationToken);
            if (response?.Subscription is not null)
            {
                await SaveSubscriptionResultAsync(link, response.Subscription, cancellationToken);
            }

            return response?.Subscription;
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "Maxio subscription reconciliation remains pending with HTTP status {StatusCode}. TraceId {TraceId}",
                ex.StatusCode,
                Activity.Current?.TraceId.ToString());
            return null;
        }
    }

    private async Task SaveSubscriptionResultAsync(
        MaxioSubscriptionLink link,
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        link.SubscriptionId = subscription.Id;
        link.State = subscription.Id is null ? MaxioLinkState.Creating : MaxioLinkState.Ready;
        link.ConcurrencyToken = Guid.NewGuid();
        link.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _identityContext.Entry(link).ReloadAsync(cancellationToken);
        }
    }

    private async Task SaveCustomerResultAsync(
        MaxioCustomerLink link,
        int customerId,
        CancellationToken cancellationToken)
    {
        link.CustomerId = customerId;
        link.State = MaxioLinkState.Ready;
        link.ConcurrencyToken = Guid.NewGuid();
        link.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _identityContext.Entry(link).ReloadAsync(cancellationToken);
        }
    }

    private async Task ResetCustomerClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        _identityContext.MaxioCustomerLinks.Remove(link);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionLink link, CancellationToken cancellationToken)
    {
        _identityContext.MaxioSubscriptionLinks.Remove(link);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private static SubscriptionDto ToDto(Subscription subscription, string? fallbackPlanHandle)
    {
        var product = subscription.Product;
        return new SubscriptionDto(
            subscription.Id,
            product?.Handle ?? fallbackPlanHandle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt);
    }

    private static SubscribeResponse PendingSubscriptionResponse() =>
        new(true, null, "Your subscription request is being reconciled. Check your account shortly.");

    private static bool IsDefiniteRejection(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;
        return status is >= 400 and < 500 && status is not 408 and not 425 and not 429;
    }

    private MaxioBillingException ProviderFailure(
        string operation,
        ApiException exception,
        bool isCallerError)
    {
        var providerStatus = (int)exception.StatusCode;
        var mappedStatus = isCallerError
            ? providerStatus
            : providerStatus is 429 ? 503 : providerStatus is 401 or 403 ? 502 : 502;
        var message = isCallerError
            ? "Maxio could not accept this subscription request."
            : "The subscription billing service is temporarily unavailable.";

        _logger.LogWarning(
            "Maxio {Operation} returned HTTP status {StatusCode}. TraceId {TraceId}",
            operation,
            providerStatus,
            Activity.Current?.TraceId.ToString());

        return new MaxioBillingException(mappedStatus, message, isCallerError, exception);
    }

    private MaxioBillingException ProviderFailure(string operation, SdkException exception)
    {
        _logger.LogWarning(
            "Maxio {Operation} failed before a usable response was received. TraceId {TraceId}",
            operation,
            Activity.Current?.TraceId.ToString());

        return new MaxioBillingException(502, "The subscription billing service is temporarily unavailable.", false, exception);
    }

    private async Task<T> WithinBudgetAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken requestAborted)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(RequestBudget);

        try
        {
            return await action(timeout.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioBillingException(504, "The subscription billing request timed out.", false);
        }
    }

    private static string BuildReference(string prefix, string userId)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        return $"{prefix}-{digest}";
    }
}
