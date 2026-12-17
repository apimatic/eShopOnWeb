using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Configuration;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioSubscriptionBillingService : IMaxioSubscriptionBillingService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 25;
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly IAppLogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioSettings> settings,
        IAppLogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    public static string BuildCustomerReference(string userId) => userId;

    public static string BuildSubscriptionReference(string userId) => $"eshop-sub-{userId}";

    public async Task<PlanCatalogResult> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyId = $"handle:{_settings.ProductFamilyHandle}";
        var plans = new List<SubscriptionPlanInfo>();
        var page = 1;
        var truncated = false;

        while (true)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                var detail = string.Empty;
                if (ex.Error.TryGetString(out var message))
                {
                    detail = message;
                }
                else if (ex.Error.TryGetRawError(out var raw))
                {
                    detail = SafeReadRaw(raw);
                }

                throw MapApiError(ex.StatusCode, detail, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationError(ex);
            }
            catch (SdkConnectionException ex)
            {
                throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond.", ex);
            }
            catch (AuthSchemeException ex)
            {
                throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
            }

            if (response is null || response.Count == 0)
            {
                break;
            }

            foreach (var item in response)
            {
                if (item is null)
                {
                    continue;
                }

                var product = item.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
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
                break;
            }

            page++;
        }

        _logger.LogInformation(
            "Listed {PlanCount} Maxio subscription plans for product family handle {ProductFamilyHandle}; truncated={IsTruncated}.",
            plans.Count,
            _settings.ProductFamilyHandle,
            truncated);

        return new PlanCatalogResult(plans, truncated);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userId,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioSubscriptionBillingException(400, "plan_handle_required", "A plan handle is required.");
        }

        var normalizedHandle = planHandle.Trim();
        var catalog = await ListPlansAsync(cancellationToken);
        var selectedPlan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, normalizedHandle, StringComparison.Ordinal));
        if (selectedPlan is null)
        {
            if (catalog.IsTruncated)
            {
                throw new MaxioSubscriptionBillingException(503, "plan_catalog_truncated", "The plan catalog could not be fully read; try again later.");
            }

            throw new MaxioSubscriptionBillingException(400, "unknown_plan", "The requested plan is not available.");
        }

        var customerId = await EnsureCustomerAsync(userId, email, cancellationToken);
        var enrollment = await EnsureSubscriptionAsync(userId, customerId, selectedPlan.Handle, cancellationToken);

        _logger.LogInformation(
            "Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}: state={State}, wasCreated={WasCreated}.",
            enrollment.Subscription.Id?.ToString() ?? "unknown",
            userId,
            selectedPlan.Handle,
            enrollment.Subscription.State ?? "unknown",
            enrollment.WasCreated);

        return enrollment;
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var customerId = await ResolveCustomerIdAsync(userId, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return Array.Empty<SubscriptionInfo>();
            }

            throw MapRawApiError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
        }

        if (responses is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        return responses
            .Where(r => r?.Subscription is not null)
            .Select(r => MapSubscription(r.Subscription!))
            .ToList();
    }

    private async Task<int> EnsureCustomerAsync(string userId, string email, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var (claim, created) = await TryClaimCustomerAsync(userId, reference, cancellationToken);

        if (claim.MaxioCustomerId is int existingCustomerId)
        {
            return existingCustomerId;
        }

        int? foundId;
        try
        {
            foundId = await TryFindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch
        {
            if (created)
            {
                await ReleaseCustomerClaimAsync(claim);
            }

            throw;
        }

        if (foundId is int reconciledCustomerId)
        {
            await RecordCustomerIdAsync(claim, reconciledCustomerId);
            _logger.LogInformation("Reconciled existing Maxio customer {CustomerId} for user {UserId}.", reconciledCustomerId, userId);
            return reconciledCustomerId;
        }

        if (!created)
        {
            if (DateTimeOffset.UtcNow - claim.UpdatedAt < ClaimStaleAfter)
            {
                throw new MaxioSubscriptionBillingException(409, "customer_provisioning_in_progress", "Customer provisioning is already in progress for this account.");
            }

            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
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
                            FirstName = DeriveFirstName(email),
                            LastName = "Customer",
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                cancellationToken: cancellationToken);

            var customerId = response.Customer.Id
                ?? throw new MaxioSubscriptionBillingException(502, "provider_response_invalid", "Billing provider returned a customer without an identifier.");

            await RecordCustomerIdAsync(claim, customerId);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}.", customerId, userId);
            return customerId;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = DescribeCreateCustomerError(ex);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var recoveredId = await TryFindCustomerByReferenceAsync(reference, cancellationToken);
                if (recoveredId is int recoveredCustomerId)
                {
                    await RecordCustomerIdAsync(claim, recoveredCustomerId);
                    _logger.LogInformation("Recovered Maxio customer {CustomerId} after duplicate reference for user {UserId}.", recoveredCustomerId, userId);
                    return recoveredCustomerId;
                }
            }

            await ReleaseCustomerClaimAsync(claim);
            throw MapApiError(ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode(ex.StatusCode))
            {
                var recoveredId = await TryFindCustomerByReferenceAsync(reference, cancellationToken);
                if (recoveredId is int recoveredCustomerId)
                {
                    await RecordCustomerIdAsync(claim, recoveredCustomerId);
                    return recoveredCustomerId;
                }

                throw new MaxioSubscriptionBillingException(502, "provider_response_unreadable", "Billing provider returned a response that could not be read.", ex);
            }

            await ReleaseCustomerClaimAsync(claim);
            throw MapDeserializationError(ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Maxio customer create outcome unknown for user {UserId}; reconciling by reference. {Message}", userId, ex.Message);
            var recoveredId = await TryFindCustomerByReferenceAsync(reference, cancellationToken);
            if (recoveredId is int settledCustomerId)
            {
                await RecordCustomerIdAsync(claim, settledCustomerId);
                _logger.LogInformation("Settled unknown Maxio customer create for user {UserId} as customer {CustomerId}.", userId, settledCustomerId);
                return settledCustomerId;
            }

            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond; the customer was not created.", ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
        }
    }

    private async Task<SubscriptionEnrollmentResult> EnsureSubscriptionAsync(
        string userId,
        int customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var reference = BuildSubscriptionReference(userId);
        var (claim, created) = await TryClaimSubscriptionAsync(userId, reference, planHandle, cancellationToken);

        if (claim.MaxioSubscriptionId is int existingSubscriptionId)
        {
            var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return new SubscriptionEnrollmentResult(found, false);
            }

            _logger.LogWarning(
                "Stored Maxio subscription {SubscriptionId} for user {UserId} was not found by reference; retrying enrollment.",
                existingSubscriptionId,
                userId);
            claim.MaxioSubscriptionId = null;
            claim.PlanHandle = planHandle;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            SubscriptionInfo? found;
            try
            {
                found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            }
            catch
            {
                if (created)
                {
                    await ReleaseSubscriptionClaimAsync(claim);
                }

                throw;
            }

            if (found is not null)
            {
                await RecordSubscriptionIdAsync(claim, found.Id, planHandle);
                _logger.LogInformation("Reconciled existing Maxio subscription {SubscriptionId} for user {UserId}.", found.Id?.ToString() ?? "unknown", userId);
                return new SubscriptionEnrollmentResult(found, false);
            }

            if (!created)
            {
                if (DateTimeOffset.UtcNow - claim.UpdatedAt < ClaimStaleAfter)
                {
                    throw new MaxioSubscriptionBillingException(409, "subscription_provisioning_in_progress", "Subscription provisioning is already in progress for this account.");
                }

                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }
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
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                cancellationToken: cancellationToken);

            var subscription = response.Subscription
                ?? throw new MaxioSubscriptionBillingException(502, "provider_response_invalid", "Billing provider returned an empty subscription response.");

            await RecordSubscriptionIdAsync(claim, subscription.Id, planHandle);
            return new SubscriptionEnrollmentResult(MapSubscription(subscription), true);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = DescribeCreateSubscriptionError(ex);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (found is not null)
                {
                    await RecordSubscriptionIdAsync(claim, found.Id, planHandle);
                    _logger.LogInformation("Recovered Maxio subscription {SubscriptionId} after provider rejected duplicate for user {UserId}.", found.Id?.ToString() ?? "unknown", userId);
                    return new SubscriptionEnrollmentResult(found, false);
                }
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw MapApiError(ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode(ex.StatusCode))
            {
                var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (found is not null)
                {
                    await RecordSubscriptionIdAsync(claim, found.Id, planHandle);
                    return new SubscriptionEnrollmentResult(found, false);
                }

                throw new MaxioSubscriptionBillingException(502, "provider_response_unreadable", "Billing provider returned a response that could not be read.", ex);
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw MapDeserializationError(ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Maxio subscription create outcome unknown for user {UserId}; reconciling by reference. {Message}", userId, ex.Message);
            var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                await RecordSubscriptionIdAsync(claim, found.Id, planHandle);
                _logger.LogInformation("Settled unknown Maxio subscription create for user {UserId} as subscription {SubscriptionId}.", userId, found.Id?.ToString() ?? "unknown");
                return new SubscriptionEnrollmentResult(found, false);
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond; the subscription was not created.", ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
        }
    }

    private async Task<int?> ResolveCustomerIdAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim?.MaxioCustomerId is int customerId)
        {
            return customerId;
        }

        var foundId = await TryFindCustomerByReferenceAsync(reference, cancellationToken);
        if (foundId is not int recoveredId)
        {
            return null;
        }

        if (claim is null)
        {
            var (newClaim, created) = await TryClaimCustomerAsync(userId, reference, cancellationToken);
            if (newClaim.MaxioCustomerId is int existingId)
            {
                return existingId;
            }

            await RecordCustomerIdAsync(newClaim, recoveredId);
            if (!created)
            {
                _logger.LogInformation("Recovered and recorded Maxio customer {CustomerId} for user {UserId}.", recoveredId, userId);
            }
        }
        else
        {
            await RecordCustomerIdAsync(claim, recoveredId);
        }

        return recoveredId;
    }

    private async Task<(MaxioCustomerClaim Claim, bool Created)> TryClaimCustomerAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerClaim
        {
            UserId = userId,
            Reference = reference,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            _db.MaxioCustomerClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Created)> TryClaimSubscriptionAsync(
        string userId,
        string reference,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            Reference = reference,
            PlanHandle = planHandle,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            _db.MaxioSubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task RecordCustomerIdAsync(MaxioCustomerClaim claim, int customerId)
    {
        claim.MaxioCustomerId = customerId;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RecordSubscriptionIdAsync(MaxioSubscriptionClaim claim, int? subscriptionId, string planHandle)
    {
        claim.MaxioSubscriptionId = subscriptionId;
        claim.PlanHandle = planHandle;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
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
            _logger.LogWarning("Failed to release Maxio customer claim for user {UserId}: {Message}", claim.UserId, ex.Message);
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
            _logger.LogWarning("Failed to release Maxio subscription claim for user {UserId}: {Message}", claim.UserId, ex.Message);
        }
    }

    private async Task<int?> TryFindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer.Id
                ?? throw new MaxioSubscriptionBillingException(502, "provider_response_invalid", "Billing provider returned a customer without an identifier.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawApiError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
        }
    }

    private async Task<SubscriptionInfo?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription is null ? null : MapSubscription(response.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetRawError(out var raw) ? SafeReadRaw(raw) : string.Empty;
            throw MapApiError(ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_unreachable", "Billing provider did not respond.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioSubscriptionBillingException(502, "provider_auth_unavailable", "Billing provider credentials are not configured correctly.", ex);
        }
    }

    private static SubscriptionPlanInfo MapPlan(Product product)
    {
        var priceInCents = product.PriceInCents;
        return new SubscriptionPlanInfo(
            product.Id,
            product.Handle!,
            product.Name,
            priceInCents,
            ToPrice(priceInCents),
            product.Interval,
            product.IntervalUnit?.ToString());
    }

    private static SubscriptionInfo MapSubscription(Subscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents;
        return new SubscriptionInfo(
            subscription.Id,
            subscription.Customer?.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            priceInCents,
            ToPrice(priceInCents),
            subscription.State?.ToString(),
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.Reference);
    }

    private static decimal? ToPrice(long? priceInCents) => priceInCents.HasValue ? priceInCents.Value / 100m : null;

    private static string DeriveFirstName(string email)
    {
        var atIndex = email.IndexOf('@');
        var candidate = atIndex > 0 ? email[..atIndex] : email;
        return string.IsNullOrWhiteSpace(candidate) ? "Customer" : candidate;
    }

    private static string DescribeCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        if (ex.Error.TryGetCustomerErrorResponseModel(out var payload) && payload.Errors is not null)
        {
            return payload.Errors.Match(
                onCustomerError: e => e.Customer ?? "Customer validation failed.",
                onListOfString: errors => string.Join("; ", errors),
                otherwise: _ => "Customer validation failed.");
        }

        return ex.Error.TryGetRawError(out var raw) ? SafeReadRaw(raw) : "Customer request rejected.";
    }

    private static string DescribeCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        if (ex.Error.TryGetErrorListResponseModel(out var payload) && payload.Errors is not null)
        {
            return string.Join("; ", payload.Errors);
        }

        return ex.Error.TryGetRawError(out var raw) ? SafeReadRaw(raw) : "Subscription request rejected.";
    }

    private static MaxioSubscriptionBillingException MapApiError(HttpStatusCode statusCode, string detail, Exception innerException)
    {
        var code = (int)statusCode;
        if (code is 401 or 403)
        {
            return new MaxioSubscriptionBillingException(502, "provider_auth_rejected", "Billing provider is unavailable.", innerException);
        }

        if (code == 429)
        {
            return new MaxioSubscriptionBillingException(503, "provider_rate_limited", "Billing provider is temporarily unavailable.", innerException);
        }

        if (code is >= 400 and < 500)
        {
            var message = string.IsNullOrWhiteSpace(detail) ? "Billing provider rejected the request." : Truncate(detail);
            return new MaxioSubscriptionBillingException(code, "provider_rejected", message, innerException);
        }

        return new MaxioSubscriptionBillingException(502, "provider_error", "Billing provider is unavailable.", innerException);
    }

    private static MaxioSubscriptionBillingException MapRawApiError(ApiException<RawError> ex)
    {
        return MapApiError(ex.StatusCode, SafeReadRaw(ex.Error), ex);
    }

    private static MaxioSubscriptionBillingException MapDeserializationError(ResponseDeserializationException ex)
    {
        if (IsSuccessStatusCode(ex.StatusCode))
        {
            return new MaxioSubscriptionBillingException(502, "provider_response_unreadable", "Billing provider returned a response that could not be read.", ex);
        }

        return MapApiError(ex.StatusCode, "Billing provider rejected the request.", ex);
    }

    private static bool IsSuccessStatusCode(HttpStatusCode statusCode) => (int)statusCode is >= 200 and < 300;

    private static string SafeReadRaw(RawError raw)
    {
        try
        {
            return Truncate(raw.ReadAsString());
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string? value, int maxLength = 512)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}

