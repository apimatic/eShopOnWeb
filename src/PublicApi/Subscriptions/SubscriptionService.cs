using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts every Maxio call for the subscription capability. One place owns the total timeout,
/// error translation, store-enforced duplicate claims and reconciliation of ambiguous writes.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);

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

    public async Task<SubscriptionPlanListDto> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var pageCount = 0;

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await Bounded(token => ListProductsPageAsync(page, token), cancellationToken);
            pageCount = page;

            plans.AddRange(products
                .Select(item => item.Product)
                .OfType<Product>()
                .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
                .Select(MapPlan));

            if (products.Count < PerPage)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
                _logger.LogWarning(
                    "Subscription plan list reached the {MaxPages}-page cap; response is truncated.",
                    MaxPages);
            }
        }

        return new SubscriptionPlanListDto
        {
            Plans = plans,
            PageCount = pageCount,
            Truncated = truncated
        };
    }

    public async Task<SubscriptionConfirmationDto> SubscribeAsync(
        SubscriptionUser user,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioServiceException("A plan handle is required.", HttpStatusCode.BadRequest);
        }

        // The list operation is the only legal source of plan handles. Do not trust a caller
        // handle merely because a product with that handle exists at the provider.
        var availablePlans = await ListPlansAsync(cancellationToken);
        var selectedPlan = availablePlans.Plans.FirstOrDefault(plan =>
            string.Equals(plan.Handle, planHandle, StringComparison.Ordinal));

        if (selectedPlan is null)
        {
            throw new MaxioServiceException("The selected subscription plan is not available.", HttpStatusCode.BadRequest);
        }

        var customerId = await EnsureCustomerAsync(user, cancellationToken);
        var reference = BuildSubscriptionReference(user.UserKey, planHandle);
        return await CreateSubscriptionAsync(user, customerId, selectedPlan, reference, cancellationToken);
    }

    public async Task<SubscriptionListDto> GetMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken)
    {
        var customer = await Bounded(token => FindCustomerAsync(userKey, token), cancellationToken);
        if (customer?.Id is not int customerId)
        {
            return new SubscriptionListDto();
        }

        var subscriptions = await Bounded(
            token => ListCustomerSubscriptionsAsync(customerId, token),
            cancellationToken);

        return new SubscriptionListDto
        {
            Subscriptions = subscriptions
                .Select(response => MapSubscription(response.Subscription))
                .Where(subscription => subscription is not null)
                .Select(subscription => subscription!)
                .ToList()
        };
    }

    private async Task<int> EnsureCustomerAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var claimId = $"customer:{user.UserKey}";
        var claim = new SubscriptionClaim
        {
            Id = claimId,
            Kind = "Customer",
            UserKey = user.UserKey,
            State = SubscriptionClaim.States.Pending,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        _db.SubscriptionClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsDuplicateClaimException(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogInformation("Customer claim already exists; reconciling instead of creating another.");
            return await ReconcileExistingCustomerClaimAsync(claimId, user, cancellationToken);
        }

        try
        {
            var customer = await Bounded(token => FindCustomerAsync(user.UserKey, token), cancellationToken)
                ?? await Bounded(token => CreateCustomerAsync(user, token), cancellationToken);

            if (customer.Id is not int customerId)
            {
                throw new MaxioServiceException("Maxio did not return a customer identifier.", HttpStatusCode.BadGateway);
            }

            claim.State = SubscriptionClaim.States.Completed;
            claim.ProviderCustomerId = customerId;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return customerId;
        }
        catch (MaxioServiceException ex) when (ex.IsAmbiguous)
        {
            var customer = await Bounded(token => FindCustomerAsync(user.UserKey, token), cancellationToken);
            if (customer?.Id is int customerId)
            {
                claim.State = SubscriptionClaim.States.Completed;
                claim.ProviderCustomerId = customerId;
                claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return customerId;
            }

            claim.State = SubscriptionClaim.States.Unknown;
            claim.FailureDetail = ex.Message;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            throw new MaxioServiceException(
                "The customer enrollment outcome is unknown. Retry after reconciliation.",
                HttpStatusCode.BadGateway,
                isAmbiguous: true,
                innerException: ex);
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    private async Task<int> ReconcileExistingCustomerClaimAsync(
        string claimId,
        SubscriptionUser user,
        CancellationToken cancellationToken)
    {
        var existing = await _db.SubscriptionClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(claim => claim.Id == claimId, cancellationToken);

        if (existing?.State == SubscriptionClaim.States.Completed && existing.ProviderCustomerId.HasValue)
        {
            return existing.ProviderCustomerId.Value;
        }

        var customer = await Bounded(token => FindCustomerAsync(user.UserKey, token), cancellationToken);
        if (customer?.Id is int customerId)
        {
            var tracked = await _db.SubscriptionClaims.FirstOrDefaultAsync(claim => claim.Id == claimId, cancellationToken);
            if (tracked is not null)
            {
                tracked.State = SubscriptionClaim.States.Completed;
                tracked.ProviderCustomerId = customerId;
                tracked.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }

            return customerId;
        }

        throw new SubscriptionConflictException(
            "A customer enrollment for this user is already in progress or has an unknown outcome.");
    }

    private async Task<SubscriptionConfirmationDto> CreateSubscriptionAsync(
        SubscriptionUser user,
        int customerId,
        SubscriptionPlanDto plan,
        string reference,
        CancellationToken cancellationToken)
    {
        var claimId = $"subscription:{reference}";
        var claim = new SubscriptionClaim
        {
            Id = claimId,
            Kind = "Subscription",
            UserKey = user.UserKey,
            PlanHandle = plan.Handle,
            State = SubscriptionClaim.States.Pending,
            SubscriptionReference = reference,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        _db.SubscriptionClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsDuplicateClaimException(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogInformation("Subscription claim already exists; reconciling instead of enrolling twice.");
            return await ReconcileExistingSubscriptionClaimAsync(claimId, reference, cancellationToken);
        }

        try
        {
            var created = await Bounded(
                token => CreateSubscriptionAsync(plan.Handle!, customerId, reference, token),
                cancellationToken);

            if (created.Id is not int subscriptionId)
            {
                throw new MaxioServiceException(
                    "Maxio did not return a subscription identifier.",
                    HttpStatusCode.BadGateway,
                    isAmbiguous: true);
            }

            claim.State = SubscriptionClaim.States.Completed;
            claim.ProviderSubscriptionId = subscriptionId;
            claim.PlanName = plan.Name;
            claim.PriceInCents = created.ProductPriceInCents ?? plan.PriceInCents;
            claim.SubscriptionState = created.State?.Value;
            claim.NextBillingAt = created.CurrentPeriodEndsAt;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            return MapSubscription(created) ?? throw new MaxioServiceException(
                "Maxio returned an unusable subscription confirmation.",
                HttpStatusCode.BadGateway,
                isAmbiguous: true,
                innerException: null);
        }
        catch (MaxioServiceException ex) when (ex.IsAmbiguous)
        {
            var existing = await Bounded(token => FindSubscriptionAsync(reference, token), cancellationToken);
            if (existing is not null)
            {
                claim.State = SubscriptionClaim.States.Completed;
                claim.ProviderSubscriptionId = existing.Id;
                claim.SubscriptionReference = existing.Reference ?? reference;
                claim.PlanName = existing.Product?.Name ?? plan.Name;
                claim.PriceInCents = existing.ProductPriceInCents ?? plan.PriceInCents;
                claim.SubscriptionState = existing.State?.Value;
                claim.NextBillingAt = existing.CurrentPeriodEndsAt;
                claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return MapSubscription(existing)!;
            }

            claim.State = SubscriptionClaim.States.Unknown;
            claim.FailureDetail = ex.Message;
            claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            throw new MaxioServiceException(
                "The subscription enrollment outcome is unknown. Retry after reconciliation.",
                HttpStatusCode.BadGateway,
                isAmbiguous: true,
                innerException: ex);
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    private async Task<SubscriptionConfirmationDto> ReconcileExistingSubscriptionClaimAsync(
        string claimId,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await Bounded(token => FindSubscriptionAsync(reference, token), cancellationToken);
        if (existing is null)
        {
            throw new SubscriptionConflictException(
                "A subscription enrollment for this plan is already in progress or has an unknown outcome.");
        }

        var tracked = await _db.SubscriptionClaims.FirstOrDefaultAsync(claim => claim.Id == claimId, cancellationToken);
        if (tracked is not null)
        {
            tracked.State = SubscriptionClaim.States.Completed;
            tracked.ProviderSubscriptionId = existing.Id;
            tracked.SubscriptionReference = existing.Reference ?? reference;
            tracked.PlanHandle = existing.Product?.Handle ?? tracked.PlanHandle;
            tracked.PlanName = existing.Product?.Name;
            tracked.PriceInCents = existing.ProductPriceInCents;
            tracked.SubscriptionState = existing.State?.Value;
            tracked.NextBillingAt = existing.CurrentPeriodEndsAt;
            tracked.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

        return MapSubscription(existing)!;
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.SubscriptionClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release subscription claim {ClaimId}.", claim.Id);
        }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        return await call(cts.Token);
    }

    private async Task<IReadOnlyList<ProductResponse>> ListProductsPageAsync(int page, CancellationToken ct)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PerPage,
                    IncludeArchived = false
                },
                cancellationToken: ct);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.TryGetString(out var message)
                ? message
                : ex.Error.TryGetRawError(out var raw) ? SafeDetail(raw.ReadAsString()) : null;
            _logger.LogWarning(
                "Maxio plan list failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                detail);
            throw new MaxioServiceException("Subscription plans could not be loaded.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Subscription plans could not be loaded.");
        }
    }

    private async Task<Customer?> FindCustomerAsync(string userKey, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userKey },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio customer lookup failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                SafeDetail(ex.Error.ReadAsString()));
            throw new MaxioServiceException("Customer lookup failed.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Customer lookup failed.");
        }
    }

    private async Task<Customer> CreateCustomerAsync(SubscriptionUser user, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user.FirstName,
                            LastName = user.LastName,
                            Email = user.Email,
                            Reference = user.UserKey
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: ct);

            return response.Customer ?? throw new MaxioServiceException(
                "Maxio did not return a customer.",
                HttpStatusCode.BadGateway);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null
                ? model.Errors.Match(
                    onCustomerError: error => error.Customer ?? "customer error",
                    onListOfString: errors => string.Join("; ", errors),
                    otherwise: raw => SafeDetail(raw.ToString()))
                : ex.Error.TryGetRawError(out var raw) ? SafeDetail(raw.ReadAsString()) : null;

            _logger.LogWarning(
                "Maxio customer create failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                detail);
            throw new MaxioServiceException("Maxio rejected the customer details.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Customer enrollment failed.", isWrite: true);
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string reference,
        CancellationToken ct)
    {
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
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: ct);

            return response.Subscription ?? throw new MaxioServiceException(
                "Maxio did not return a subscription.",
                HttpStatusCode.BadGateway,
                isAmbiguous: true);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetErrorListResponseModel(out var model)
                ? string.Join("; ", model.Errors)
                : ex.Error.TryGetRawError(out var raw) ? SafeDetail(raw.ReadAsString()) : null;

            _logger.LogWarning(
                "Maxio subscription create failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                detail);
            throw new MaxioServiceException("Maxio rejected the subscription request.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Subscription enrollment failed.", isWrite: true);
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetRawError(out var raw) ? SafeDetail(raw.ReadAsString()) : null;
            _logger.LogWarning(
                "Maxio subscription lookup failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                detail);
            throw new MaxioServiceException("Subscription lookup failed.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Subscription lookup failed.");
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio customer subscription list failed with HTTP {Status}: {Detail}",
                (int)ex.StatusCode,
                SafeDetail(ex.Error.ReadAsString()));
            throw new MaxioServiceException("Subscriptions could not be loaded.", ex.StatusCode, innerException: ex);
        }
        catch (Exception ex) when (IsBoundaryFailure(ex))
        {
            throw TranslateBoundaryFailure(ex, "Subscriptions could not be loaded.");
        }
    }

    private static bool IsDuplicateClaimException(Exception ex) =>
        ex is DbUpdateException or ArgumentException;

    private static bool IsBoundaryFailure(Exception ex) =>
        ex is ResponseDeserializationException
        or SdkTimeoutException
        or SdkConnectionException
        or AuthSchemeException;

    private MaxioServiceException TranslateBoundaryFailure(Exception ex, string message, bool isWrite = false)
    {
        var status = ex is ApiException apiException ? apiException.StatusCode : (HttpStatusCode?)null;
        var ambiguous = false;
        if (isWrite)
        {
            ambiguous = ex is SdkTimeoutException or SdkConnectionException;
            if (ex is ResponseDeserializationException deserialization)
            {
                var code = (int)deserialization.StatusCode;
                ambiguous = code >= 200 && code < 300;
            }
        }

        _logger.LogWarning(ex, "Maxio SDK boundary failure ({ExceptionType}).", ex.GetType().Name);
        return new MaxioServiceException(message, status, ambiguous, ex);
    }

    private static string BuildSubscriptionReference(string userKey, string planHandle)
    {
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{userKey}|{planHandle}"));
        return $"eshopsub-{Convert.ToHexString(hash).ToLowerInvariant()[..24]}";
    }

    private static SubscriptionPlanDto MapPlan(Product product) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        PricePointId = product.ProductPricePointId,
        PricePointHandle = product.ProductPricePointHandle,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        Description = product.Description
    };

    private static SubscriptionConfirmationDto? MapSubscription(Subscription? subscription)
    {
        if (subscription is null)
        {
            return null;
        }

        return new SubscriptionConfirmationDto
        {
            SubscriptionId = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents,
            State = subscription.State?.Value,
            NextBillingAt = subscription.CurrentPeriodEndsAt
        };
    }

    private static string SafeDetail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "no detail returned";
        }

        value = value.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= 300 ? value : value[..300] + "...";
    }
}
