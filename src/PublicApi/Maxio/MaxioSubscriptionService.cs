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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 5;
    private static readonly TimeSpan TotalRequestBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _userManager = userManager;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        WithDeadlineAsync(GetPlansCoreAsync, cancellationToken);

    public Task<SubscriptionConfirmationDto> SubscribeAsync(
        string userName,
        string planHandle,
        Guid idempotencyKey,
        CancellationToken cancellationToken) =>
        WithDeadlineAsync(ct => SubscribeCoreAsync(userName, planHandle, idempotencyKey, ct), cancellationToken);

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken) =>
        WithDeadlineAsync(ct => GetMySubscriptionsCoreAsync(userName, ct), cancellationToken);

    private async Task<T> WithDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TotalRequestBudget);
        return await operation(deadline.Token);
    }

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await ListPlanPageAsync(page, cancellationToken);
            plans.AddRange(products.Select(product => ToPlan(product.Product)).Where(plan => plan is not null)!);

            if (products.Count < PageSize)
            {
                return new SubscriptionPlansResponse(plans, false);
            }
        }

        var lookahead = await ListPlanPageAsync(MaxPlanPages + 1, cancellationToken);
        truncated = lookahead.Any(item => ToPlan(item.Product) is not null);
        return new SubscriptionPlansResponse(plans, truncated);
    }

    private Task<IReadOnlyList<ProductResponse>> ListPlanPageAsync(int page, CancellationToken cancellationToken) =>
        _client.ProductFamilies.ListProductsForProductFamily(
            new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            },
            ReadOptions(),
            cancellationToken);

    private async Task<CollectionMethod> GetCardlessCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var response = await _client.Sites.ReadSite(ReadOptions(), cancellationToken);
        return response.Site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            _ => throw new MaxioIntegrationException(
                502,
                "Billing configuration unavailable",
                "Maxio did not report the site's invoicing architecture.")
        };
    }

    private static SubscriptionPlanDto? ToPlan(Product product)
    {
        if (product.ArchivedAt is not null || product.RequireCreditCard != false ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is null)
        {
            return null;
        }

        return new SubscriptionPlanDto(
            product.Handle,
            product.Name,
            product.PriceInCents.Value,
            product.Interval,
            product.IntervalUnit?.Value);
    }

    private async Task<SubscriptionConfirmationDto> SubscribeCoreAsync(
        string userName,
        string planHandle,
        Guid idempotencyKey,
        CancellationToken cancellationToken)
    {
        var user = await GetUserAsync(userName);
        var catalog = await GetPlansCoreAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(
            candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            throw new MaxioIntegrationException(404, "Plan not found", "That plan is not available for subscription.");
        }

        var collectionMethod = await GetCardlessCollectionMethodAsync(cancellationToken);

        var customerReference = CustomerReferenceForUserId(user.Id);
        var legacyCustomerReference = LegacyCustomerReferenceForUserName(user.UserName ?? user.Id);
        var subscriptionReference = SubscriptionReferenceFor(user.UserName ?? user.Id, idempotencyKey);
        var enrollmentKey = EnrollmentKeyFor(user.Id, idempotencyKey);
        var enrollment = await ClaimEnrollmentAsync(
            enrollmentKey,
            user.Id,
            plan.Handle,
            subscriptionReference,
            cancellationToken);

        if (!string.Equals(enrollment.PlanHandle, plan.Handle, StringComparison.Ordinal))
        {
            throw new MaxioIntegrationException(409, "Idempotency key conflict", "This Idempotency-Key was already used for another plan.");
        }

        var existingSubscription = await FindSubscriptionByReferenceAsync(
            enrollment.SubscriptionReference,
            reconciliation: enrollment.State != MaxioWriteState.Pending,
            cancellationToken);

        if (existingSubscription?.Id is int existingId)
        {
            await MarkEnrollmentCompleteAsync(enrollment, enrollment.CustomerId, existingId);
            return ToConfirmation(existingSubscription, plan);
        }

        if (enrollment.State != MaxioWriteState.Pending)
        {
            throw UnknownSubscriptionOutcome();
        }

        var customerId = await EnsureCustomerAsync(user, customerReference, legacyCustomerReference, cancellationToken);

        if (!await TryStartEnrollmentAsync(enrollment, cancellationToken))
        {
            existingSubscription = await FindSubscriptionByReferenceAsync(
                enrollment.SubscriptionReference,
                reconciliation: true,
                cancellationToken);
            if (existingSubscription?.Id is int racedId)
            {
                await MarkEnrollmentCompleteAsync(enrollment, customerId, racedId);
                return ToConfirmation(existingSubscription, plan);
            }

            throw new MaxioIntegrationException(409, "Subscription is processing", "The subscription request is already being processed. Retry with the same Idempotency-Key.");
        }

        enrollment.CustomerId = customerId;
        enrollment.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);

        SubscriptionResponse response;
        try
        {
            using var writeScope = MaxioWriteScope.Begin();
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collectionMethod,
                            Reference = enrollment.SubscriptionReference
                        }
                    }
                },
                WriteOptions(),
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> exception) when (
            exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
            exception.Error.TryGetErrorListResponseModel(out _))
        {
            await ReleaseEnrollmentAsync(enrollment);
            throw new MaxioIntegrationException(422, "Subscription rejected", "Maxio rejected the subscription request.", exception);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Maxio subscription write for {TraceId} has an uncertain outcome.", CurrentTraceId());
            return await ReconcileSubscriptionWriteAsync(enrollment, plan, cancellationToken);
        }

        if (response.Subscription?.Id is not int subscriptionId)
        {
            return await ReconcileSubscriptionWriteAsync(enrollment, plan, cancellationToken);
        }

        await MarkEnrollmentCompleteAsync(enrollment, customerId, subscriptionId);
        return ToConfirmation(response.Subscription, plan);
    }

    private async Task<ApplicationUser> GetUserAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioIntegrationException(401, "Authentication required", "The authenticated token has no user name.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new MaxioIntegrationException(401, "Authentication required", "The authenticated account could not be found.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioIntegrationException(400, "Email required", "The account needs an email address before it can subscribe.");
        }

        return user;
    }

    private async Task<MaxioCustomerLink> ClaimCustomerAsync(
        string userId,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var current = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (current is not null)
        {
            return current;
        }

        var claim = new MaxioCustomerLink
        {
            UserId = userId,
            CustomerReference = customerReference,
            State = MaxioWriteState.Pending
        };
        _db.MaxioCustomerLinks.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (IsClaimConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            current = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
            if (current is null)
            {
                throw;
            }

            return current;
        }
    }

    private async Task<int> EnsureCustomerAsync(
        ApplicationUser user,
        string customerReference,
        string legacyCustomerReference,
        CancellationToken cancellationToken)
    {
        var link = await ClaimCustomerAsync(user.Id, customerReference, cancellationToken);
        if (link.State == MaxioWriteState.Complete && link.CustomerId is int existingId)
        {
            return existingId;
        }

        customerReference = link.CustomerReference;

        var remoteCustomer = await ReadCustomerByReferenceAsync(customerReference, reconciliation: link.State != MaxioWriteState.Pending, cancellationToken);
        if (remoteCustomer?.Id is int remoteId)
        {
            await MarkCustomerCompleteAsync(link, remoteId);
            return remoteId;
        }

        if (link.State != MaxioWriteState.Pending)
        {
            throw UnknownCustomerOutcome();
        }

        if (!string.Equals(customerReference, legacyCustomerReference, StringComparison.Ordinal))
        {
            var legacyCustomer = await ReadCustomerByReferenceAsync(
                legacyCustomerReference,
                reconciliation: false,
                cancellationToken);
            if (legacyCustomer?.Id is int legacyCustomerId)
            {
                link.CustomerReference = legacyCustomerReference;
                await MarkCustomerCompleteAsync(link, legacyCustomerId);
                return legacyCustomerId;
            }
        }

        if (!await TryStartCustomerAsync(link, cancellationToken))
        {
            var afterRace = await ReadCustomerByReferenceAsync(customerReference, reconciliation: true, cancellationToken);
            if (afterRace?.Id is int racedId)
            {
                await MarkCustomerCompleteAsync(link, racedId);
                return racedId;
            }

            throw new MaxioIntegrationException(409, "Customer setup is processing", "Customer creation is already being processed. Retry the request shortly.");
        }

        CustomerResponse response;
        try
        {
            using var writeScope = MaxioWriteScope.Begin();
            response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user.UserName ?? user.Email!,
                            LastName = "eShopOnWeb",
                            Email = user.Email!,
                            Reference = customerReference
                        }
                    }
                },
                WriteOptions(),
                cancellationToken);
        }
        catch (ApiException<CreateCustomerError> exception) when (
            exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
            exception.Error.TryGetCustomerErrorResponseModel(out _))
        {
            await ReleaseCustomerClaimAsync(link);
            throw new MaxioIntegrationException(422, "Customer rejected", "Maxio rejected the customer details.", exception);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Maxio customer write for {TraceId} has an uncertain outcome.", CurrentTraceId());
            return await ReconcileCustomerWriteAsync(link, customerReference, cancellationToken);
        }

        if (response.Customer?.Id is not int customerId)
        {
            return await ReconcileCustomerWriteAsync(link, customerReference, cancellationToken);
        }

        await MarkCustomerCompleteAsync(link, customerId);
        return customerId;
    }

    private async Task<MaxioSubscriptionEnrollment> ClaimEnrollmentAsync(
        string enrollmentKey,
        string userId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var existing = await _db.MaxioSubscriptionEnrollments.SingleOrDefaultAsync(
            operation => operation.EnrollmentKey == enrollmentKey,
            cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var claim = new MaxioSubscriptionEnrollment
        {
            EnrollmentKey = enrollmentKey,
            UserId = userId,
            PlanHandle = planHandle,
            SubscriptionReference = subscriptionReference,
            State = MaxioWriteState.Pending
        };
        _db.MaxioSubscriptionEnrollments.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (IsClaimConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            existing = await _db.MaxioSubscriptionEnrollments.SingleOrDefaultAsync(
                operation => operation.EnrollmentKey == enrollmentKey,
                cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<bool> TryStartCustomerAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        link.State = MaxioWriteState.Creating;
        link.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(link).ReloadAsync(cancellationToken);
            return false;
        }
    }

    private async Task<bool> TryStartEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        enrollment.State = MaxioWriteState.Creating;
        enrollment.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(enrollment).ReloadAsync(cancellationToken);
            return false;
        }
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(string reference, bool reconciliation, CancellationToken cancellationToken)
    {
        var result = await _client.Customers.ReadCustomerByReferenceAsResult(
            new ReadCustomerByReferenceRequest { Reference = reference },
            reconciliation ? ReconciliationOptions() : ReadOptions(),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Customer;
        }

        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        throw new MaxioIntegrationException(502, "Billing service unavailable", "Maxio could not confirm the customer account.");
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, bool reconciliation, CancellationToken cancellationToken)
    {
        var result = await _client.Subscriptions.FindSubscriptionAsResult(
            new FindSubscriptionRequest { Reference = reference },
            reconciliation ? ReconciliationOptions() : ReadOptions(),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Subscription;
        }

        if (result.TryGetError(out var error) && error.TryGetNoContent(out _))
        {
            return null;
        }

        throw new MaxioIntegrationException(502, "Billing service unavailable", "Maxio could not confirm the subscription state.");
    }

    private async Task<int> ReconcileCustomerWriteAsync(
        MaxioCustomerLink link,
        string customerReference,
        CancellationToken cancellationToken)
    {
        Customer? customer = null;
        try
        {
            customer = await ReadCustomerByReferenceAsync(
                customerReference,
                reconciliation: true,
                ReconciliationToken(cancellationToken));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Maxio customer reconciliation failed for {TraceId}.", CurrentTraceId());
        }

        if (customer?.Id is int customerId)
        {
            await MarkCustomerCompleteAsync(link, customerId);
            return customerId;
        }

        await MarkCustomerUnknownAsync(link);
        throw UnknownCustomerOutcome();
    }

    private async Task<SubscriptionConfirmationDto> ReconcileSubscriptionWriteAsync(
        MaxioSubscriptionEnrollment enrollment,
        SubscriptionPlanDto plan,
        CancellationToken cancellationToken)
    {
        Subscription? subscription = null;
        try
        {
            subscription = await FindSubscriptionByReferenceAsync(
                enrollment.SubscriptionReference,
                reconciliation: true,
                ReconciliationToken(cancellationToken));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Maxio subscription reconciliation failed for {TraceId}.", CurrentTraceId());
        }

        if (subscription?.Id is int subscriptionId)
        {
            await MarkEnrollmentCompleteAsync(enrollment, enrollment.CustomerId, subscriptionId);
            return ToConfirmation(subscription, plan);
        }

        await MarkEnrollmentUnknownAsync(enrollment);
        throw UnknownSubscriptionOutcome();
    }

    private async Task MarkCustomerCompleteAsync(MaxioCustomerLink link, int customerId)
    {
        link.CustomerId = customerId;
        link.State = MaxioWriteState.Complete;
        link.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(link).ReloadAsync(CancellationToken.None);
            if (link.State != MaxioWriteState.Complete || link.CustomerId != customerId)
            {
                throw UnknownCustomerOutcome();
            }
        }
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerLink link)
    {
        link.State = MaxioWriteState.Unknown;
        link.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(link).ReloadAsync(CancellationToken.None);
            if (link.State == MaxioWriteState.Complete)
            {
                return;
            }
        }
    }

    private async Task MarkEnrollmentCompleteAsync(MaxioSubscriptionEnrollment enrollment, int? customerId, int subscriptionId)
    {
        enrollment.CustomerId = customerId ?? enrollment.CustomerId;
        enrollment.SubscriptionId = subscriptionId;
        enrollment.State = MaxioWriteState.Complete;
        enrollment.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(enrollment).ReloadAsync(CancellationToken.None);
            if (enrollment.State != MaxioWriteState.Complete || enrollment.SubscriptionId != subscriptionId)
            {
                throw UnknownSubscriptionOutcome();
            }
        }
    }

    private async Task MarkEnrollmentUnknownAsync(MaxioSubscriptionEnrollment enrollment)
    {
        enrollment.State = MaxioWriteState.Unknown;
        enrollment.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(enrollment).ReloadAsync(CancellationToken.None);
            if (enrollment.State == MaxioWriteState.Complete)
            {
                return;
            }
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link)
    {
        _db.MaxioCustomerLinks.Remove(link);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(link).ReloadAsync(CancellationToken.None);
        }
    }

    private async Task ReleaseEnrollmentAsync(MaxioSubscriptionEnrollment enrollment)
    {
        _db.MaxioSubscriptionEnrollments.Remove(enrollment);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(enrollment).ReloadAsync(CancellationToken.None);
        }
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(string userName, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync(userName);
        var customerReference = CustomerReferenceForUserId(user.Id);
        var link = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);

        if (link?.State == MaxioWriteState.Complete && link.CustomerId is int savedCustomerId)
        {
            return await LoadSubscriptionsAsync(savedCustomerId, cancellationToken);
        }

        if (link is not null)
        {
            customerReference = link.CustomerReference;
        }

        var customer = await ReadCustomerByReferenceAsync(customerReference, reconciliation: true, cancellationToken);
        if (customer is null && link is null)
        {
            var legacyCustomerReference = LegacyCustomerReferenceForUserName(user.UserName ?? user.Id);
            if (!string.Equals(customerReference, legacyCustomerReference, StringComparison.Ordinal))
            {
                customer = await ReadCustomerByReferenceAsync(
                    legacyCustomerReference,
                    reconciliation: true,
                    cancellationToken);
                if (customer?.Id is not null)
                {
                    customerReference = legacyCustomerReference;
                }
            }
        }
        if (customer?.Id is not int customerId)
        {
            if (link is not null)
            {
                throw UnknownCustomerOutcome();
            }

            return new MySubscriptionsResponse([]);
        }

        if (link is null)
        {
            link = await ClaimExistingCustomerAsync(user.Id, customerReference, customerId, cancellationToken);
        }
        else
        {
            await MarkCustomerCompleteAsync(link, customerId);
        }

        return await LoadSubscriptionsAsync(customerId, cancellationToken);
    }

    private async Task<MaxioCustomerLink> ClaimExistingCustomerAsync(
        string userId,
        string customerReference,
        int customerId,
        CancellationToken cancellationToken)
    {
        var link = new MaxioCustomerLink
        {
            UserId = userId,
            CustomerReference = customerReference,
            CustomerId = customerId,
            State = MaxioWriteState.Complete
        };
        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return link;
        }
        catch (Exception exception) when (IsClaimConflict(exception))
        {
            _db.Entry(link).State = EntityState.Detached;
            var current = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (current is null)
            {
                throw;
            }

            if (current.State != MaxioWriteState.Complete || current.CustomerId is null)
            {
                throw UnknownCustomerOutcome();
            }

            return current;
        }
    }

    private async Task<MySubscriptionsResponse> LoadSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            ReadOptions(),
            cancellationToken);

        var response = subscriptions
            .Select(item => item.Subscription)
            .Where(item => item?.Id is not null)
            .Select(item => ToConfirmation(item!, fallback: null))
            .ToArray();

        return new MySubscriptionsResponse(response);
    }

    private static SubscriptionConfirmationDto ToConfirmation(Subscription subscription, SubscriptionPlanDto? fallback)
    {
        var product = subscription.Product;
        return new SubscriptionConfirmationDto(
            subscription.Id ?? 0,
            product?.Handle ?? fallback?.Handle ?? "",
            product?.Name ?? fallback?.Name ?? "Subscription",
            subscription.ProductPriceInCents ?? product?.PriceInCents ?? fallback?.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            product?.Interval ?? fallback?.BillingInterval,
            product?.IntervalUnit?.Value ?? fallback?.BillingIntervalUnit,
            subscription.NextAssessmentAt);
    }

    private static string CustomerReferenceForUserId(string userId) => "eshop-user-" + Hash(userId);

    private static string LegacyCustomerReferenceForUserName(string userName) =>
        "eshop-user-" + Hash(userName.Trim().ToUpperInvariant());

    private static string SubscriptionReferenceFor(string userName, Guid idempotencyKey) =>
        "eshop-sub-" + Hash(userName.Trim().ToUpperInvariant() + ":" + idempotencyKey.ToString("N"));

    private static string EnrollmentKeyFor(string userId, Guid idempotencyKey) =>
        Hash(userId + ":" + idempotencyKey.ToString("N"));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsClaimConflict(Exception exception) => exception is DbUpdateException or ArgumentException;

    private static CancellationToken ReconciliationToken(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? CancellationToken.None : cancellationToken;

    private static RequestOptions ReadOptions() => new()
    {
        Timeout = AttemptTimeout,
        MaxRetries = 1
    };

    private static RequestOptions ReconciliationOptions() => new()
    {
        Timeout = AttemptTimeout,
        MaxRetries = 0
    };

    private static RequestOptions WriteOptions() => new()
    {
        Timeout = AttemptTimeout,
        MaxRetries = 0
    };

    private static string CurrentTraceId() => Activity.Current?.TraceId.ToString() ?? "unavailable";

    private static MaxioIntegrationException UnknownCustomerOutcome() =>
        new(503, "Customer setup pending", "Maxio has not confirmed the customer yet. Retry the same subscription request shortly.");

    private static MaxioIntegrationException UnknownSubscriptionOutcome() =>
        new(503, "Subscription confirmation pending", "Maxio has not confirmed this subscription yet. Retry with the same Idempotency-Key.");
}
