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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioCreateCustomer = MaxioAdvancedBilling.Models.CreateCustomer;
using MaxioCreateSubscription = MaxioAdvancedBilling.Models.CreateSubscription;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    private static readonly TimeSpan PlansBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MySubscriptionsBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StalePendingClaimAge = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioBillingSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlanCatalogResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken, PlansBudget);
        return await LoadPlansAsync(correlationId, budget, cancellationToken);
    }

    public async Task<SubscriptionSummaryResult> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken, SubscribeBudget);

        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(planHandle))
        {
            return new SubscriptionSummaryResult(null, new BillingFailure(
                BillingFailureKind.InvalidRequest,
                "A plan handle and an authenticated user with an email address are required."));
        }

        try
        {
            var catalogResult = await LoadPlansAsync(correlationId, budget, cancellationToken);
            if (catalogResult.Failure is not null)
            {
                return new SubscriptionSummaryResult(null, catalogResult.Failure);
            }

            var requestedHandle = planHandle.Trim();
            var plan = catalogResult.Catalog!.Plans.FirstOrDefault(p =>
                string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                _logger.LogWarning(
                    "Subscription rejected because plan handle is not in the configured catalog. CorrelationId={CorrelationId} PlanHandle={PlanHandle}",
                    correlationId,
                    requestedHandle);
                return new SubscriptionSummaryResult(null, new BillingFailure(
                    BillingFailureKind.InvalidRequest,
                    "The requested plan is not available."));
            }

            var customerResult = await GetOrCreateCustomerAsync(userId, email, userName, correlationId, budget, cancellationToken);
            if (customerResult.Failure is not null)
            {
                return new SubscriptionSummaryResult(null, customerResult.Failure);
            }

            return await GetOrCreateSubscriptionAsync(
                userId,
                plan,
                customerResult.CustomerId!.Value,
                correlationId,
                budget,
                cancellationToken);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Subscription request exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionSummaryResult(null, ProviderUnavailable("The billing provider did not respond in time."));
        }
    }

    public async Task<SubscriptionListResult> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken, MySubscriptionsBudget);

        if (string.IsNullOrWhiteSpace(userId))
        {
            return new SubscriptionListResult(null, new BillingFailure(
                BillingFailureKind.InvalidRequest,
                "An authenticated user is required."));
        }

        try
        {
            var customerId = await ResolveCustomerIdAsync(userId, correlationId, budget, cancellationToken);
            if (customerId is null)
            {
                return new SubscriptionListResult(Array.Empty<SubscriptionSummaryDto>(), null);
            }

            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                new RequestOptions { MaxRetries = 2 },
                budget.Token);

            var subscriptions = response
                .Select(item => item.Subscription)
                .Where(subscription => subscription is not null)
                .Select(subscription => MapSubscription(subscription!, null, customerId.Value, string.Empty))
                .ToList();

            _logger.LogInformation(
                "Loaded customer subscriptions. CorrelationId={CorrelationId} CustomerId={CustomerId} SubscriptionCount={SubscriptionCount}",
                correlationId,
                customerId.Value,
                subscriptions.Count);

            return new SubscriptionListResult(subscriptions, null);
        }
        catch (BillingProviderLookupException ex)
        {
            return new SubscriptionListResult(null, ex.Failure);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new SubscriptionListResult(Array.Empty<SubscriptionSummaryDto>(), null);
            }

            return new SubscriptionListResult(null, MapRawApiFailure(ex.StatusCode, ex.Error, "Could not load subscriptions."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions returned an unreadable body. CorrelationId={CorrelationId} Status={StatusCode}", correlationId, (int)ex.StatusCode);
            return new SubscriptionListResult(null, MapUnreadableFailure(ex.StatusCode, "Could not load subscriptions."));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions timed out. CorrelationId={CorrelationId} Timeout={Timeout}", correlationId, ex.Timeout);
            return new SubscriptionListResult(null, ProviderUnavailable("The billing provider timed out."));
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions connection failed. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionListResult(null, ProviderUnavailable("The billing provider could not be reached."));
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured correctly. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionListResult(null, ProviderUnavailable("The billing provider is not configured correctly."));
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Loading subscriptions exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionListResult(null, ProviderUnavailable("The billing provider did not respond in time."));
        }
    }

    private async Task<SubscriptionPlanCatalogResult> LoadPlansAsync(
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var page = 1;
        var truncated = false;

        try
        {
            while (true)
            {
                var response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    new RequestOptions { MaxRetries = 2 },
                    budget.Token);

                foreach (var item in response)
                {
                    var product = item.Product;
                    if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    {
                        continue;
                    }

                    plans.Add(MapPlan(product));
                }

                if (response.Count < PlansPerPage)
                {
                    break;
                }

                if (page >= MaxPlanPages)
                {
                    truncated = true;
                    _logger.LogWarning(
                        "Plan catalog truncated at page cap. CorrelationId={CorrelationId} MaxPages={MaxPages}",
                        correlationId,
                        MaxPlanPages);
                    break;
                }

                page++;
            }

            _logger.LogInformation(
                "Loaded subscription plans. CorrelationId={CorrelationId} PlanCount={PlanCount} Truncated={Truncated}",
                correlationId,
                plans.Count,
                truncated);

            return new SubscriptionPlanCatalogResult(new SubscriptionPlanCatalog(plans, truncated), null);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var details = ExtractProductFamilyError(ex.Error);
            _logger.LogWarning(ex, "Maxio ListProductsForProductFamily failed. CorrelationId={CorrelationId} Status={StatusCode}", correlationId, (int)ex.StatusCode);
            return new SubscriptionPlanCatalogResult(null, MapTypedFailure(ex.StatusCode, details, "Could not load subscription plans."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily returned an unreadable body. CorrelationId={CorrelationId} Status={StatusCode}", correlationId, (int)ex.StatusCode);
            return new SubscriptionPlanCatalogResult(null, MapUnreadableFailure(ex.StatusCode, "Could not load subscription plans."));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily timed out. CorrelationId={CorrelationId} Timeout={Timeout}", correlationId, ex.Timeout);
            return new SubscriptionPlanCatalogResult(null, ProviderUnavailable("The billing provider timed out."));
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily connection failed. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionPlanCatalogResult(null, ProviderUnavailable("The billing provider could not be reached."));
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured correctly. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionPlanCatalogResult(null, ProviderUnavailable("The billing provider is not configured correctly."));
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            _logger.LogWarning("Loading plans exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionPlanCatalogResult(null, ProviderUnavailable("The billing provider did not respond in time."));
        }
    }

    private async Task<CustomerProvisionResult> GetOrCreateCustomerAsync(
        string userId,
        string email,
        string userName,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        var reference = userId;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var claim = new MaxioCustomerClaim
            {
                UserId = userId,
                Reference = reference,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            var inserted = await TryInsertCustomerClaimAsync(claim, budget.Token);
            if (!inserted)
            {
                var existing = await LoadCustomerClaimAsync(userId, budget.Token);
                if (existing is null)
                {
                    continue;
                }

                if (existing.Status == MaxioClaimStatus.Completed && existing.MaxioCustomerId is not null)
                {
                    return new CustomerProvisionResult(existing.MaxioCustomerId.Value, null);
                }

                if (existing.Status == MaxioClaimStatus.Pending
                    && DateTimeOffset.UtcNow - existing.UpdatedAt < StalePendingClaimAge)
                {
                    return new CustomerProvisionResult(null, new BillingFailure(
                        BillingFailureKind.Conflict,
                        "Customer provisioning for this account is already in progress."));
                }

                var settled = await ReconcileExistingCustomerClaimAsync(existing, reference, correlationId, budget, callerToken);
                if (settled is not null)
                {
                    return settled;
                }

                continue;
            }

            var recovery = await LookupCustomerAsync(reference, budget.Token);
            if (recovery.CustomerId is not null)
            {
                await CompleteCustomerClaimAsync(claim, recovery.CustomerId.Value);
                return new CustomerProvisionResult(recovery.CustomerId.Value, null);
            }

            if (recovery.Failure is not null)
            {
                await ReleaseCustomerClaimAsync(claim);
                return new CustomerProvisionResult(null, recovery.Failure);
            }

            try
            {
                var response = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new MaxioCreateCustomer
                            {
                                FirstName = DeriveFirstName(userName),
                                LastName = DeriveLastName(userName),
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    budget.Token);

                var customerId = response.Customer.Id;
                if (customerId is null)
                {
                    return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
                }

                await CompleteCustomerClaimAsync(claim, customerId.Value);
                _logger.LogInformation(
                    "Maxio customer ready. CorrelationId={CorrelationId} UserId={UserId} CustomerId={CustomerId}",
                    correlationId,
                    userId,
                    customerId.Value);
                return new CustomerProvisionResult(customerId.Value, null);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                return await HandleCreateCustomerErrorAsync(claim, reference, ex, correlationId, budget, callerToken);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Maxio CreateCustomer returned an unreadable body. CorrelationId={CorrelationId} Status={StatusCode}", correlationId, (int)ex.StatusCode);
                if (IsAmbiguousStatus(ex.StatusCode))
                {
                    return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
                }

                await ReleaseCustomerClaimAsync(claim);
                return new CustomerProvisionResult(null, MapUnreadableFailure(ex.StatusCode, "Could not create the billing customer."));
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogError(ex, "Maxio CreateCustomer timed out. CorrelationId={CorrelationId} Timeout={Timeout}", correlationId, ex.Timeout);
                return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Maxio CreateCustomer connection failed. CorrelationId={CorrelationId}", correlationId);
                return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio credentials are not configured correctly. CorrelationId={CorrelationId}", correlationId);
                await ReleaseCustomerClaimAsync(claim);
                return new CustomerProvisionResult(null, ProviderUnavailable("The billing provider is not configured correctly."));
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                _logger.LogWarning("Maxio CreateCustomer exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
                return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
            }
        }

        return new CustomerProvisionResult(null, new BillingFailure(
            BillingFailureKind.Conflict,
            "Customer provisioning for this account is already in progress."));
    }

    private async Task<CustomerProvisionResult> HandleCreateCustomerErrorAsync(
        MaxioCustomerClaim claim,
        string reference,
        ApiException<CreateCustomerError> ex,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var details = ExtractCustomerError(ex.Error);
            var lookup = await LookupCustomerAsync(reference, budget.Token);
            if (lookup.CustomerId is not null)
            {
                await CompleteCustomerClaimAsync(claim, lookup.CustomerId.Value);
                return new CustomerProvisionResult(lookup.CustomerId.Value, null);
            }

            if (lookup.Failure is null)
            {
                await ReleaseCustomerClaimAsync(claim);
                _logger.LogWarning(
                    "Maxio CreateCustomer rejected the request. CorrelationId={CorrelationId} Status={StatusCode}",
                    correlationId,
                    (int)ex.StatusCode);
                return new CustomerProvisionResult(null, MapTypedFailure(ex.StatusCode, details, "The billing provider rejected the customer."));
            }

            return await MarkCustomerUnknownAsync(claim, lookup.Failure);
        }

        _logger.LogWarning(
            ex,
            "Maxio CreateCustomer failed. CorrelationId={CorrelationId} Status={StatusCode}",
            correlationId,
            (int)ex.StatusCode);

        if (IsAmbiguousStatus(ex.StatusCode))
        {
            return await ReconcileCustomerAfterAmbiguousAsync(claim, reference, correlationId, budget, callerToken);
        }

        var errorDetails = ExtractCustomerError(ex.Error);
        await ReleaseCustomerClaimAsync(claim);
        return new CustomerProvisionResult(null, MapTypedFailure(ex.StatusCode, errorDetails, "Could not create the billing customer."));
    }

    private async Task<CustomerProvisionResult> ReconcileCustomerAfterAmbiguousAsync(
        MaxioCustomerClaim claim,
        string reference,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        using var reconcileBudget = CreateReconcileBudget(budget, callerToken);
        CustomerLookupResult lookup;
        try
        {
            lookup = await LookupCustomerAsync(reference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            lookup = new CustomerLookupResult(null, false, ProviderUnavailable("Customer creation outcome is unknown."));
        }

        if (lookup.CustomerId is not null)
        {
            await CompleteCustomerClaimAsync(claim, lookup.CustomerId.Value);
            _logger.LogWarning(
                "Reconciled customer after ambiguous write. CorrelationId={CorrelationId} CustomerId={CustomerId}",
                correlationId,
                lookup.CustomerId.Value);
            return new CustomerProvisionResult(lookup.CustomerId.Value, null);
        }

        if (lookup.Failure is null)
        {
            await ReleaseCustomerClaimAsync(claim);
            return new CustomerProvisionResult(null, ProviderUnavailable("The billing provider did not create the customer."));
        }

        return await MarkCustomerUnknownAsync(claim, lookup.Failure);
    }

    private async Task<CustomerProvisionResult?> ReconcileExistingCustomerClaimAsync(
        MaxioCustomerClaim existing,
        string reference,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        using var reconcileBudget = CreateReconcileBudget(budget, callerToken);
        CustomerLookupResult lookup;
        try
        {
            lookup = await LookupCustomerAsync(reference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return new CustomerProvisionResult(null, ProviderUnavailable("Customer provisioning outcome is unknown."));
        }

        if (lookup.CustomerId is not null)
        {
            await CompleteCustomerClaimAsync(existing, lookup.CustomerId.Value);
            _logger.LogWarning(
                "Settled existing customer claim. CorrelationId={CorrelationId} CustomerId={CustomerId}",
                correlationId,
                lookup.CustomerId.Value);
            return new CustomerProvisionResult(lookup.CustomerId.Value, null);
        }

        if (lookup.Failure is null)
        {
            await ReleaseCustomerClaimAsync(existing);
            return null;
        }

        return await MarkCustomerUnknownAsync(existing, lookup.Failure);
    }

    private async Task<CustomerProvisionResult> MarkCustomerUnknownAsync(MaxioCustomerClaim claim, BillingFailure failure)
    {
        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveCustomerClaimAsync(claim);
        return new CustomerProvisionResult(null, failure);
    }

    private async Task<CustomerLookupResult> LookupCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                new RequestOptions { MaxRetries = 2 },
                cancellationToken);

            var customerId = response.Customer.Id;
            if (customerId is null)
            {
                return new CustomerLookupResult(null, false, ProviderUnavailable("The billing provider returned a customer without an identifier."));
            }

            return new CustomerLookupResult(customerId.Value, false, null);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new CustomerLookupResult(null, true, null);
        }
        catch (ApiException<RawError> ex)
        {
            return new CustomerLookupResult(null, false, MapRawApiFailure(ex.StatusCode, ex.Error, "Could not look up the billing customer."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference returned an unreadable body. Status={StatusCode}", (int)ex.StatusCode);
            return new CustomerLookupResult(null, false, MapUnreadableFailure(ex.StatusCode, "Could not look up the billing customer."));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference timed out. Timeout={Timeout}", ex.Timeout);
            return new CustomerLookupResult(null, false, ProviderUnavailable("The billing provider timed out."));
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference connection failed.");
            return new CustomerLookupResult(null, false, ProviderUnavailable("The billing provider could not be reached."));
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured correctly.");
            return new CustomerLookupResult(null, false, ProviderUnavailable("The billing provider is not configured correctly."));
        }
    }

    private async Task<SubscriptionSummaryResult> GetOrCreateSubscriptionAsync(
        string userId,
        SubscriptionPlanDto plan,
        int customerId,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        var reference = BuildSubscriptionReference(userId, plan.Handle);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var claim = new MaxioSubscriptionClaim
            {
                UserId = userId,
                PlanHandle = plan.Handle,
                Reference = reference,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            var inserted = await TryInsertSubscriptionClaimAsync(claim, budget.Token);
            if (!inserted)
            {
                var existing = await LoadSubscriptionClaimAsync(userId, plan.Handle, budget.Token);
                if (existing is null)
                {
                    continue;
                }

                if (existing.Status == MaxioClaimStatus.Completed && existing.MaxioSubscriptionId is not null)
                {
                    return await LoadExistingSubscriptionAsync(existing, plan, customerId, correlationId, budget, callerToken);
                }

                if (existing.Status == MaxioClaimStatus.Pending
                    && DateTimeOffset.UtcNow - existing.UpdatedAt < StalePendingClaimAge)
                {
                    return new SubscriptionSummaryResult(null, new BillingFailure(
                        BillingFailureKind.Conflict,
                        "A subscription to this plan is already being processed."));
                }

                var settled = await ReconcileExistingSubscriptionClaimAsync(existing, plan, customerId, correlationId, budget, callerToken);
                if (settled is not null)
                {
                    return settled;
                }

                continue;
            }

            var recovery = await LookupSubscriptionAsync(reference, budget.Token);
            if (recovery.Subscription is not null)
            {
                await CompleteSubscriptionClaimAsync(claim, recovery.Subscription.Id);
                return new SubscriptionSummaryResult(
                    MapSubscription(recovery.Subscription, plan, customerId, reference),
                    null);
            }

            if (recovery.Failure is not null)
            {
                await ReleaseSubscriptionClaimAsync(claim);
                return new SubscriptionSummaryResult(null, recovery.Failure);
            }

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new MaxioCreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = reference,
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    budget.Token);

                var subscription = response.Subscription;
                if (subscription is null || subscription.Id is null)
                {
                    return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
                }

                await CompleteSubscriptionClaimAsync(claim, subscription.Id);
                _logger.LogInformation(
                    "Maxio subscription created. CorrelationId={CorrelationId} UserId={UserId} CustomerId={CustomerId} SubscriptionId={SubscriptionId} PlanHandle={PlanHandle} State={State}",
                    correlationId,
                    userId,
                    customerId,
                    subscription.Id.Value,
                    plan.Handle,
                    subscription.State?.Value ?? string.Empty);

                return new SubscriptionSummaryResult(
                    MapSubscription(subscription, plan, customerId, reference),
                    null);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                return await HandleCreateSubscriptionErrorAsync(claim, plan, customerId, reference, ex, correlationId, budget, callerToken);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Maxio CreateSubscription returned an unreadable body. CorrelationId={CorrelationId} Status={StatusCode}", correlationId, (int)ex.StatusCode);
                if (IsAmbiguousStatus(ex.StatusCode))
                {
                    return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
                }

                await ReleaseSubscriptionClaimAsync(claim);
                return new SubscriptionSummaryResult(null, MapUnreadableFailure(ex.StatusCode, "Could not create the subscription."));
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogError(ex, "Maxio CreateSubscription timed out. CorrelationId={CorrelationId} Timeout={Timeout}", correlationId, ex.Timeout);
                return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Maxio CreateSubscription connection failed. CorrelationId={CorrelationId}", correlationId);
                return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio credentials are not configured correctly. CorrelationId={CorrelationId}", correlationId);
                await ReleaseSubscriptionClaimAsync(claim);
                return new SubscriptionSummaryResult(null, ProviderUnavailable("The billing provider is not configured correctly."));
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                _logger.LogWarning("Maxio CreateSubscription exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
                return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
            }
        }

        return new SubscriptionSummaryResult(null, new BillingFailure(
            BillingFailureKind.Conflict,
            "A subscription to this plan is already being processed."));
    }

    private async Task<SubscriptionSummaryResult> HandleCreateSubscriptionErrorAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanDto plan,
        int customerId,
        string reference,
        ApiException<CreateSubscriptionError> ex,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        var details = ExtractSubscriptionError(ex.Error);
        _logger.LogWarning(
            ex,
            "Maxio CreateSubscription failed. CorrelationId={CorrelationId} Status={StatusCode} PlanHandle={PlanHandle}",
            correlationId,
            (int)ex.StatusCode,
            plan.Handle);

        if (IsAmbiguousStatus(ex.StatusCode))
        {
            return await ReconcileSubscriptionAfterAmbiguousAsync(claim, plan, customerId, reference, correlationId, budget, callerToken);
        }

        await ReleaseSubscriptionClaimAsync(claim);
        return new SubscriptionSummaryResult(null, MapTypedFailure(ex.StatusCode, details, "Could not create the subscription."));
    }

    private async Task<SubscriptionSummaryResult> ReconcileSubscriptionAfterAmbiguousAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanDto plan,
        int customerId,
        string reference,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        using var reconcileBudget = CreateReconcileBudget(budget, callerToken);
        SubscriptionLookupResult lookup;
        try
        {
            lookup = await LookupSubscriptionAsync(reference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            lookup = new SubscriptionLookupResult(null, false, ProviderUnavailable("Subscription creation outcome is unknown."));
        }

        if (lookup.Subscription is not null)
        {
            await CompleteSubscriptionClaimAsync(claim, lookup.Subscription.Id);
            _logger.LogWarning(
                "Reconciled subscription after ambiguous write. CorrelationId={CorrelationId} SubscriptionId={SubscriptionId}",
                correlationId,
                lookup.Subscription.Id);
            return new SubscriptionSummaryResult(
                MapSubscription(lookup.Subscription, plan, customerId, reference),
                null);
        }

        if (lookup.Failure is null)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            return new SubscriptionSummaryResult(null, ProviderUnavailable("The billing provider did not create the subscription."));
        }

        return await MarkSubscriptionUnknownAsync(claim, lookup.Failure);
    }

    private async Task<SubscriptionSummaryResult?> ReconcileExistingSubscriptionClaimAsync(
        MaxioSubscriptionClaim existing,
        SubscriptionPlanDto plan,
        int customerId,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        using var reconcileBudget = CreateReconcileBudget(budget, callerToken);
        SubscriptionLookupResult lookup;
        try
        {
            lookup = await LookupSubscriptionAsync(existing.Reference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return new SubscriptionSummaryResult(null, ProviderUnavailable("Subscription outcome is unknown."));
        }

        if (lookup.Subscription is not null)
        {
            await CompleteSubscriptionClaimAsync(existing, lookup.Subscription.Id);
            _logger.LogWarning(
                "Settled existing subscription claim. CorrelationId={CorrelationId} SubscriptionId={SubscriptionId}",
                correlationId,
                lookup.Subscription.Id);
            return new SubscriptionSummaryResult(
                MapSubscription(lookup.Subscription, plan, customerId, existing.Reference),
                null);
        }

        if (lookup.Failure is null)
        {
            await ReleaseSubscriptionClaimAsync(existing);
            return null;
        }

        return await MarkSubscriptionUnknownAsync(existing, lookup.Failure);
    }

    private async Task<SubscriptionSummaryResult> LoadExistingSubscriptionAsync(
        MaxioSubscriptionClaim existing,
        SubscriptionPlanDto plan,
        int customerId,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        using var reconcileBudget = CreateReconcileBudget(budget, callerToken);
        SubscriptionLookupResult lookup;
        try
        {
            lookup = await LookupSubscriptionAsync(existing.Reference, reconcileBudget.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return new SubscriptionSummaryResult(null, ProviderUnavailable("Subscription outcome is unknown."));
        }

        if (lookup.Subscription is not null)
        {
            return new SubscriptionSummaryResult(
                MapSubscription(lookup.Subscription, plan, customerId, existing.Reference),
                null);
        }

        if (lookup.Failure is null)
        {
            return new SubscriptionSummaryResult(null, new BillingFailure(
                BillingFailureKind.Conflict,
                "A subscription to this plan is already recorded but was not found at the billing provider."));
        }

        return new SubscriptionSummaryResult(null, lookup.Failure);
    }

    private async Task<SubscriptionSummaryResult> MarkSubscriptionUnknownAsync(MaxioSubscriptionClaim claim, BillingFailure failure)
    {
        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveSubscriptionClaimAsync(claim);
        return new SubscriptionSummaryResult(null, failure);
    }

    private async Task<SubscriptionLookupResult> LookupSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                new RequestOptions { MaxRetries = 2 },
                cancellationToken);

            var subscription = response.Subscription;
            if (subscription is null || subscription.Id is null)
            {
                return new SubscriptionLookupResult(null, false, ProviderUnavailable("The billing provider returned no subscription identifier."));
            }

            return new SubscriptionLookupResult(subscription, false, null);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
            {
                return new SubscriptionLookupResult(null, true, null);
            }

            var raw = ex.Error.TryGetRawError(out var rawError) ? rawError : null;
            return new SubscriptionLookupResult(null, false, MapRawApiFailure(ex.StatusCode, raw, "Could not look up the subscription."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription returned an unreadable body. Status={StatusCode}", (int)ex.StatusCode);
            return new SubscriptionLookupResult(null, false, MapUnreadableFailure(ex.StatusCode, "Could not look up the subscription."));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription timed out. Timeout={Timeout}", ex.Timeout);
            return new SubscriptionLookupResult(null, false, ProviderUnavailable("The billing provider timed out."));
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription connection failed.");
            return new SubscriptionLookupResult(null, false, ProviderUnavailable("The billing provider could not be reached."));
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured correctly.");
            return new SubscriptionLookupResult(null, false, ProviderUnavailable("The billing provider is not configured correctly."));
        }
    }

    private async Task<int?> ResolveCustomerIdAsync(
        string userId,
        Guid correlationId,
        CancellationTokenSource budget,
        CancellationToken callerToken)
    {
        var claim = await LoadCustomerClaimAsync(userId, budget.Token);
        if (claim is not null && claim.Status == MaxioClaimStatus.Completed && claim.MaxioCustomerId is not null)
        {
            return claim.MaxioCustomerId;
        }

        var reference = claim?.Reference ?? userId;
        var lookup = await LookupCustomerAsync(reference, budget.Token);
        if (lookup.CustomerId is not null)
        {
            if (claim is not null)
            {
                await CompleteCustomerClaimAsync(claim, lookup.CustomerId.Value);
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                var newClaim = new MaxioCustomerClaim
                {
                    UserId = userId,
                    Reference = reference,
                    MaxioCustomerId = lookup.CustomerId.Value,
                    Status = MaxioClaimStatus.Completed,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                await TryInsertCustomerClaimAsync(newClaim, CancellationToken.None);
            }

            return lookup.CustomerId;
        }

        if (lookup.Failure is not null)
        {
            throw new BillingProviderLookupException(lookup.Failure);
        }

        return null;
    }

    private async Task<bool> TryInsertCustomerClaimAsync(MaxioCustomerClaim claim, CancellationToken cancellationToken)
    {
        foreach (var entry in _db.ChangeTracker.Entries<MaxioCustomerClaim>()
                     .Where(e => e.Entity.UserId == claim.UserId)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }

        _db.MaxioCustomerClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<bool> TryInsertSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        foreach (var entry in _db.ChangeTracker.Entries<MaxioSubscriptionClaim>()
                     .Where(e => e.Entity.UserId == claim.UserId && e.Entity.PlanHandle == claim.PlanHandle)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }

        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<MaxioCustomerClaim?> LoadCustomerClaimAsync(string userId, CancellationToken cancellationToken)
    {
        return await _db.MaxioCustomerClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
    }

    private async Task<MaxioSubscriptionClaim?> LoadSubscriptionClaimAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        return await _db.MaxioSubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId && x.PlanHandle == planHandle, cancellationToken);
    }

    private async Task CompleteCustomerClaimAsync(MaxioCustomerClaim claim, int customerId)
    {
        claim.MaxioCustomerId = customerId;
        claim.Status = MaxioClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveCustomerClaimAsync(claim);
    }

    private async Task SaveCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached)
            {
                _db.MaxioCustomerClaims.Update(claim);
            }

            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(ex, "Could not persist Maxio customer claim state. UserId={UserId}", claim.UserId);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        try
        {
            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(ex, "Could not release Maxio customer claim. UserId={UserId}", claim.UserId);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, int? subscriptionId)
    {
        claim.MaxioSubscriptionId = subscriptionId;
        claim.Status = MaxioClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveSubscriptionClaimAsync(claim);
    }

    private async Task SaveSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached)
            {
                _db.MaxioSubscriptionClaims.Update(claim);
            }

            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(
                ex,
                "Could not persist Maxio subscription claim state. UserId={UserId} PlanHandle={PlanHandle}",
                claim.UserId,
                claim.PlanHandle);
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
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(
                ex,
                "Could not release Maxio subscription claim. UserId={UserId} PlanHandle={PlanHandle}",
                claim.UserId,
                claim.PlanHandle);
        }
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        var priceInCents = product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            ProductId = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable
        };
    }

    private static SubscriptionSummaryDto MapSubscription(
        MaxioSubscription subscription,
        SubscriptionPlanDto? plan,
        int customerId,
        string reference)
    {
        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents ?? 0;
        var planHandle = subscription.Product?.Handle ?? plan?.Handle ?? string.Empty;
        return new SubscriptionSummaryDto
        {
            SubscriptionId = subscription.Id ?? 0,
            CustomerId = subscription.Customer?.Id ?? customerId,
            ProductId = subscription.Product?.Id ?? plan?.ProductId,
            PlanHandle = planHandle,
            PlanName = subscription.Product?.Name ?? plan?.Name ?? planHandle,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = subscription.Product?.Interval ?? plan?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value ?? plan?.IntervalUnit,
            State = subscription.State?.Value ?? string.Empty,
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            Reference = subscription.Reference ?? reference
        };
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        return $"eshop-sub-{userId}-{planHandle}";
    }

    private static string DeriveFirstName(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "eShop";
        }

        var localPart = userName.Split('@')[0];
        return string.IsNullOrWhiteSpace(localPart) ? "eShop" : Truncate(localPart, 64);
    }

    private static string DeriveLastName(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "Customer";
        }

        var parts = userName.Split('@', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
            ? Truncate(parts[1], 64)
            : "Customer";
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static CancellationTokenSource CreateBudget(CancellationToken callerToken, TimeSpan budget)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget);
        return cts;
    }

    private static CancellationTokenSource CreateReconcileBudget(
        CancellationTokenSource operationBudget,
        CancellationToken callerToken)
    {
        if (operationBudget.IsCancellationRequested)
        {
            return CreateBudget(callerToken, ReconcileBudget);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(operationBudget.Token, callerToken);
        cts.CancelAfter(ReconcileBudget);
        return cts;
    }

    private static bool IsAmbiguousStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 200 and < 300
            || statusCode == HttpStatusCode.RequestTimeout
            || code == 425
            || statusCode == HttpStatusCode.TooManyRequests
            || code >= 500;
    }

    private static bool IsDuplicateKeyException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
            {
                return true;
            }

            if (current.Message.Contains("same key", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("already been added", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("unique constraint", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static BillingFailure ProviderUnavailable(string message)
    {
        return new BillingFailure(BillingFailureKind.ProviderUnavailable, message);
    }

    private static BillingFailure MapTypedFailure(
        HttpStatusCode statusCode,
        IReadOnlyList<string> details,
        string defaultMessage)
    {
        var code = (int)statusCode;
        if (code == 401 || code == 403)
        {
            return new BillingFailure(BillingFailureKind.ProviderUnavailable, "The billing provider rejected our credentials.", code, details);
        }

        if (code == 429)
        {
            return new BillingFailure(BillingFailureKind.ProviderUnavailable, "The billing provider is rate limiting requests.", code, details);
        }

        if (code is >= 400 and < 500)
        {
            var message = details.Count > 0 ? string.Join("; ", details) : defaultMessage;
            return new BillingFailure(BillingFailureKind.ProviderRejected, message, code, details);
        }

        return new BillingFailure(BillingFailureKind.ProviderUnavailable, defaultMessage, code, details);
    }

    private static BillingFailure MapRawApiFailure(
        HttpStatusCode statusCode,
        RawError? rawError,
        string defaultMessage)
    {
        var details = new List<string>();
        if (rawError is not null)
        {
            var body = rawError.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                details.Add(Truncate(body.Trim(), 500));
            }
        }

        return MapTypedFailure(statusCode, details, defaultMessage);
    }

    private static BillingFailure MapUnreadableFailure(HttpStatusCode statusCode, string defaultMessage)
    {
        var code = (int)statusCode;
        if (code is >= 200 and < 300)
        {
            return new BillingFailure(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider returned a response that could not be processed.",
                code);
        }

        return MapTypedFailure(statusCode, Array.Empty<string>(), defaultMessage);
    }

    private static IReadOnlyList<string> ExtractProductFamilyError(ListProductsForProductFamilyError error)
    {
        if (error.TryGetString(out var message) && !string.IsNullOrWhiteSpace(message))
        {
            return new[] { message };
        }

        if (error.TryGetRawError(out var raw))
        {
            var body = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                return new[] { Truncate(body.Trim(), 500) };
            }
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ExtractCustomerError(CreateCustomerError error)
    {
        var details = new List<string>();
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            model.Errors.Match(
                onCustomerError: customerError =>
                {
                    if (!string.IsNullOrWhiteSpace(customerError.Customer))
                    {
                        details.Add(customerError.Customer);
                    }
                },
                onListOfString: messages => details.AddRange(messages.Where(m => !string.IsNullOrWhiteSpace(m))),
                otherwise: _ => { });
        }
        else if (error.TryGetRawError(out var raw))
        {
            var body = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                details.Add(Truncate(body.Trim(), 500));
            }
        }

        return details;
    }

    private static IReadOnlyList<string> ExtractSubscriptionError(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model))
        {
            return model.Errors.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        }

        if (error.TryGetRawError(out var raw))
        {
            var body = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                return new[] { Truncate(body.Trim(), 500) };
            }
        }

        return Array.Empty<string>();
    }

    private sealed record CustomerProvisionResult(int? CustomerId, BillingFailure? Failure);

    private sealed record CustomerLookupResult(int? CustomerId, bool NotFound, BillingFailure? Failure);

    private sealed record SubscriptionLookupResult(MaxioSubscription? Subscription, bool NotFound, BillingFailure? Failure);

    private sealed class BillingProviderLookupException : Exception
    {
        public BillingProviderLookupException(BillingFailure failure) : base(failure.Message)
        {
            Failure = failure;
        }

        public BillingFailure Failure { get; }
    }
}
