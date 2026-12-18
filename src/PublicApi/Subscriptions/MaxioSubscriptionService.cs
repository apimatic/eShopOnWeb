using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string PendingStatus = "Pending";
    private const string CompletedStatus = "Completed";
    private const string UnknownStatus = "Unknown";
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PendingLease = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioSettings settings,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            return await GetPlansInternalAsync(budget.Token, correlationId);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(504, "The billing provider did not respond in time.", ex);
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "An authenticated user is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "PlanHandle is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        var callToken = budget.Token;
        try
        {
            var plans = await GetPlansInternalAsync(callToken, correlationId);
            var requestedHandle = planHandle.Trim();
            var matchedPlan = plans.Plans.FirstOrDefault(p =>
                string.Equals(p.PlanHandle, requestedHandle, StringComparison.OrdinalIgnoreCase));
            if (matchedPlan is null)
            {
                throw new MaxioBillingException(400, "The requested plan is not available.");
            }

            var listedHandle = matchedPlan.PlanHandle;
            var normalizedUser = NormalizeUser(userName);
            var customerId = await EnsureCustomerAsync(userName, normalizedUser, cancellationToken, callToken, correlationId);

            var claimKey = SubscriptionClaimKey(normalizedUser, listedHandle);
            var reference = SubscriptionReference(normalizedUser, listedHandle);
            var existingClaim = await LoadSubscriptionClaimAsync(claimKey, callToken);

            if (existingClaim is not null)
            {
                var resolved = await ResolveExistingSubscriptionClaimAsync(
                    existingClaim, normalizedUser, listedHandle, matchedPlan, reference, customerId,
                    cancellationToken, callToken, correlationId);
                if (resolved is not null)
                {
                    return new SubscribeResult(resolved, true);
                }
            }
            else
            {
                var newClaim = new MaxioSubscriptionClaim
                {
                    ClaimKey = claimKey,
                    UserName = normalizedUser,
                    PlanHandle = listedHandle,
                    PlanName = matchedPlan.Name,
                    Reference = reference,
                    Status = PendingStatus,
                    MaxioCustomerId = customerId,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                var inserted = await TryInsertSubscriptionClaimAsync(newClaim, callToken);
                if (!inserted)
                {
                    var racedClaim = await LoadSubscriptionClaimAsync(claimKey, callToken);
                    if (racedClaim is null)
                    {
                        throw new MaxioBillingException(503, "Unable to establish a subscription claim. Please retry shortly.");
                    }

                    var resolved = await ResolveExistingSubscriptionClaimAsync(
                        racedClaim, normalizedUser, listedHandle, matchedPlan, reference, customerId,
                        cancellationToken, callToken, correlationId);
                    if (resolved is not null)
                    {
                        return new SubscribeResult(resolved, true);
                    }
                }
            }

            return await ProvisionSubscriptionAsync(
                normalizedUser, listedHandle, matchedPlan, reference, claimKey, customerId,
                cancellationToken, callToken, correlationId);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(504, "The billing provider did not respond in time.", ex);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, Guid correlationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "An authenticated user is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        var callToken = budget.Token;
        try
        {
            var normalizedUser = NormalizeUser(userName);
            await ReconcileUnknownSubscriptionClaimsAsync(normalizedUser, callToken, correlationId);

            var customerId = await ResolveCustomerForReadAsync(userName, normalizedUser, callToken, correlationId);
            if (customerId is null)
            {
                return Array.Empty<SubscriptionDto>();
            }

            return await ListCustomerSubscriptionsAsync(customerId.Value, callToken, correlationId);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(504, "The billing provider did not respond in time.", ex);
        }
    }

    private static CancellationTokenSource CreateBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        return cts;
    }

    private async Task<SubscriptionPlansResult> GetPlansInternalAsync(CancellationToken ct, Guid correlationId)
    {
        IReadOnlyList<ProductFamilyResponse> families;
        try
        {
            families = await _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError("ListProductFamilies", ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("ListProductFamilies", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnection("ListProductFamilies", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("ListProductFamilies", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapStatus((int)ex.StatusCode, "ListProductFamilies", ex, correlationId);
        }

        var family = families
            .Select(x => x.ProductFamily)
            .FirstOrDefault(f => f is not null &&
                string.Equals(f.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));
        if (family?.Id is not int familyId)
        {
            _logger.LogError("Configured Maxio product family was not found correlation {CorrelationId}", correlationId);
            throw new MaxioBillingException(502, "The configured billing product family is not available.");
        }

        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var familyIdText = familyId.ToString(CultureInfo.InvariantCulture);

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyIdText,
                        Page = page,
                        PerPage = PlansPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogWarning("Maxio ListProductsForProductFamily failed with HTTP {StatusCode} correlation {CorrelationId}",
                    (int)ex.StatusCode, correlationId);
                throw MapStatus((int)ex.StatusCode, "ListProductsForProductFamily", ex, correlationId);
            }
            catch (ApiException<RawError> ex)
            {
                throw MapRawError("ListProductsForProductFamily", ex, correlationId);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserialization("ListProductsForProductFamily", ex, correlationId);
            }
            catch (SdkConnectionException ex)
            {
                throw MapConnection("ListProductsForProductFamily", ex, correlationId);
            }
            catch (AuthSchemeException ex)
            {
                throw MapAuth("ListProductsForProductFamily", ex, correlationId);
            }
            catch (ApiException ex)
            {
                throw MapStatus((int)ex.StatusCode, "ListProductsForProductFamily", ex, correlationId);
            }

            foreach (var productResponse in products)
            {
                var product = productResponse.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (products.Count < PlansPerPage)
            {
                truncated = false;
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan listing reached page cap {PageCap} correlation {CorrelationId}", MaxPlanPages, correlationId);
            }
        }

        _logger.LogInformation("Listed {PlanCount} Maxio plans (truncated: {Truncated}) correlation {CorrelationId}",
            plans.Count, truncated, correlationId);
        return new SubscriptionPlansResult(plans, truncated);
    }

    private async Task<int> EnsureCustomerAsync(
        string userName,
        string normalizedUser,
        CancellationToken requestAborted,
        CancellationToken callToken,
        Guid correlationId)
    {
        var claimKey = CustomerClaimKey(normalizedUser);
        var reference = CustomerReference(normalizedUser);
        var existingClaim = await LoadCustomerClaimAsync(claimKey, callToken);

        if (existingClaim is not null)
        {
            var resolved = await ResolveExistingCustomerClaimAsync(
                existingClaim, normalizedUser, reference, requestAborted, callToken, correlationId);
            if (resolved.HasValue)
            {
                return resolved.Value;
            }
        }
        else
        {
            var newClaim = new MaxioCustomerClaim
            {
                ClaimKey = claimKey,
                UserName = normalizedUser,
                Reference = reference,
                Status = PendingStatus,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            var inserted = await TryInsertCustomerClaimAsync(newClaim, callToken);
            if (!inserted)
            {
                var racedClaim = await LoadCustomerClaimAsync(claimKey, callToken);
                if (racedClaim is null)
                {
                    throw new MaxioBillingException(503, "Unable to establish a customer claim. Please retry shortly.");
                }

                var resolved = await ResolveExistingCustomerClaimAsync(
                    racedClaim, normalizedUser, reference, requestAborted, callToken, correlationId);
                if (resolved.HasValue)
                {
                    return resolved.Value;
                }
            }
        }

        return await ProvisionCustomerAsync(
            userName, normalizedUser, reference, claimKey, requestAborted, callToken, correlationId);
    }

    private async Task<int?> ResolveExistingCustomerClaimAsync(
        MaxioCustomerClaim claim,
        string normalizedUser,
        string reference,
        CancellationToken requestAborted,
        CancellationToken callToken,
        Guid correlationId)
    {
        if (string.Equals(claim.Status, CompletedStatus, StringComparison.Ordinal) && claim.MaxioCustomerId.HasValue)
        {
            return claim.MaxioCustomerId.Value;
        }

        if (string.Equals(claim.Status, PendingStatus, StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow - claim.UpdatedAt < PendingLease)
        {
            throw new MaxioBillingException(409, "A billing customer request is already in progress. Please retry shortly.");
        }

        Customer? customer;
        try
        {
            customer = await TryReadCustomerByReferenceAsync(reference, callToken, correlationId);
        }
        catch (MaxioBillingException ex)
        {
            await TryMarkCustomerClaimUnknownAsync(claim.ClaimKey, normalizedUser, reference);
            throw new MaxioBillingException(503, "The billing provider is unavailable; please retry shortly.", ex);
        }

        if (customer?.Id is int customerId)
        {
            await CompleteCustomerClaimAsync(claim.ClaimKey, normalizedUser, reference, customerId, callToken);
            return customerId;
        }

        await UpdateCustomerClaimAsync(claim.ClaimKey, normalizedUser, reference, PendingStatus, null, callToken);
        return null;
    }

    private async Task<int> ProvisionCustomerAsync(
        string userName,
        string normalizedUser,
        string reference,
        string claimKey,
        CancellationToken requestAborted,
        CancellationToken callToken,
        Guid correlationId)
    {
        Customer? existingCustomer;
        try
        {
            existingCustomer = await TryReadCustomerByReferenceAsync(reference, callToken, correlationId);
        }
        catch (MaxioBillingException)
        {
            await ReleaseCustomerClaimAsync(claimKey);
            throw;
        }

        if (existingCustomer?.Id is int existingId)
        {
            await CompleteCustomerClaimAsync(claimKey, normalizedUser, reference, existingId, callToken);
            _logger.LogInformation("Maxio customer resolved from existing reference correlation {CorrelationId}", correlationId);
            return existingId;
        }

        var appUser = await _userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(appUser?.Email)
            ? appUser!.Email!
            : userName;
        if (!email.Contains('@', StringComparison.Ordinal))
        {
            email = $"{email}@eshop.local";
        }

        var (firstName, lastName) = DeriveCustomerName(email);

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
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                callToken);

            var customer = response.Customer;
            if (customer?.Id is not int customerId)
            {
                return await SettleUnknownCustomerAsync(
                    normalizedUser, reference, claimKey,
                    new MaxioBillingException(502, "The billing provider returned an incomplete customer."),
                    correlationId);
            }

            await CompleteCustomerClaimAsync(claimKey, normalizedUser, reference, customerId, callToken);
            _logger.LogInformation("Maxio customer {CustomerId} created correlation {CorrelationId}", customerId, correlationId);
            return customerId;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            _logger.LogWarning("Maxio CreateCustomer failed with HTTP {StatusCode} correlation {CorrelationId}",
                (int)ex.StatusCode, correlationId);
            if (ex.Error.TryGetCustomerErrorResponseModel(out var errorModel) && errorModel.Errors is not null)
            {
                var details = errorModel.Errors.Match(
                    onCustomerError: c => c.Customer ?? "customer validation error",
                    onListOfString: l => string.Join("; ", l),
                    otherwise: _ => "unrecognised validation error");
                _logger.LogWarning("Maxio CreateCustomer validation details: {ErrorDetails} correlation {CorrelationId}",
                    details, correlationId);
            }

            if ((int)ex.StatusCode == 422)
            {
                var existing = await TrySettleCustomerLookupAsync(reference, correlationId);
                if (existing?.Id is int customerId)
                {
                    await CompleteCustomerClaimAsync(claimKey, normalizedUser, reference, customerId, callToken);
                    return customerId;
                }
            }

            await ReleaseCustomerClaimAsync(claimKey);
            throw MapStatus((int)ex.StatusCode, "CreateCustomer", ex, correlationId);
        }
        catch (ResponseDeserializationException ex) when (IsSuccessStatusCode(ex.StatusCode))
        {
            _logger.LogWarning("Maxio CreateCustomer returned an unreadable success response correlation {CorrelationId}", correlationId);
            return await SettleUnknownCustomerAsync(normalizedUser, reference, claimKey, ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseCustomerClaimAsync(claimKey);
            throw MapDeserialization("CreateCustomer", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Maxio CreateCustomer outcome unknown correlation {CorrelationId}", correlationId);
            return await SettleUnknownCustomerAsync(normalizedUser, reference, claimKey, ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claimKey);
            throw MapAuth("CreateCustomer", ex, correlationId);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio CreateCustomer timed out correlation {CorrelationId}", correlationId);
            return await SettleUnknownCustomerAsync(normalizedUser, reference, claimKey, ex, correlationId);
        }
        catch (OperationCanceledException)
        {
            await TryMarkCustomerClaimUnknownAsync(claimKey, normalizedUser, reference);
            throw;
        }
        catch (ApiException ex)
        {
            await ReleaseCustomerClaimAsync(claimKey);
            throw MapStatus((int)ex.StatusCode, "CreateCustomer", ex, correlationId);
        }
    }

    private async Task<int> SettleUnknownCustomerAsync(
        string normalizedUser,
        string reference,
        string claimKey,
        Exception cause,
        Guid correlationId)
    {
        using var settlementCts = new CancellationTokenSource(SettlementBudget);
        Customer? found = null;
        try
        {
            found = await TryReadCustomerByReferenceAsync(reference, settlementCts.Token, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio customer reconciliation lookup failed correlation {CorrelationId}", correlationId);
        }

        if (found?.Id is int customerId)
        {
            await CompleteCustomerClaimAsync(claimKey, normalizedUser, reference, customerId, settlementCts.Token);
            _logger.LogInformation("Maxio customer {CustomerId} settled after unknown outcome correlation {CorrelationId}", customerId, correlationId);
            return customerId;
        }

        await TryMarkCustomerClaimUnknownAsync(claimKey, normalizedUser, reference);
        throw new MaxioBillingException(
            503,
            "The billing provider did not confirm the customer request; the outcome is pending reconciliation. Please retry shortly.",
            cause);
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken ct, Guid correlationId)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError("ReadCustomerByReference", ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("ReadCustomerByReference", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnection("ReadCustomerByReference", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("ReadCustomerByReference", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapStatus((int)ex.StatusCode, "ReadCustomerByReference", ex, correlationId);
        }
    }

    private async Task<Customer?> TrySettleCustomerLookupAsync(string reference, Guid correlationId)
    {
        using var settlementCts = new CancellationTokenSource(SettlementBudget);
        try
        {
            return await TryReadCustomerByReferenceAsync(reference, settlementCts.Token, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio customer duplicate reconciliation lookup failed correlation {CorrelationId}", correlationId);
            return null;
        }
    }

    private async Task<SubscriptionDto?> ResolveExistingSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        int customerId,
        CancellationToken requestAborted,
        CancellationToken callToken,
        Guid correlationId)
    {
        if (string.Equals(claim.Status, CompletedStatus, StringComparison.Ordinal) && claim.MaxioSubscriptionId.HasValue)
        {
            return MapClaim(claim);
        }

        if (string.Equals(claim.Status, PendingStatus, StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow - claim.UpdatedAt < PendingLease)
        {
            throw new MaxioBillingException(409, "A subscription request for this plan is already in progress. Please retry shortly.");
        }

        Subscription? found;
        try
        {
            found = await TryFindSubscriptionAsync(reference, callToken, correlationId);
        }
        catch (MaxioBillingException ex)
        {
            await TryMarkSubscriptionClaimUnknownAsync(claim.ClaimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId);
            throw new MaxioBillingException(503, "The billing provider is unavailable; please retry shortly.", ex);
        }

        if (found?.Id is not null)
        {
            await CompleteSubscriptionClaimAsync(
                claim.ClaimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId, found, callToken);
            return MapSubscription(found);
        }

        await UpdateSubscriptionClaimAsync(
            claim.ClaimKey, normalizedUser, listedHandle, matchedPlan, reference, PendingStatus, customerId, callToken);
        return null;
    }

    private async Task<SubscribeResult> ProvisionSubscriptionAsync(
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        string claimKey,
        int customerId,
        CancellationToken requestAborted,
        CancellationToken callToken,
        Guid correlationId)
    {
        Subscription? existingSubscription;
        try
        {
            existingSubscription = await TryFindSubscriptionAsync(reference, callToken, correlationId);
        }
        catch (MaxioBillingException)
        {
            await ReleaseSubscriptionClaimAsync(claimKey);
            throw;
        }

        if (existingSubscription?.Id is not null)
        {
            await CompleteSubscriptionClaimAsync(
                claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId, existingSubscription, callToken);
            _logger.LogInformation("Maxio subscription resolved from existing reference correlation {CorrelationId}", correlationId);
            return new SubscribeResult(MapSubscription(existingSubscription), true);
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
                            ProductHandle = listedHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                callToken);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
            {
                return await SettleUnknownSubscriptionAsync(
                    normalizedUser, listedHandle, matchedPlan, reference, claimKey, customerId,
                    new MaxioBillingException(502, "The billing provider returned an incomplete subscription."),
                    correlationId);
            }

            await CompleteSubscriptionClaimAsync(
                claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId, subscription, callToken);
            _logger.LogInformation("Maxio subscription {SubscriptionId} created correlation {CorrelationId}",
                subscription.Id, correlationId);
            return new SubscribeResult(MapSubscription(subscription), false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            _logger.LogWarning("Maxio CreateSubscription failed with HTTP {StatusCode} correlation {CorrelationId}",
                (int)ex.StatusCode, correlationId);
            if (ex.Error.TryGetErrorListResponseModel(out var errorModel))
            {
                _logger.LogWarning("Maxio CreateSubscription validation details: {ErrorDetails} correlation {CorrelationId}",
                    string.Join("; ", errorModel.Errors), correlationId);
            }

            if ((int)ex.StatusCode == 422)
            {
                var existing = await TrySettleSubscriptionLookupAsync(reference, correlationId);
                if (existing?.Id is not null)
                {
                    await CompleteSubscriptionClaimAsync(
                        claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId, existing, callToken);
                    return new SubscribeResult(MapSubscription(existing), true);
                }
            }

            await ReleaseSubscriptionClaimAsync(claimKey);
            throw MapStatus((int)ex.StatusCode, "CreateSubscription", ex, correlationId);
        }
        catch (ResponseDeserializationException ex) when (IsSuccessStatusCode(ex.StatusCode))
        {
            _logger.LogWarning("Maxio CreateSubscription returned an unreadable success response correlation {CorrelationId}", correlationId);
            return await SettleUnknownSubscriptionAsync(
                normalizedUser, listedHandle, matchedPlan, reference, claimKey, customerId, ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseSubscriptionClaimAsync(claimKey);
            throw MapDeserialization("CreateSubscription", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Maxio CreateSubscription outcome unknown correlation {CorrelationId}", correlationId);
            return await SettleUnknownSubscriptionAsync(
                normalizedUser, listedHandle, matchedPlan, reference, claimKey, customerId, ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(claimKey);
            throw MapAuth("CreateSubscription", ex, correlationId);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio CreateSubscription timed out correlation {CorrelationId}", correlationId);
            return await SettleUnknownSubscriptionAsync(
                normalizedUser, listedHandle, matchedPlan, reference, claimKey, customerId, ex, correlationId);
        }
        catch (OperationCanceledException)
        {
            await TryMarkSubscriptionClaimUnknownAsync(
                claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId);
            throw;
        }
        catch (ApiException ex)
        {
            await ReleaseSubscriptionClaimAsync(claimKey);
            throw MapStatus((int)ex.StatusCode, "CreateSubscription", ex, correlationId);
        }
    }

    private async Task<SubscribeResult> SettleUnknownSubscriptionAsync(
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        string claimKey,
        int customerId,
        Exception cause,
        Guid correlationId)
    {
        using var settlementCts = new CancellationTokenSource(SettlementBudget);
        Subscription? found = null;
        try
        {
            found = await TryFindSubscriptionAsync(reference, settlementCts.Token, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio subscription reconciliation lookup failed correlation {CorrelationId}", correlationId);
        }

        if (found?.Id is not null)
        {
            await CompleteSubscriptionClaimAsync(
                claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId, found, settlementCts.Token);
            _logger.LogInformation("Maxio subscription {SubscriptionId} settled after unknown outcome correlation {CorrelationId}",
                found.Id, correlationId);
            return new SubscribeResult(MapSubscription(found), false);
        }

        await TryMarkSubscriptionClaimUnknownAsync(
            claimKey, normalizedUser, listedHandle, matchedPlan, reference, customerId);
        throw new MaxioBillingException(
            503,
            "The billing provider did not confirm the subscription request; the outcome is pending reconciliation. Please retry shortly.",
            cause);
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, CancellationToken ct, Guid correlationId)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _) || (int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogWarning("Maxio FindSubscription failed with HTTP {StatusCode} correlation {CorrelationId}",
                (int)ex.StatusCode, correlationId);
            throw MapStatus((int)ex.StatusCode, "FindSubscription", ex, correlationId);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError("FindSubscription", ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("FindSubscription", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnection("FindSubscription", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("FindSubscription", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapStatus((int)ex.StatusCode, "FindSubscription", ex, correlationId);
        }
    }

    private async Task<Subscription?> TrySettleSubscriptionLookupAsync(string reference, Guid correlationId)
    {
        using var settlementCts = new CancellationTokenSource(SettlementBudget);
        try
        {
            return await TryFindSubscriptionAsync(reference, settlementCts.Token, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio subscription duplicate reconciliation lookup failed correlation {CorrelationId}", correlationId);
            return null;
        }
    }

    private async Task<int?> ResolveCustomerForReadAsync(
        string userName,
        string normalizedUser,
        CancellationToken callToken,
        Guid correlationId)
    {
        var claimKey = CustomerClaimKey(normalizedUser);
        var reference = CustomerReference(normalizedUser);
        var claim = await LoadCustomerClaimAsync(claimKey, callToken);

        if (claim is not null &&
            string.Equals(claim.Status, CompletedStatus, StringComparison.Ordinal) &&
            claim.MaxioCustomerId.HasValue)
        {
            return claim.MaxioCustomerId.Value;
        }

        Customer? customer;
        try
        {
            customer = await TryReadCustomerByReferenceAsync(reference, callToken, correlationId);
        }
        catch (MaxioBillingException ex)
        {
            throw new MaxioBillingException(503, "The billing provider is unavailable; please retry shortly.", ex);
        }

        if (customer?.Id is not int customerId)
        {
            return null;
        }

        if (claim is null)
        {
            await UpsertCompletedCustomerClaimAsync(claimKey, normalizedUser, reference, customerId, callToken);
        }
        else
        {
            await CompleteCustomerClaimAsync(claimKey, normalizedUser, reference, customerId, callToken);
        }

        return customerId;
    }

    private async Task ReconcileUnknownSubscriptionClaimsAsync(string normalizedUser, CancellationToken ct, Guid correlationId)
    {
        _db.ChangeTracker.Clear();
        var unknownClaims = await _db.MaxioSubscriptionClaims
            .AsNoTracking()
            .Where(c => c.UserName == normalizedUser && c.Status == UnknownStatus)
            .ToListAsync(ct);

        foreach (var claim in unknownClaims)
        {
            try
            {
                var found = await TryFindSubscriptionAsync(claim.Reference, ct, correlationId);
                if (found?.Id is not null)
                {
                    var plan = new SubscriptionPlanDto
                    {
                        PlanHandle = claim.PlanHandle,
                        Name = claim.PlanName
                    };
                    await CompleteSubscriptionClaimAsync(
                        claim.ClaimKey, normalizedUser, claim.PlanHandle, plan, claim.Reference,
                        claim.MaxioCustomerId ?? found.Customer?.Id ?? 0, found, ct);
                }
            }
            catch (MaxioBillingException ex)
            {
                _logger.LogWarning(ex, "Maxio subscription claim reconciliation deferred correlation {CorrelationId}", correlationId);
            }
        }
    }

    private async Task<IReadOnlyList<SubscriptionDto>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct, Guid correlationId)
    {
        try
        {
            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);

            return subscriptions
                .Select(x => x.Subscription)
                .Where(s => s is not null)
                .Select(s => MapSubscription(s!))
                .ToList();
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return Array.Empty<SubscriptionDto>();
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnection("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapStatus((int)ex.StatusCode, "ListCustomerSubscriptions", ex, correlationId);
        }
    }

    private async Task<MaxioCustomerClaim?> LoadCustomerClaimAsync(string claimKey, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.MaxioCustomerClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
    }

    private async Task<bool> TryInsertCustomerClaimAsync(MaxioCustomerClaim claim, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.MaxioCustomerClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.ChangeTracker.Clear();
            var exists = await _db.MaxioCustomerClaims.AsNoTracking().AnyAsync(x => x.ClaimKey == claim.ClaimKey, ct);
            if (exists)
            {
                return false;
            }

            throw;
        }
    }

    private async Task CompleteCustomerClaimAsync(
        string claimKey,
        string normalizedUser,
        string reference,
        int customerId,
        CancellationToken ct)
    {
        await UpdateCustomerClaimAsync(claimKey, normalizedUser, reference, CompletedStatus, customerId, ct);
    }

    private async Task UpsertCompletedCustomerClaimAsync(
        string claimKey,
        string normalizedUser,
        string reference,
        int customerId,
        CancellationToken ct)
    {
        await UpdateCustomerClaimAsync(claimKey, normalizedUser, reference, CompletedStatus, customerId, ct);
    }

    private async Task UpdateCustomerClaimAsync(
        string claimKey,
        string normalizedUser,
        string reference,
        string status,
        int? customerId,
        CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                claim = new MaxioCustomerClaim
                {
                    ClaimKey = claimKey,
                    UserName = normalizedUser,
                    Reference = reference,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _db.MaxioCustomerClaims.Add(claim);
            }

            claim.Reference = reference;
            claim.Status = status;
            claim.MaxioCustomerId = customerId;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                throw;
            }

            claim.Reference = reference;
            claim.Status = status;
            claim.MaxioCustomerId = customerId;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task ReleaseCustomerClaimAsync(string claimKey)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey);
            if (claim is not null)
            {
                _db.MaxioCustomerClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release a Maxio customer claim");
        }
    }

    private async Task TryMarkCustomerClaimUnknownAsync(string claimKey, string normalizedUser, string reference)
    {
        try
        {
            await UpdateCustomerClaimAsync(claimKey, normalizedUser, reference, UnknownStatus, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark a Maxio customer claim as unknown");
        }
    }

    private async Task<MaxioSubscriptionClaim?> LoadSubscriptionClaimAsync(string claimKey, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.MaxioSubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
    }

    private async Task<bool> TryInsertSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.ChangeTracker.Clear();
            var exists = await _db.MaxioSubscriptionClaims.AsNoTracking().AnyAsync(x => x.ClaimKey == claim.ClaimKey, ct);
            if (exists)
            {
                return false;
            }

            throw;
        }
    }

    private async Task CompleteSubscriptionClaimAsync(
        string claimKey,
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        int customerId,
        Subscription subscription,
        CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                claim = new MaxioSubscriptionClaim
                {
                    ClaimKey = claimKey,
                    UserName = normalizedUser,
                    PlanHandle = listedHandle,
                    PlanName = matchedPlan.Name,
                    Reference = reference,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _db.MaxioSubscriptionClaims.Add(claim);
            }

            ApplySubscriptionSnapshot(claim, listedHandle, matchedPlan, reference, customerId, subscription);
            claim.Status = CompletedStatus;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                throw;
            }

            ApplySubscriptionSnapshot(claim, listedHandle, matchedPlan, reference, customerId, subscription);
            claim.Status = CompletedStatus;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task UpdateSubscriptionClaimAsync(
        string claimKey,
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        string status,
        int customerId,
        CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                claim = new MaxioSubscriptionClaim
                {
                    ClaimKey = claimKey,
                    UserName = normalizedUser,
                    PlanHandle = listedHandle,
                    PlanName = matchedPlan.Name,
                    Reference = reference,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _db.MaxioSubscriptionClaims.Add(claim);
            }

            claim.PlanHandle = listedHandle;
            claim.PlanName = matchedPlan.Name;
            claim.Reference = reference;
            claim.Status = status;
            claim.MaxioCustomerId = customerId;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey, ct);
            if (claim is null)
            {
                throw;
            }

            claim.PlanHandle = listedHandle;
            claim.PlanName = matchedPlan.Name;
            claim.Reference = reference;
            claim.Status = status;
            claim.MaxioCustomerId = customerId;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(string claimKey)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(x => x.ClaimKey == claimKey);
            if (claim is not null)
            {
                _db.MaxioSubscriptionClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release a Maxio subscription claim");
        }
    }

    private async Task TryMarkSubscriptionClaimUnknownAsync(
        string claimKey,
        string normalizedUser,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        int customerId)
    {
        try
        {
            await UpdateSubscriptionClaimAsync(
                claimKey, normalizedUser, listedHandle, matchedPlan, reference, UnknownStatus, customerId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark a Maxio subscription claim as unknown");
        }
    }

    private static void ApplySubscriptionSnapshot(
        MaxioSubscriptionClaim claim,
        string listedHandle,
        SubscriptionPlanDto matchedPlan,
        string reference,
        int customerId,
        Subscription subscription)
    {
        claim.PlanHandle = listedHandle;
        claim.PlanName = subscription.Product?.Name ?? matchedPlan.Name;
        claim.Reference = reference;
        claim.MaxioCustomerId = subscription.Customer?.Id ?? customerId;
        claim.MaxioSubscriptionId = subscription.Id;
        claim.PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        claim.SubscriptionState = subscription.State?.ToString();
        claim.NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt;
        claim.CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt;
        claim.NextAssessmentAt = subscription.NextAssessmentAt;
        claim.SubscriptionCreatedAt = subscription.CreatedAt;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        var priceInCents = product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            PlanHandle = product.Handle!,
            ProductId = product.Id,
            Name = product.Name ?? product.Handle!,
            Description = product.Description,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.ToString()
        };
    }

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id ?? 0,
            CustomerId = subscription.Customer?.Id,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            State = subscription.State?.ToString(),
            NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static SubscriptionDto MapClaim(MaxioSubscriptionClaim claim)
    {
        var priceInCents = claim.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = claim.MaxioSubscriptionId ?? 0,
            CustomerId = claim.MaxioCustomerId,
            PlanHandle = claim.PlanHandle,
            PlanName = claim.PlanName,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            State = claim.SubscriptionState,
            NextBillingAt = claim.NextBillingAt,
            CurrentPeriodEndsAt = claim.CurrentPeriodEndsAt,
            NextAssessmentAt = claim.NextAssessmentAt,
            CreatedAt = claim.SubscriptionCreatedAt
        };
    }

    private static (string FirstName, string LastName) DeriveCustomerName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";
        if (string.Equals(firstName, lastName, StringComparison.OrdinalIgnoreCase))
        {
            lastName = "Customer";
        }

        return (firstName, lastName);
    }

    private static string NormalizeUser(string userName) => userName.Trim().ToLowerInvariant();

    private static string CustomerClaimKey(string normalizedUser) =>
        $"customer:{Hash(normalizedUser)}";

    private static string CustomerReference(string normalizedUser) =>
        $"eshop-customer-{Hash(normalizedUser)[..40]}";

    private static string SubscriptionClaimKey(string normalizedUser, string planHandle) =>
        $"subscription:{Hash(normalizedUser)}:{Hash(planHandle.ToLowerInvariant())[..40]}";

    private static string SubscriptionReference(string normalizedUser, string planHandle) =>
        $"eshop-subscription-{Hash($"{normalizedUser}:{planHandle.ToLowerInvariant()}")[..48]}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsDuplicateKeyException(Exception ex) =>
        ex is DbUpdateException or InvalidOperationException or ArgumentException;

    private static bool IsSuccessStatusCode(HttpStatusCode statusCode) =>
        (int)statusCode >= 200 && (int)statusCode < 300;

    private MaxioBillingException MapRawError(string operation, ApiException<RawError> ex, Guid correlationId)
    {
        return MapStatus((int)ex.StatusCode, operation, ex, correlationId);
    }

    private MaxioBillingException MapStatus(int statusCode, string operation, Exception ex, Guid correlationId)
    {
        _logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode} correlation {CorrelationId}",
            operation, statusCode, correlationId);
        return statusCode switch
        {
            401 or 403 => new MaxioBillingException(502, "The billing provider is unavailable.", ex),
            404 => new MaxioBillingException(404, "The requested billing resource was not found.", ex),
            429 => new MaxioBillingException(503, "The billing provider is temporarily unavailable.", ex),
            >= 400 and < 500 => new MaxioBillingException(422, "The billing provider rejected the request.", ex),
            _ => new MaxioBillingException(502, "The billing provider returned an error.", ex)
        };
    }

    private MaxioBillingException MapDeserialization(string operation, ResponseDeserializationException ex, Guid correlationId)
    {
        _logger.LogWarning("Maxio {Operation} returned an unreadable response with HTTP {StatusCode} correlation {CorrelationId}",
            operation, (int)ex.StatusCode, correlationId);
        if (IsSuccessStatusCode(ex.StatusCode))
        {
            return new MaxioBillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }

        return MapStatus((int)ex.StatusCode, operation, ex, correlationId);
    }

    private MaxioBillingException MapConnection(string operation, SdkConnectionException ex, Guid correlationId)
    {
        _logger.LogWarning("Maxio {Operation} could not reach the billing provider correlation {CorrelationId}",
            operation, correlationId);
        return new MaxioBillingException(503, "The billing provider is unavailable; please retry shortly.", ex);
    }

    private MaxioBillingException MapAuth(string operation, AuthSchemeException ex, Guid correlationId)
    {
        _logger.LogError(ex, "Maxio {Operation} failed authentication setup correlation {CorrelationId}",
            operation, correlationId);
        return new MaxioBillingException(502, "The billing provider is not configured correctly.", ex);
    }
}
