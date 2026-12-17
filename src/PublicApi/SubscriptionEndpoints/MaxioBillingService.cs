using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using MaxioCreateCustomer = MaxioAdvancedBilling.Models.CreateCustomer;
using MaxioCreateCustomerRequest = MaxioAdvancedBilling.Models.CreateCustomerRequest;
using MaxioCreateSubscription = MaxioAdvancedBilling.Models.CreateSubscription;
using MaxioCreateSubscriptionRequest = MaxioAdvancedBilling.Models.CreateSubscriptionRequest;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MaxioBillingService : IMaxioBillingService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private const int MaxErrorMessageLength = 300;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            return await GetPlansCoreAsync(correlationId, budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio plan listing exceeded the total timeout budget for correlation {CorrelationId}.", correlationId);
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string productHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            var plansResult = await GetPlansCoreAsync(correlationId, budget.Token);
            var plan = plansResult.Plans.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                _logger.LogWarning("Subscription plan {ProductHandle} was not found for correlation {CorrelationId}.", productHandle, correlationId);
                throw new BillingException(400, "Unknown subscription plan.");
            }

            if (string.IsNullOrWhiteSpace(plan.Handle))
            {
                throw new BillingException(502, "The billing provider returned a plan without a handle.");
            }

            var customerId = await EnsureCustomerAsync(userId, email, userName, correlationId, budget.Token, cancellationToken);
            return await EnsureSubscriptionAsync(userId, customerId, plan, correlationId, budget.Token, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio subscription flow exceeded the total timeout budget for correlation {CorrelationId}.", correlationId);
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userId, Guid correlationId, CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            var reference = CustomerReferenceFor(userId);
            var customerId = await FindCustomerIdAsync(reference, correlationId, budget.Token);
            if (customerId is null)
            {
                _logger.LogInformation("No Maxio customer exists for correlation {CorrelationId}.", correlationId);
                return Array.Empty<SubscriptionDto>();
            }

            IReadOnlyList<SubscriptionResponse> responses;
            try
            {
                responses = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                    cancellationToken: budget.Token);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return Array.Empty<SubscriptionDto>();
            }
            catch (ApiException<RawError> ex)
            {
                _logger.LogWarning("Maxio ListCustomerSubscriptions failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscriptions from the billing provider.");
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogWarning(ex, "Maxio ListCustomerSubscriptions returned an unreadable body (HTTP {Status}) for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscriptions from the billing provider.");
            }
            catch (ApiException ex)
            {
                _logger.LogWarning("Maxio ListCustomerSubscriptions failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscriptions from the billing provider.");
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Maxio ListCustomerSubscriptions transport failure for correlation {CorrelationId}.", correlationId);
                throw new BillingException(503, "The billing provider could not be reached.");
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio credentials are not usable for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is not configured correctly.");
            }

            var subscriptions = (responses ?? Array.Empty<SubscriptionResponse>())
                .Where(response => response?.Subscription is not null)
                .Select(response => MapSubscription(response.Subscription!))
                .ToList();

            _logger.LogInformation("Listed {SubscriptionCount} subscriptions for correlation {CorrelationId}.", subscriptions.Count, correlationId);
            return subscriptions;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio subscription lookup exceeded the total timeout budget for correlation {CorrelationId}.", correlationId);
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
    }

    private CancellationTokenSource CreateBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);
        return budget;
    }

    private async Task<SubscriptionPlansResult> GetPlansCoreAsync(Guid correlationId, CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var familyId = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                var errors = DescribeListProductsErrors(ex);
                _logger.LogWarning("Maxio ListProductsForProductFamily rejected with HTTP {Status} for correlation {CorrelationId}: {Errors}", (int)ex.StatusCode, correlationId, string.Join("; ", errors));
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscription plans from the billing provider.", errors);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogWarning(ex, "Maxio ListProductsForProductFamily returned an unreadable body (HTTP {Status}) for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscription plans from the billing provider.");
            }
            catch (ApiException ex)
            {
                _logger.LogWarning("Maxio ListProductsForProductFamily failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
                throw new BillingException(MapReadProviderStatus((int)ex.StatusCode), "Unable to load subscription plans from the billing provider.");
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Maxio ListProductsForProductFamily transport failure for correlation {CorrelationId}.", correlationId);
                throw new BillingException(503, "The billing provider could not be reached.");
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio credentials are not usable for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is not configured correctly.");
            }

            var pageProducts = products ?? Array.Empty<ProductResponse>();
            foreach (var productResponse in pageProducts)
            {
                var product = productResponse?.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (pageProducts.Count < PlanPageSize)
            {
                truncated = false;
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
            }
        }

        _logger.LogInformation("Listed {PlanCount} subscription plans for correlation {CorrelationId}; truncated={Truncated}.", plans.Count, correlationId, truncated);
        return new SubscriptionPlansResult(plans, truncated);
    }

    private async Task<int> EnsureCustomerAsync(
        string userId,
        string email,
        string userName,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingException(422, "The user profile does not contain an email address.");
        }

        var reference = CustomerReferenceFor(userId);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await _db.MaxioCustomerLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Reference == reference, token);

            if (existing is not null)
            {
                if (existing.State == MaxioClaimState.Complete && existing.MaxioCustomerId.HasValue)
                {
                    return existing.MaxioCustomerId.Value;
                }

                if (existing.State == MaxioClaimState.Pending)
                {
                    _logger.LogWarning("Customer enrollment is already in progress for correlation {CorrelationId}.", correlationId);
                    throw new BillingException(409, "A customer enrollment is already in progress. Please retry shortly.");
                }

                var settle = await ReconcileCustomerAsync(reference, correlationId, token);
                if (settle.Found)
                {
                    await CompleteCustomerLinkAsync(reference, settle.CustomerId);
                    return settle.CustomerId;
                }

                if (settle.NotFound)
                {
                    await ReleaseCustomerLinkAsync(reference);
                    continue;
                }

                throw new BillingException(503, "Unable to confirm the billing customer state. Please retry.");
            }

            if (!await TryInsertCustomerLinkAsync(reference, userId, token))
            {
                continue;
            }

            return await CreateCustomerForClaimAsync(reference, userId, email, userName, correlationId, token, callerToken);
        }

        throw new BillingException(409, "A customer enrollment is already in progress. Please retry shortly.");
    }

    private async Task<bool> TryInsertCustomerLinkAsync(string reference, string userId, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var link = new MaxioCustomerLink
        {
            Reference = reference,
            UserId = userId,
            State = MaxioClaimState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _db.Entry(link).State = EntityState.Detached;
            var exists = await _db.MaxioCustomerLinks.AsNoTracking().AnyAsync(x => x.Reference == reference, token);
            if (!exists)
            {
                throw;
            }

            return false;
        }
    }

    private async Task<int> CreateCustomerForClaimAsync(
        string reference,
        string userId,
        string email,
        string userName,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken)
    {
        var (firstName, lastName) = DeriveCustomerName(email, userName);
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new MaxioCreateCustomerRequest
                    {
                        Customer = new MaxioCreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token);

            if (response.Customer?.Id is int customerId)
            {
                await CompleteCustomerLinkAsync(reference, customerId);
                _logger.LogInformation("Ensured Maxio customer {CustomerId} for correlation {CorrelationId}.", customerId, correlationId);
                return customerId;
            }

            _logger.LogWarning("Maxio CreateCustomer returned a success body without a customer id for correlation {CorrelationId}; reconciling.", correlationId);
            return await ReconcileOrUnknownCustomerAsync(reference, correlationId, token);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var status = (int)ex.StatusCode;
            var errors = DescribeCustomerErrors(ex);
            _logger.LogWarning("Maxio CreateCustomer rejected with HTTP {Status} for correlation {CorrelationId}: {Errors}", status, correlationId, string.Join("; ", errors));
            await ReleaseCustomerLinkAsync(reference);
            if (IsCallerFault(status))
            {
                throw new BillingException(status, "The billing provider rejected the customer enrollment.", errors);
            }

            throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the customer enrollment.", errors);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status >= 200 && status < 300)
            {
                _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable 2xx body (HTTP {Status}) for correlation {CorrelationId}; reconciling.", status, correlationId);
                return await ReconcileOrUnknownCustomerAsync(reference, correlationId, token);
            }

            if (status >= 400 && status < 500)
            {
                _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable 4xx body (HTTP {Status}) for correlation {CorrelationId}.", status, correlationId);
                await ReleaseCustomerLinkAsync(reference);
                if (IsCallerFault(status))
                {
                    throw new BillingException(status, "The billing provider rejected the customer enrollment.");
                }

                throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the customer enrollment.");
            }

            _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable response (HTTP {Status}) for correlation {CorrelationId}; reconciling.", status, correlationId);
            return await ReconcileOrUnknownCustomerAsync(reference, correlationId, token);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio CreateCustomer failed with HTTP {Status} for correlation {CorrelationId}.", status, correlationId);
            if (status >= 400 && status < 500)
            {
                await ReleaseCustomerLinkAsync(reference);
                if (IsCallerFault(status))
                {
                    throw new BillingException(status, "The billing provider rejected the customer enrollment.");
                }

                throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the customer enrollment.");
            }

            return await ReconcileOrUnknownCustomerAsync(reference, correlationId, token);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer transport failure for correlation {CorrelationId}; reconciling.", correlationId);
            return await ReconcileOrUnknownCustomerAsync(reference, correlationId, token);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable for correlation {CorrelationId}.", correlationId);
            await ReleaseCustomerLinkAsync(reference);
            throw new BillingException(502, "The billing provider is not configured correctly.");
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerLinkUnknownAsync(reference);
            if (callerToken.IsCancellationRequested)
            {
                throw;
            }

            throw new BillingException(503, "The customer enrollment outcome could not be confirmed. Please retry.");
        }
    }

    private async Task<int> ReconcileOrUnknownCustomerAsync(string reference, Guid correlationId, CancellationToken token)
    {
        ReconcileCustomerResult result;
        try
        {
            result = await ReconcileCustomerAsync(reference, correlationId, token);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerLinkUnknownAsync(reference);
            throw;
        }

        if (result.Found)
        {
            await CompleteCustomerLinkAsync(reference, result.CustomerId);
            _logger.LogInformation("Reconciled Maxio customer {CustomerId} for correlation {CorrelationId}.", result.CustomerId, correlationId);
            return result.CustomerId;
        }

        await MarkCustomerLinkUnknownAsync(reference);
        _logger.LogWarning("Maxio customer outcome is unknown for correlation {CorrelationId}; claim marked unknown.", correlationId);
        throw new BillingException(503, "The customer enrollment outcome could not be confirmed. Please retry.");
    }

    private async Task<ReconcileCustomerResult> ReconcileCustomerAsync(string reference, Guid correlationId, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);

            if (response.Customer?.Id is int customerId)
            {
                return ReconcileCustomerResult.FromFound(customerId);
            }

            _logger.LogWarning("Maxio ReadCustomerByReference returned a body without a customer id for correlation {CorrelationId}.", correlationId);
            return ReconcileCustomerResult.Failed;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return ReconcileCustomerResult.Absent;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio ReadCustomerByReference failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileCustomerResult.Failed;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio ReadCustomerByReference returned an unreadable body (HTTP {Status}) for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileCustomerResult.Failed;
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio ReadCustomerByReference failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileCustomerResult.Failed;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio ReadCustomerByReference failed at transport/auth for correlation {CorrelationId}.", correlationId);
            return ReconcileCustomerResult.Failed;
        }
    }

    private async Task<int?> FindCustomerIdAsync(string reference, Guid correlationId, CancellationToken token)
    {
        var result = await ReconcileCustomerAsync(reference, correlationId, token);
        if (result.NotFound)
        {
            return null;
        }

        if (result.Found)
        {
            return result.CustomerId;
        }

        throw new BillingException(502, "Unable to read the billing customer.");
    }

    private async Task CompleteCustomerLinkAsync(string reference, int customerId)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.Reference == reference, CancellationToken.None);
        if (link is null)
        {
            return;
        }

        link.MaxioCustomerId = customerId;
        link.State = MaxioClaimState.Complete;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerLinkUnknownAsync(string reference)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.Reference == reference, CancellationToken.None);
        if (link is null)
        {
            return;
        }

        link.State = MaxioClaimState.Unknown;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCustomerLinkAsync(string reference)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.Reference == reference, CancellationToken.None);
        if (link is null)
        {
            return;
        }

        _db.MaxioCustomerLinks.Remove(link);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(
        string userId,
        int customerId,
        SubscriptionPlanDto plan,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken)
    {
        var reference = SubscriptionReferenceFor(userId);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await _db.MaxioSubscriptionClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId, token);

            if (existing is not null)
            {
                if (existing.State == MaxioClaimState.Complete && existing.MaxioSubscriptionId.HasValue)
                {
                    if (!string.Equals(existing.ProductHandle, plan.Handle, StringComparison.Ordinal))
                    {
                        throw new BillingException(409, "The user already has a subscription to a different plan.");
                    }

                    return MapClaim(existing);
                }

                if (existing.State == MaxioClaimState.Pending)
                {
                    _logger.LogWarning("Subscription creation is already in progress for correlation {CorrelationId}.", correlationId);
                    throw new BillingException(409, "A subscription request is already in progress. Please retry shortly.");
                }

                var settle = await ReconcileSubscriptionAsync(reference, correlationId, token);
                if (settle.Found)
                {
                    return await CompleteSubscriptionClaimAsync(existing, settle.Subscription!);
                }

                if (settle.NotFound)
                {
                    await ReleaseSubscriptionClaimAsync(userId);
                    continue;
                }

                throw new BillingException(503, "Unable to confirm the subscription state. Please retry.");
            }

            var now = DateTimeOffset.UtcNow;
            var claim = new MaxioSubscriptionClaim
            {
                UserId = userId,
                Reference = reference,
                ProductHandle = plan.Handle,
                ProductName = plan.Name,
                MaxioCustomerId = customerId,
                PriceInCents = plan.PriceInCents,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                State = MaxioClaimState.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            if (!await TryInsertSubscriptionClaimAsync(claim, token))
            {
                continue;
            }

            return await CreateSubscriptionForClaimAsync(claim, customerId, plan, correlationId, token, callerToken);
        }

        throw new BillingException(409, "A subscription request is already in progress. Please retry shortly.");
    }

    private async Task<bool> TryInsertSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken token)
    {
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var exists = await _db.MaxioSubscriptionClaims.AsNoTracking().AnyAsync(x => x.UserId == claim.UserId, token);
            if (!exists)
            {
                throw;
            }

            return false;
        }
    }

    private async Task<SubscriptionDto> CreateSubscriptionForClaimAsync(
        MaxioSubscriptionClaim claim,
        int customerId,
        SubscriptionPlanDto plan,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioCreateSubscriptionRequest
                    {
                        Subscription = new MaxioCreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = claim.Reference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token);

            var subscription = response.Subscription;
            if (subscription is not null && subscription.Id.HasValue)
            {
                var dto = await CompleteSubscriptionClaimAsync(claim, subscription);
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} in state {State} for correlation {CorrelationId}.", subscription.Id, subscription.State?.Value, correlationId);
                return dto;
            }

            _logger.LogWarning("Maxio CreateSubscription returned a success body without a subscription id for correlation {CorrelationId}; reconciling.", correlationId);
            return await ReconcileOrUnknownSubscriptionAsync(claim, correlationId, token);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var status = (int)ex.StatusCode;
            var errors = DescribeSubscriptionErrors(ex);
            _logger.LogWarning("Maxio CreateSubscription rejected with HTTP {Status} for correlation {CorrelationId}: {Errors}", status, correlationId, string.Join("; ", errors));
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            if (IsCallerFault(status))
            {
                throw new BillingException(status, "The billing provider rejected the subscription request.", errors);
            }

            throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the subscription request.", errors);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status >= 200 && status < 300)
            {
                _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable 2xx body (HTTP {Status}) for correlation {CorrelationId}; reconciling.", status, correlationId);
                return await ReconcileOrUnknownSubscriptionAsync(claim, correlationId, token);
            }

            if (status >= 400 && status < 500)
            {
                _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable 4xx body (HTTP {Status}) for correlation {CorrelationId}.", status, correlationId);
                await ReleaseSubscriptionClaimAsync(claim.UserId);
                if (IsCallerFault(status))
                {
                    throw new BillingException(status, "The billing provider rejected the subscription request.");
                }

                throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the subscription request.");
            }

            _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable response (HTTP {Status}) for correlation {CorrelationId}; reconciling.", status, correlationId);
            return await ReconcileOrUnknownSubscriptionAsync(claim, correlationId, token);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio CreateSubscription failed with HTTP {Status} for correlation {CorrelationId}.", status, correlationId);
            if (status >= 400 && status < 500)
            {
                await ReleaseSubscriptionClaimAsync(claim.UserId);
                if (IsCallerFault(status))
                {
                    throw new BillingException(status, "The billing provider rejected the subscription request.");
                }

                throw new BillingException(MapInternalProviderStatus(status), "The billing provider rejected the subscription request.");
            }

            return await ReconcileOrUnknownSubscriptionAsync(claim, correlationId, token);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription transport failure for correlation {CorrelationId}; reconciling.", correlationId);
            return await ReconcileOrUnknownSubscriptionAsync(claim, correlationId, token);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable for correlation {CorrelationId}.", correlationId);
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new BillingException(502, "The billing provider is not configured correctly.");
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim.UserId);
            if (callerToken.IsCancellationRequested)
            {
                throw;
            }

            throw new BillingException(503, "The subscription outcome could not be confirmed. Please retry.");
        }
    }

    private async Task<SubscriptionDto> ReconcileOrUnknownSubscriptionAsync(MaxioSubscriptionClaim claim, Guid correlationId, CancellationToken token)
    {
        ReconcileSubscriptionResult result;
        try
        {
            result = await ReconcileSubscriptionAsync(claim.Reference, correlationId, token);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim.UserId);
            throw;
        }

        if (result.Found)
        {
            var dto = await CompleteSubscriptionClaimAsync(claim, result.Subscription!);
            _logger.LogInformation("Reconciled Maxio subscription {SubscriptionId} for correlation {CorrelationId}.", result.Subscription!.Id, correlationId);
            return dto;
        }

        await MarkSubscriptionClaimUnknownAsync(claim.UserId);
        _logger.LogWarning("Maxio subscription outcome is unknown for correlation {CorrelationId}; claim marked unknown.", correlationId);
        throw new BillingException(503, "The subscription outcome could not be confirmed. Please retry.");
    }

    private async Task<ReconcileSubscriptionResult> ReconcileSubscriptionAsync(string reference, Guid correlationId, CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);

            if (response.Subscription is { Id: not null } subscription)
            {
                return ReconcileSubscriptionResult.FromFound(subscription);
            }

            _logger.LogWarning("Maxio FindSubscription returned a body without a subscription id for correlation {CorrelationId}.", correlationId);
            return ReconcileSubscriptionResult.Failed;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return ReconcileSubscriptionResult.Absent;
            }

            _logger.LogWarning("Maxio FindSubscription failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileSubscriptionResult.Failed;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio FindSubscription returned an unreadable body (HTTP {Status}) for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileSubscriptionResult.Failed;
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio FindSubscription failed with HTTP {Status} for correlation {CorrelationId}.", (int)ex.StatusCode, correlationId);
            return ReconcileSubscriptionResult.Failed;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio FindSubscription failed at transport/auth for correlation {CorrelationId}.", correlationId);
            return ReconcileSubscriptionResult.Failed;
        }
    }

    private async Task<SubscriptionDto> CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, Subscription subscription)
    {
        var entity = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.UserId == claim.UserId, CancellationToken.None);
        if (entity is null)
        {
            entity = claim;
            _db.MaxioSubscriptionClaims.Add(entity);
        }

        entity.MaxioSubscriptionId = subscription.Id;
        entity.MaxioCustomerId = subscription.Customer?.Id ?? entity.MaxioCustomerId;
        entity.SubscriptionState = subscription.State?.Value;
        if (string.IsNullOrWhiteSpace(entity.ProductHandle))
        {
            entity.ProductHandle = subscription.Product?.Handle ?? string.Empty;
        }

        entity.ProductName = subscription.Product?.Name ?? entity.ProductName;
        entity.PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? entity.PriceInCents;
        entity.Interval = subscription.Product?.Interval ?? entity.Interval;
        entity.IntervalUnit = subscription.Product?.IntervalUnit?.Value ?? entity.IntervalUnit;
        entity.NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt ?? entity.NextBillingDate;
        entity.Currency = subscription.Currency ?? entity.Currency;
        entity.State = MaxioClaimState.Complete;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(CancellationToken.None);
        return MapClaim(entity);
    }

    private async Task MarkSubscriptionClaimUnknownAsync(string userId)
    {
        var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (claim is null)
        {
            return;
        }

        claim.State = MaxioClaimState.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(string userId)
    {
        var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (claim is null)
        {
            return;
        }

        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static string CustomerReferenceFor(string userId) => $"eshop-user:{userId}";

    private static string SubscriptionReferenceFor(string userId) => $"eshop-sub:{userId}";

    private static (string FirstName, string LastName) DeriveCustomerName(string email, string userName)
    {
        var source = !string.IsNullOrWhiteSpace(email) ? email : userName;
        var localPart = (source ?? string.Empty).Split('@', 2)[0].Trim();
        if (string.IsNullOrWhiteSpace(localPart))
        {
            localPart = "eShop User";
        }

        var value = localPart.Length <= 128 ? localPart : localPart.Substring(0, 128);
        return (value, value);
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        var priceInCents = product.PriceInCents;
        return new SubscriptionPlanDto
        {
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable
        };
    }

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            CustomerId = subscription.Customer?.Id,
            Reference = subscription.Reference,
            ProductHandle = product?.Handle,
            ProductName = product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit?.Value,
            State = subscription.State?.Value,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            Currency = subscription.Currency
        };
    }

    private static SubscriptionDto MapClaim(MaxioSubscriptionClaim claim)
    {
        return new SubscriptionDto
        {
            SubscriptionId = claim.MaxioSubscriptionId,
            CustomerId = claim.MaxioCustomerId,
            Reference = claim.Reference,
            ProductHandle = claim.ProductHandle,
            ProductName = claim.ProductName,
            PriceInCents = claim.PriceInCents,
            Price = claim.PriceInCents.HasValue ? claim.PriceInCents.Value / 100m : null,
            Interval = claim.Interval,
            IntervalUnit = claim.IntervalUnit,
            State = claim.SubscriptionState,
            NextBillingDate = claim.NextBillingDate,
            Currency = claim.Currency
        };
    }

    private static IReadOnlyList<string> DescribeCustomerErrors(ApiException<CreateCustomerError> ex)
    {
        var messages = new List<string>();
        if (ex.Error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            model.Errors.Match(
                onCustomerError: customerError =>
                {
                    if (!string.IsNullOrWhiteSpace(customerError.Customer))
                    {
                        messages.Add(customerError.Customer!);
                    }
                },
                onListOfString: list =>
                {
                    if (list is not null)
                    {
                        messages.AddRange(list.Where(message => !string.IsNullOrWhiteSpace(message)));
                    }
                },
                otherwise: raw => messages.Add(Truncate(raw.GetRawText(), MaxErrorMessageLength)));
        }
        else if (ex.Error.TryGetRawError(out var raw))
        {
            var text = Truncate(raw.ReadAsString(), MaxErrorMessageLength);
            if (!string.IsNullOrWhiteSpace(text))
            {
                messages.Add(text);
            }
        }

        return NormalizeErrors(messages);
    }

    private static IReadOnlyList<string> DescribeSubscriptionErrors(ApiException<CreateSubscriptionError> ex)
    {
        var messages = new List<string>();
        if (ex.Error.TryGetErrorListResponseModel(out var model))
        {
            messages.AddRange(model.Errors.Where(message => !string.IsNullOrWhiteSpace(message)));
        }
        else if (ex.Error.TryGetRawError(out var raw))
        {
            var text = Truncate(raw.ReadAsString(), MaxErrorMessageLength);
            if (!string.IsNullOrWhiteSpace(text))
            {
                messages.Add(text);
            }
        }

        return NormalizeErrors(messages);
    }

    private static IReadOnlyList<string> DescribeListProductsErrors(ApiException<ListProductsForProductFamilyError> ex)
    {
        var messages = new List<string>();
        if (ex.Error.TryGetString(out var value) && !string.IsNullOrWhiteSpace(value))
        {
            messages.Add(value);
        }
        else if (ex.Error.TryGetRawError(out var raw))
        {
            var text = Truncate(raw.ReadAsString(), MaxErrorMessageLength);
            if (!string.IsNullOrWhiteSpace(text))
            {
                messages.Add(text);
            }
        }

        return NormalizeErrors(messages);
    }

    private static IReadOnlyList<string> NormalizeErrors(List<string> messages)
    {
        var normalized = messages
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => Truncate(message.Trim(), MaxErrorMessageLength))
            .Distinct()
            .ToList();

        if (normalized.Count == 0)
        {
            normalized.Add("The billing provider rejected the request.");
        }

        return normalized;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }

    private static bool IsCallerFault(int status)
    {
        return status >= 400
            && status < 500
            && status is not (401 or 403 or 404 or 408 or 425 or 429);
    }

    private static int MapInternalProviderStatus(int status)
    {
        return status switch
        {
            429 => 503,
            408 or 425 => 503,
            >= 500 => 503,
            _ => 502
        };
    }

    private static int MapReadProviderStatus(int status)
    {
        return status switch
        {
            429 => 503,
            >= 500 => 503,
            _ => 502
        };
    }

    private readonly record struct ReconcileCustomerResult(bool Found, int CustomerId, bool NotFound)
    {
        public static ReconcileCustomerResult FromFound(int customerId) => new(true, customerId, false);

        public static ReconcileCustomerResult Absent => new(false, 0, true);

        public static ReconcileCustomerResult Failed => new(false, 0, false);
    }

    private readonly record struct ReconcileSubscriptionResult(Subscription? Subscription, bool NotFound)
    {
        public bool Found => Subscription is not null;

        public static ReconcileSubscriptionResult FromFound(Subscription subscription) => new(subscription, false);

        public static ReconcileSubscriptionResult Absent => new(null, true);

        public static ReconcileSubscriptionResult Failed => new(null, false);
    }
}
