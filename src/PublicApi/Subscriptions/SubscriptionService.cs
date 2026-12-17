using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResult> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken, TotalBudget);
        try
        {
            return await GetPlansInternalAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider timed out.");
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(CustomerProfile profile, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profile.UserIdentity))
        {
            throw new SubscriptionException(401, "Authenticated user identity is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionException(400, "planHandle is required.");
        }

        using var budget = CreateBudget(cancellationToken, TotalBudget);
        var token = budget.Token;

        try
        {
            var plansResult = await GetPlansInternalAsync(token);
            var plan = plansResult.Plans.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

            if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
            {
                throw new SubscriptionException(400, "The requested subscription plan is not available.");
            }

            var customerId = await EnsureCustomerAsync(profile, token, cancellationToken);
            var subscriptionReference = BuildSubscriptionReference(profile.UserIdentity, plan.Handle);
            var (claim, claimCreated) = await TryClaimSubscriptionAsync(
                profile.UserIdentity, plan.Handle, subscriptionReference, token);

            if (!claimCreated)
            {
                var existingLookup = await LookupSubscriptionByReferenceAsync(claim.Reference, token);
                if (existingLookup.Status == LookupStatus.Found && existingLookup.Subscription is not null)
                {
                    if (existingLookup.Subscription.Id is int existingId &&
                        (claim.MaxioSubscriptionId != existingId || claim.State != MaxioClaimStates.Ready))
                    {
                        claim.MarkReady(existingId);
                        await TrySaveAsync(token);
                    }

                    return new SubscribeResult(MapSubscription(existingLookup.Subscription, plan.Handle, plan), false);
                }

                if (existingLookup.Status == LookupStatus.Indeterminate)
                {
                    throw new SubscriptionException(503, "Unable to confirm the existing subscription state. Please retry.");
                }

                if (claim.State == MaxioClaimStates.Claimed)
                {
                    throw new SubscriptionException(409, "A subscription request is already in progress. Please retry.");
                }

                await ReleaseSubscriptionClaimAsync(claim);
                var reclaimed = new MaxioSubscriptionClaim(profile.UserIdentity, plan.Handle, subscriptionReference);
                _db.MaxioSubscriptionClaims.Add(reclaimed);
                try
                {
                    await _db.SaveChangesAsync(token);
                }
                catch (Exception ex) when (IsDuplicateKeyConflict(ex))
                {
                    _db.Entry(reclaimed).State = EntityState.Detached;
                    throw new SubscriptionException(409, "A subscription request is already in progress. Please retry.");
                }

                claim = reclaimed;
            }

            var preCreateLookup = await LookupSubscriptionByReferenceAsync(claim.Reference, token);
            if (preCreateLookup.Status == LookupStatus.Found && preCreateLookup.Subscription is not null)
            {
                if (preCreateLookup.Subscription.Id is int existingId)
                {
                    claim.MarkReady(existingId);
                    await TrySaveAsync(token);
                }

                return new SubscribeResult(MapSubscription(preCreateLookup.Subscription, plan.Handle, plan), false);
            }

            if (preCreateLookup.Status == LookupStatus.Indeterminate)
            {
                await ReleaseSubscriptionClaimAsync(claim);
                throw new SubscriptionException(503, "Unable to confirm whether the subscription already exists. Please retry.");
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
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = subscriptionReference,
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    token);

                if (response.Subscription is null)
                {
                    return await ReconcileCreatedSubscriptionAsync(claim, plan, subscriptionReference, cancellationToken);
                }

                var subscription = response.Subscription;
                if (subscription.Id is int subscriptionId)
                {
                    claim.MarkReady(subscriptionId);
                    await _db.SaveChangesAsync(token);
                }
                else
                {
                    claim.MarkUnknown();
                    await TrySaveAsync(CancellationToken.None);
                }

                return new SubscribeResult(MapSubscription(subscription, plan.Handle, plan), true);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var lookup = await LookupSubscriptionByReferenceAsync(subscriptionReference, token);
                    if (lookup.Status == LookupStatus.Found && lookup.Subscription is not null)
                    {
                        if (lookup.Subscription.Id is int id)
                        {
                            claim.MarkReady(id);
                            await TrySaveAsync(CancellationToken.None);
                        }

                        return new SubscribeResult(MapSubscription(lookup.Subscription, plan.Handle, plan), true);
                    }

                    if (lookup.Status == LookupStatus.Indeterminate)
                    {
                        claim.MarkUnknown();
                        await TrySaveAsync(CancellationToken.None);
                        throw new SubscriptionException(503, "Unable to confirm the subscription state. Please retry.");
                    }
                }

                await ReleaseSubscriptionClaimAsync(claim);
                throw new SubscriptionException(
                    MapProviderStatus(ex.StatusCode),
                    $"The billing provider rejected the subscription: {DescribeCreateSubscriptionError(ex.Error)}");
            }
            catch (AuthSchemeException ex)
            {
                await ReleaseSubscriptionClaimAsync(claim);
                _logger.LogError(ex, "Maxio authentication failed creating a subscription.");
                throw new SubscriptionException(502, "Billing provider credentials are not configured correctly.");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
            {
                return await ReconcileCreatedSubscriptionAsync(claim, plan, subscriptionReference, cancellationToken);
            }
            catch (ResponseDeserializationException ex)
            {
                await ReleaseSubscriptionClaimAsync(claim);
                _logger.LogWarning(ex, "Maxio subscription creation returned an unreadable error response with HTTP {StatusCode}.", (int)ex.StatusCode);
                throw new SubscriptionException(MapProviderStatus(ex.StatusCode), "The billing provider rejected the subscription request.");
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Maxio subscription creation connection failure; reconciling.");
                return await ReconcileCreatedSubscriptionAsync(claim, plan, subscriptionReference, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Maxio subscription creation timed out; reconciling.");
                return await ReconcileCreatedSubscriptionAsync(claim, plan, subscriptionReference, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider timed out.");
        }
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userIdentity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userIdentity))
        {
            throw new SubscriptionException(401, "Authenticated user identity is required.");
        }

        using var budget = CreateBudget(cancellationToken, TotalBudget);
        var token = budget.Token;

        try
        {
            var customerId = await ResolveCustomerIdForReadAsync(userIdentity, token);
            if (customerId is null)
            {
                return new MySubscriptionsResult(Array.Empty<SubscriptionDto>(), false);
            }

            var subscriptions = new List<SubscriptionDto>();
            var truncated = false;

            for (var page = 1; page <= MaxPages; page++)
            {
                IReadOnlyList<SubscriptionResponse> items;
                try
                {
                    items = await _client.Subscriptions.ListSubscriptions(
                        new ListSubscriptionsRequest
                        {
                            CustomerId = customerId.Value,
                            Page = page,
                            PerPage = PageSize
                        },
                        cancellationToken: token);
                }
                catch (ApiException<RawError> ex)
                {
                    _logger.LogWarning("Maxio subscription listing failed with HTTP {StatusCode}.", (int)ex.StatusCode);
                    throw new SubscriptionException(
                        MapProviderStatus(ex.StatusCode),
                        "Unable to load subscriptions from the billing provider.");
                }
                catch (SdkException ex)
                {
                    throw TranslateReadFailure("load subscriptions", ex);
                }

                foreach (var item in items)
                {
                    if (item.Subscription is not null)
                    {
                        subscriptions.Add(MapSubscription(item.Subscription, null, null));
                    }
                }

                if (items.Count < PageSize)
                {
                    truncated = false;
                    break;
                }

                if (page == MaxPages)
                {
                    truncated = true;
                }
            }

            return new MySubscriptionsResult(subscriptions, truncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider timed out.");
        }
    }

    private async Task<SubscriptionPlanListResult> GetPlansInternalAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var familyId = $"handle:{_settings.ProductFamilyHandle}";

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                if (ex.Error.TryGetString(out var message))
                {
                    _logger.LogWarning("Maxio plan listing returned HTTP {StatusCode}: {Error}", (int)ex.StatusCode, message);
                }
                else
                {
                    _logger.LogWarning("Maxio plan listing failed with HTTP {StatusCode}.", (int)ex.StatusCode);
                }

                throw new SubscriptionException(
                    MapProviderStatus(ex.StatusCode),
                    "Unable to load subscription plans from the billing provider.");
            }
            catch (SdkException ex)
            {
                throw TranslateReadFailure("load subscription plans", ex);
            }

            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                if (plans.Any(p => string.Equals(p.Handle, product.Handle, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (items.Count < PageSize)
            {
                truncated = false;
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        return new SubscriptionPlanListResult(plans, truncated);
    }

    private async Task<int?> ResolveCustomerIdForReadAsync(string userIdentity, CancellationToken token)
    {
        var existing = await _db.MaxioCustomers.FindAsync(new object[] { userIdentity }, token);
        if (existing?.MaxioCustomerId is int mappedId)
        {
            return mappedId;
        }

        var lookup = await LookupCustomerByReferenceAsync(userIdentity, token);
        if (lookup.Status == LookupStatus.Found)
        {
            return lookup.CustomerId;
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            return null;
        }

        throw new SubscriptionException(503, "Unable to confirm the billing customer state.");
    }

    private async Task<int> EnsureCustomerAsync(CustomerProfile profile, CancellationToken token, CancellationToken requestAborted)
    {
        var existing = await _db.MaxioCustomers.FindAsync(new object[] { profile.UserIdentity }, token);
        if (existing is not null)
        {
            if (existing.MaxioCustomerId is int existingId)
            {
                return existingId;
            }

            var existingLookup = await LookupCustomerByReferenceAsync(profile.UserIdentity, token);
            if (existingLookup.Status == LookupStatus.Found)
            {
                existing.MarkReady(existingLookup.CustomerId!.Value);
                await _db.SaveChangesAsync(token);
                return existingLookup.CustomerId.Value;
            }

            if (existingLookup.Status == LookupStatus.Indeterminate)
            {
                existing.MarkUnknown();
                await TrySaveAsync(token);
                throw new SubscriptionException(503, "Unable to confirm the billing customer state.");
            }

            if (existing.State == MaxioClaimStates.Claimed)
            {
                throw new SubscriptionException(409, "Customer provisioning is already in progress. Please retry.");
            }

            await ReleaseCustomerClaimAsync(existing);
        }

        var initialLookup = await LookupCustomerByReferenceAsync(profile.UserIdentity, token);
        if (initialLookup.Status == LookupStatus.Found)
        {
            var mapping = new MaxioCustomerMapping(profile.UserIdentity, profile.UserIdentity);
            mapping.MarkReady(initialLookup.CustomerId!.Value);
            _db.MaxioCustomers.Add(mapping);
            await TrySaveAsync(token);
            return initialLookup.CustomerId.Value;
        }

        if (initialLookup.Status == LookupStatus.Indeterminate)
        {
            throw new SubscriptionException(503, "Unable to confirm whether a billing customer exists.");
        }

        var claim = new MaxioCustomerMapping(profile.UserIdentity, profile.UserIdentity);
        _db.MaxioCustomers.Add(claim);
        try
        {
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (IsDuplicateKeyConflict(ex))
        {
            _logger.LogWarning(ex, "Customer claim already exists for user.");
            _db.Entry(claim).State = EntityState.Detached;
            var row = await _db.MaxioCustomers.FindAsync(new object[] { profile.UserIdentity }, token);
            if (row?.MaxioCustomerId is int id)
            {
                return id;
            }

            var lookup = await LookupCustomerByReferenceAsync(profile.UserIdentity, token);
            if (lookup.Status == LookupStatus.Found)
            {
                if (row is not null)
                {
                    row.MarkReady(lookup.CustomerId!.Value);
                    await TrySaveAsync(token);
                }

                return lookup.CustomerId!.Value;
            }

            if (lookup.Status == LookupStatus.NotFound)
            {
                throw new SubscriptionException(409, "Customer provisioning is already in progress. Please retry.");
            }

            if (row is not null)
            {
                row.MarkUnknown();
                await TrySaveAsync(CancellationToken.None);
            }

            throw new SubscriptionException(503, "Unable to confirm the billing customer state.");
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
                            FirstName = profile.FirstName,
                            LastName = profile.LastName,
                            Email = profile.Email,
                            Reference = profile.UserIdentity
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token);

            if (response.Customer?.Id is not int customerId)
            {
                return await ReconcileCreatedCustomerAsync(claim, profile, requestAborted);
            }

            claim.MarkReady(customerId);
            await _db.SaveChangesAsync(token);
            return customerId;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var lookup = await LookupCustomerByReferenceAsync(profile.UserIdentity, token);
                if (lookup.Status == LookupStatus.Found)
                {
                    claim.MarkReady(lookup.CustomerId!.Value);
                    await TrySaveAsync(CancellationToken.None);
                return lookup.CustomerId!.Value;
                }

                if (lookup.Status == LookupStatus.Indeterminate)
                {
                    claim.MarkUnknown();
                    await TrySaveAsync(CancellationToken.None);
                    throw new SubscriptionException(503, "Unable to confirm the billing customer state.");
                }
            }

            await ReleaseCustomerClaimAsync(claim);
            throw new SubscriptionException(
                MapProviderStatus(ex.StatusCode),
                $"The billing provider rejected the customer: {DescribeCreateCustomerError(ex.Error)}");
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            _logger.LogError(ex, "Maxio authentication failed creating a customer.");
            throw new SubscriptionException(502, "Billing provider credentials are not configured correctly.");
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await ReconcileCreatedCustomerAsync(claim, profile, requestAborted);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            _logger.LogWarning(ex, "Maxio customer creation returned an unreadable error response with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new SubscriptionException(MapProviderStatus(ex.StatusCode), "The billing provider rejected the customer request.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio customer creation connection failure; reconciling.");
            return await ReconcileCreatedCustomerAsync(claim, profile, requestAborted);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio customer creation timed out; reconciling.");
            return await ReconcileCreatedCustomerAsync(claim, profile, requestAborted);
        }
    }

    private async Task<int> ReconcileCreatedCustomerAsync(
        MaxioCustomerMapping claim,
        CustomerProfile profile,
        CancellationToken requestAborted)
    {
        CustomerLookupResult lookup;
        try
        {
            using var reconcileBudget = CreateBudget(requestAborted, ReconcileBudget);
            lookup = await LookupCustomerByReferenceAsync(profile.UserIdentity, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            lookup = new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }

        if (lookup.Status == LookupStatus.Found)
        {
            claim.MarkReady(lookup.CustomerId!.Value);
            await TrySaveAsync(CancellationToken.None);
            return lookup.CustomerId!.Value;
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            await ReleaseCustomerClaimAsync(claim);
            throw new SubscriptionException(503, "The billing provider did not create the customer. Please retry.");
        }

        claim.MarkUnknown();
        await TrySaveAsync(CancellationToken.None);
        throw new SubscriptionException(503, "The billing customer outcome could not be confirmed. Please retry.");
    }

    private async Task<SubscribeResult> ReconcileCreatedSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanDto plan,
        string subscriptionReference,
        CancellationToken requestAborted)
    {
        SubscriptionLookupResult lookup;
        try
        {
            using var reconcileBudget = CreateBudget(requestAborted, ReconcileBudget);
            lookup = await LookupSubscriptionByReferenceAsync(subscriptionReference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            lookup = new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }

        if (lookup.Status == LookupStatus.Found && lookup.Subscription is not null)
        {
            if (lookup.Subscription.Id is int id)
            {
                claim.MarkReady(id);
            }
            else
            {
                claim.MarkUnknown();
            }

            await TrySaveAsync(CancellationToken.None);
            return new SubscribeResult(MapSubscription(lookup.Subscription, plan.Handle, plan), true);
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw new SubscriptionException(503, "The billing provider did not create the subscription. Please retry.");
        }

        claim.MarkUnknown();
        await TrySaveAsync(CancellationToken.None);
        throw new SubscriptionException(503, "The subscription outcome could not be confirmed. Please retry.");
    }

    private async Task<CustomerLookupResult> LookupCustomerByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);

            return response.Customer?.Id is int id
                ? new CustomerLookupResult(LookupStatus.Found, id)
                : new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new CustomerLookupResult(LookupStatus.NotFound, null);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio customer lookup failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            return new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio customer lookup returned an unreadable response with HTTP {StatusCode}.", (int)ex.StatusCode);
            return new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio customer lookup connection failure.");
            return new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio authentication failed during customer lookup.");
            return new CustomerLookupResult(LookupStatus.Indeterminate, null);
        }
    }

    private async Task<SubscriptionLookupResult> LookupSubscriptionByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);

            return response.Subscription is not null
                ? new SubscriptionLookupResult(LookupStatus.Found, response.Subscription)
                : new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
            {
                return new SubscriptionLookupResult(LookupStatus.NotFound, null);
            }

            _logger.LogWarning("Maxio subscription lookup failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            return new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription lookup returned an unreadable response with HTTP {StatusCode}.", (int)ex.StatusCode);
            return new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription lookup connection failure.");
            return new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio authentication failed during subscription lookup.");
            return new SubscriptionLookupResult(LookupStatus.Indeterminate, null);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Created)> TryClaimSubscriptionAsync(
        string userIdentity,
        string planHandle,
        string reference,
        CancellationToken token)
    {
        var existing = await _db.MaxioSubscriptionClaims.FindAsync(new object[] { userIdentity, planHandle }, token);
        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = new MaxioSubscriptionClaim(userIdentity, planHandle, reference);
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(token);
            return (claim, true);
        }
        catch (Exception ex) when (IsDuplicateKeyConflict(ex))
        {
            _logger.LogWarning(ex, "Subscription claim already exists for user and plan.");
            _db.Entry(claim).State = EntityState.Detached;
            var row = await _db.MaxioSubscriptionClaims.FindAsync(new object[] { userIdentity, planHandle }, token);
            if (row is not null)
            {
                return (row, false);
            }

            throw new SubscriptionException(409, "A subscription request is already in progress. Please retry.");
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerMapping claim)
    {
        try
        {
            _db.MaxioCustomers.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release customer claim.");
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release subscription claim.");
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task TrySaveAsync(CancellationToken token)
    {
        try
        {
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Maxio claim state.");
        }
    }

    private SubscriptionException TranslateReadFailure(string action, SdkException exception)
    {
        if (exception is ApiException apiException)
        {
            _logger.LogWarning("Maxio {Action} failed with HTTP {StatusCode}.", action, (int)apiException.StatusCode);
            return new SubscriptionException(
                MapProviderStatus(apiException.StatusCode),
                $"Unable to {action} from the billing provider.");
        }

        if (exception is SdkTimeoutException)
        {
            return new SubscriptionException(504, "The billing provider timed out.");
        }

        if (exception is SdkConnectionException connectionException)
        {
            _logger.LogWarning(connectionException, "Maxio {Action} connection failure.", action);
            return new SubscriptionException(502, "Unable to reach the billing provider.");
        }

        if (exception is AuthSchemeException authException)
        {
            _logger.LogError(authException, "Maxio authentication failed during {Action}.", action);
            return new SubscriptionException(502, "Billing provider credentials are not configured correctly.");
        }

        _logger.LogWarning(exception, "Maxio {Action} failed.", action);
        return new SubscriptionException(502, "The billing provider request failed.");
    }

    private static string DescribeCreateSubscriptionError(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model) && model.Errors.Count > 0)
        {
            return string.Join("; ", model.Errors);
        }

        return "The request was rejected.";
    }

    private static string DescribeCreateCustomerError(CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            if (model.Errors.TryGetCustomerError(out var customerError) &&
                !string.IsNullOrWhiteSpace(customerError.Customer))
            {
                return customerError.Customer;
            }

            if (model.Errors.TryGetListOfString(out var errors) && errors.Count > 0)
            {
                return string.Join("; ", errors);
            }
        }

        return "The request was rejected.";
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit?.Value
        };
    }

    private static SubscriptionDto MapSubscription(
        Subscription subscription,
        string? fallbackHandle,
        SubscriptionPlanDto? plan)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? plan?.PriceInCents;

        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = product?.Handle ?? plan?.Handle ?? fallbackHandle,
            PlanName = product?.Name ?? plan?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            State = subscription.State?.Value,
            NextBillingDate = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static string BuildSubscriptionReference(string userIdentity, string planHandle)
    {
        return $"eshop-{planHandle}-{userIdentity}";
    }

    private static int MapProviderStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403)
        {
            return 502;
        }

        if (code == 429)
        {
            return 503;
        }

        if (code is >= 400 and < 500)
        {
            return code;
        }

        return 502;
    }

    private static bool IsSuccess(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 200 and < 300;
    }

    private static bool IsDuplicateKeyConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateException)
            {
                return true;
            }

            if (current is ArgumentException &&
                current.Message.Contains("same key", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current is InvalidOperationException &&
                (current.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("same key", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static CancellationTokenSource CreateBudget(CancellationToken cancellationToken, TimeSpan budget)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(budget);
        return cts;
    }

    private enum LookupStatus
    {
        Found,
        NotFound,
        Indeterminate
    }

    private readonly record struct CustomerLookupResult(LookupStatus Status, int? CustomerId);

    private readonly record struct SubscriptionLookupResult(LookupStatus Status, Subscription? Subscription);
}
