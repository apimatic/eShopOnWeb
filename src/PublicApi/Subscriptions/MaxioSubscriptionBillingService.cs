using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionBillingService
{
    private const string Claimed = "Claimed";
    private const string CustomerPending = "CustomerPending";
    private const string WriteAttempted = "WriteAttempted";
    private const string Complete = "Complete";
    private const int ProductsPerPage = 200;
    private const int MaximumProductPages = 50;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingOptions _settings;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly string _siteKey;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingOptions> settings,
        IConfiguration configuration,
        IHostEnvironment hostEnvironment,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _hostEnvironment = hostEnvironment;
        var region = configuration["MAXIO_ENVIRONMENT"]!.Trim().ToUpperInvariant();
        var siteIdentity = _settings.BaseUrl is null
            ? $"{region}\n{_settings.Subdomain}"
            : $"{region}\n{_settings.BaseUrl}";
        _siteKey = StableHash(siteIdentity);
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetSubscriptionPlansAsync(CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        try
        {
            var (plans, isTruncated, _) = await LoadPlansAsync(deadline.Token);
            return new SubscriptionPlansResponse { Plans = plans, IsTruncated = isTruncated };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogDeadline("ListProductsForProductFamily", null);
            throw DeadlineFailure();
        }
    }

    public async Task<SubscriptionOperationResponse> SubscribeAsync(
        ClaimsPrincipal principal,
        SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(principal);
        var firstName = request.FirstName?.Trim();
        var lastName = request.LastName?.Trim();
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName) ||
            string.IsNullOrWhiteSpace(user.Email) || !new EmailAddressAttribute().IsValid(user.Email))
        {
            throw InputFailure("A valid email address and first and last name are required to subscribe.");
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw InputFailure("Choose a subscription plan.");
        }

        using var deadline = CreateDeadline(cancellationToken);
        try
        {
            var (plans, _, paymentCollectionMethod) = await LoadPlansAsync(deadline.Token);
            var plan = plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, request.PlanHandle.Trim(), StringComparison.Ordinal));
            if (plan is null)
            {
                throw InputFailure("The selected subscription plan is not available.");
            }

            var reference = CreateSubscriptionReference(_siteKey, user.Id, plan.Handle);
            var claimKey = StableHash(_siteKey, user.Id, plan.Handle);
            var (claim, ownsClaim) = await AcquireSubscriptionClaimAsync(
                claimKey, user.Id, plan.Handle, reference, deadline.Token);

            if (!ownsClaim)
            {
                var existing = await ReconcileSubscriptionAsync(reference, user.Id, plan, deadline.Token);
                if (existing is not null)
                {
                    await CompleteSubscriptionClaimAsync(claim, existing, deadline.Token);
                    return Confirmed(existing, plan, reference);
                }

                return Pending(plan);
            }

            try
            {
                var existing = await ReadSubscriptionByReferenceAsync(reference, user.Id, plan, deadline.Token);
                if (existing is not null)
                {
                    await CompleteSubscriptionClaimAsync(claim, existing, deadline.Token);
                    return Confirmed(existing, plan, reference);
                }
            }
            catch (MaxioBillingException)
            {
                await SetSubscriptionClaimStatusAsync(claim, CustomerPending, deadline.Token);
                throw;
            }

            CustomerProvisioning customer;
            try
            {
                customer = await EnsureCustomerAsync(user, firstName, lastName, deadline.Token);
            }
            catch (MaxioBillingException ex)
            {
                if (IsKnownRejectedWrite(ex))
                {
                    await DeleteSubscriptionClaimAsync(claim, deadline.Token);
                }
                else
                {
                    await SetSubscriptionClaimStatusAsync(claim, CustomerPending, deadline.Token);
                }

                throw;
            }

            if (customer.IsPending || customer.CustomerId is null)
            {
                await SetSubscriptionClaimStatusAsync(claim, CustomerPending, deadline.Token);
                return Pending(plan);
            }

            // Persist the write-intent state before the POST. A duplicate request can only reconcile this row.
            await SetSubscriptionClaimStatusAsync(claim, WriteAttempted, deadline.Token, customer.CustomerId);
            Subscription? created;
            try
            {
                var body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.CustomerId,
                        Reference = reference,
                        PaymentCollectionMethod = paymentCollectionMethod
                    }
                };

                var response = await InvokeMaxioAsync(
                    "CreateSubscription",
                    user.Id,
                    ct => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = body },
                        requestOptions: new RequestOptions { MaxRetries = 0 },
                        cancellationToken: ct),
                    deadline.Token,
                    preserveCallerErrors: true);

                created = response?.Subscription;
                if (!IsConfirmedSubscription(created, plan, reference))
                {
                    _logger.LogWarning(
                        "Maxio CreateSubscription returned an incomplete confirmation for user {UserId}; trace {TraceId}.",
                        user.Id,
                        CurrentTraceId());
                    created = await ReconcileSubscriptionAsync(reference, user.Id, plan, deadline.Token);
                    if (created is null)
                    {
                        return Pending(plan);
                    }
                }
            }
            catch (MaxioBillingException ex) when (IsKnownRejectedWrite(ex))
            {
                await DeleteSubscriptionClaimAsync(claim, deadline.Token);
                throw;
            }
            catch (MaxioBillingException)
            {
                created = await ReconcileSubscriptionAsync(reference, user.Id, plan, deadline.Token);
                if (created is null)
                {
                    return Pending(plan);
                }
            }

            if (created is null)
            {
                return Pending(plan);
            }

            await CompleteSubscriptionClaimAsync(claim, created, deadline.Token, customer.CustomerId);
            return Confirmed(created, plan, reference);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogDeadline("CreateSubscription", user.Id);
            throw DeadlineFailure();
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(principal);
        using var deadline = CreateDeadline(cancellationToken);
        try
        {
            var (availablePlans, _, _) = await LoadPlansAsync(deadline.Token);
            var customerId = await ResolveCustomerIdAsync(user, deadline.Token);
            var subscriptions = new List<SubscriptionSummaryDto>();
            var seenReferences = new HashSet<string>(StringComparer.Ordinal);
            var seenIds = new HashSet<int>();

            if (customerId is not null)
            {
                var response = await InvokeMaxioAsync(
                    "ListCustomerSubscriptions",
                    user.Id,
                    ct => _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                        requestOptions: new RequestOptions { MaxRetries = 2 },
                        cancellationToken: ct),
                    deadline.Token);

                foreach (var item in response ?? Array.Empty<SubscriptionResponse>())
                {
                    var subscription = item?.Subscription;
                    var plan = availablePlans.FirstOrDefault(value =>
                        string.Equals(value.Handle, subscription?.Product?.Handle, StringComparison.Ordinal));
                    var summary = MapSubscription(subscription, expectedReference: null, fallbackPlan: plan);
                    if (summary is null)
                    {
                        throw MalformedSuccess("ListCustomerSubscriptions", user.Id);
                    }

                    subscriptions.Add(summary);
                    if (!string.IsNullOrWhiteSpace(subscription!.Reference))
                    {
                        seenReferences.Add(subscription.Reference);
                    }

                    if (subscription.Id is int id)
                    {
                        seenIds.Add(id);
                    }
                }
            }

            var pendingClaims = await _db.MaxioSubscriptionClaims
                .Where(claim => claim.SiteKey == _siteKey && claim.UserId == user.Id && claim.Status != Complete)
                .ToListAsync(deadline.Token);
            if (pendingClaims.Count > 0)
            {
                foreach (var claim in pendingClaims)
                {
                    if (seenReferences.Contains(claim.MaxioReference) ||
                        (claim.MaxioSubscriptionId is int id && seenIds.Contains(id)))
                    {
                        continue;
                    }

                    var plan = availablePlans.FirstOrDefault(value =>
                        string.Equals(value.Handle, claim.PlanHandle, StringComparison.Ordinal));
                    subscriptions.Add(new SubscriptionSummaryDto(
                        null,
                        claim.PlanHandle,
                        plan?.Name,
                        null,
                        null,
                        "pending",
                        null,
                        plan?.Interval,
                        plan?.IntervalUnit));
                }
            }

            return new MySubscriptionsResponse { Subscriptions = subscriptions };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogDeadline("ListCustomerSubscriptions", user.Id);
            throw DeadlineFailure();
        }
    }

    private async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated, CollectionMethod PaymentCollectionMethod)> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var siteResponse = await InvokeMaxioAsync(
            "ReadSite",
            userId: null,
            ct => _client.Sites.ReadSite(
                requestOptions: new RequestOptions { MaxRetries = 2 },
                cancellationToken: ct),
            cancellationToken);

        var site = siteResponse?.Site;
        if (site is null || string.IsNullOrWhiteSpace(site.Currency))
        {
            throw MalformedSuccess("ReadSite", null);
        }

        if ((_hostEnvironment.IsDevelopment() || _hostEnvironment.IsEnvironment("Testing")) && site.Test != true)
        {
            _logger.LogError("Maxio ReadSite resolved a non-test site while the host is in {EnvironmentName}.", _hostEnvironment.EnvironmentName);
            throw new MaxioBillingException(
                503,
                "The configured billing site is not a sandbox site.",
                MaxioBillingFailureKind.Configuration);
        }

        var paymentCollectionMethod = site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;

        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; page <= MaximumProductPages; page++)
        {
            var response = await InvokeMaxioAsync(
                "ListProductsForProductFamily",
                userId: null,
                ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    requestOptions: new RequestOptions { MaxRetries = 2 },
                    cancellationToken: ct),
                cancellationToken);

            var items = response ?? Array.Empty<ProductResponse>();
            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || product.RequireCreditCard != false ||
                    string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name,
                    product.PriceInCents.Value / 100m,
                    site.Currency,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < ProductsPerPage)
            {
                return (plans, false, paymentCollectionMethod);
            }
        }

        return (plans, true, paymentCollectionMethod);
    }

    private async Task<CustomerProvisioning> EnsureCustomerAsync(
        ApplicationUser user,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var claimKey = StableHash(_siteKey, user.Id);
        var (mapping, ownsClaim) = await AcquireCustomerClaimAsync(claimKey, user.Id, cancellationToken);
        if (!ownsClaim && mapping.Status == Complete && mapping.MaxioCustomerId is int existingId)
        {
            return new CustomerProvisioning(existingId, IsPending: false);
        }

        if (!ownsClaim)
        {
            var existingCustomer = await TryReadCustomerByReferenceAsync(user.Id, user.Id, cancellationToken);
            if (existingCustomer?.Id is int id)
            {
                await CompleteCustomerClaimAsync(mapping, id, cancellationToken);
                return new CustomerProvisioning(id, IsPending: false);
            }

            return new CustomerProvisioning(null, IsPending: true);
        }

        MaxioAdvancedBilling.Models.Customer? customer;
        try
        {
            customer = await TryReadCustomerByReferenceAsync(user.Id, user.Id, cancellationToken);
        }
        catch (MaxioBillingException)
        {
            await DeleteCustomerClaimAsync(mapping, cancellationToken);
            throw;
        }

        if (customer?.Id is int knownCustomerId)
        {
            await CompleteCustomerClaimAsync(mapping, knownCustomerId, cancellationToken);
            return new CustomerProvisioning(knownCustomerId, IsPending: false);
        }

        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email!,
                Reference = user.Id
            }
        };
        var validationResults = new List<ValidationResult>();
        if (!Validator.TryValidateObject(body.Customer, new ValidationContext(body.Customer), validationResults, validateAllProperties: true))
        {
            await DeleteCustomerClaimAsync(mapping, cancellationToken);
            throw InputFailure("The billing profile details are not valid.");
        }

        // Persist the write-intent state before the POST; an interrupted write can only be reconciled.
        await SetCustomerClaimStatusAsync(mapping, WriteAttempted, customerId: null, cancellationToken: cancellationToken);
        try
        {
            var response = await InvokeMaxioAsync(
                "CreateCustomer",
                user.Id,
                ct => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest { Body = body },
                    requestOptions: new RequestOptions { MaxRetries = 0 },
                    cancellationToken: ct),
                cancellationToken,
                preserveCallerErrors: true);

            var created = response?.Customer;
            if (created?.Id is int createdId && string.Equals(created.Reference, user.Id, StringComparison.Ordinal))
            {
                await CompleteCustomerClaimAsync(mapping, createdId, cancellationToken);
                return new CustomerProvisioning(createdId, IsPending: false);
            }

            _logger.LogWarning(
                "Maxio CreateCustomer returned an incomplete confirmation for user {UserId}; trace {TraceId}.",
                user.Id,
                CurrentTraceId());
        }
        catch (MaxioBillingException ex) when (IsKnownRejectedWrite(ex))
        {
            await DeleteCustomerClaimAsync(mapping, cancellationToken);
            throw;
        }
        catch (MaxioBillingException)
        {
            // A POST may have reached Maxio. The durable reference lets later requests reconcile it safely.
        }

        var reconciled = await ReconcileCustomerAsync(user.Id, user.Id, cancellationToken);
        if (reconciled?.Id is int reconciledId)
        {
            await CompleteCustomerClaimAsync(mapping, reconciledId, cancellationToken);
            return new CustomerProvisioning(reconciledId, IsPending: false);
        }

        return new CustomerProvisioning(null, IsPending: true);
    }

    private async Task<int?> ResolveCustomerIdAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var key = StableHash(_siteKey, user.Id);
        var mapping = await _db.MaxioCustomerMappings.FirstOrDefaultAsync(
            candidate => candidate.ClaimKey == key,
            cancellationToken);
        if (mapping?.Status == Complete && mapping.MaxioCustomerId is int customerId)
        {
            return customerId;
        }

        var customer = await TryReadCustomerByReferenceAsync(user.Id, user.Id, cancellationToken);
        if (customer?.Id is int id)
        {
            if (mapping is not null)
            {
                await CompleteCustomerClaimAsync(mapping, id, cancellationToken);
            }

            return id;
        }

        return null;
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> TryReadCustomerByReferenceAsync(
        string reference,
        string? userId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await InvokeMaxioAsync(
                "ReadCustomerByReference",
                userId,
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    requestOptions: new RequestOptions { MaxRetries = 2 },
                    cancellationToken: ct),
                cancellationToken);

            if (response?.Customer is null || response.Customer.Id is null)
            {
                throw MalformedSuccess("ReadCustomerByReference", userId);
            }

            return response.Customer;
        }
        catch (MaxioBillingException ex) when (IsProviderNotFound(ex))
        {
            return null;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> ReconcileCustomerAsync(
        string reference,
        string? userId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TryReadCustomerByReferenceAsync(reference, userId, cancellationToken);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "Maxio customer reconciliation remains pending for user {UserId}; failure kind {FailureKind}; trace {TraceId}.",
                userId,
                ex.Kind,
                CurrentTraceId());
            return null;
        }
    }

    private async Task<Subscription?> ReadSubscriptionByReferenceAsync(
        string reference,
        string? userId,
        SubscriptionPlanDto? fallbackPlan,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await InvokeMaxioAsync(
                "FindSubscription",
                userId,
                ct => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    requestOptions: new RequestOptions { MaxRetries = 2 },
                    cancellationToken: ct),
                cancellationToken);

            var subscription = response?.Subscription;
            if (!IsConfirmedSubscription(subscription, expectedPlan: fallbackPlan, expectedReference: reference))
            {
                throw MalformedSuccess("FindSubscription", userId);
            }

            return subscription;
        }
        catch (MaxioBillingException ex) when (IsProviderNotFound(ex))
        {
            return null;
        }
    }

    private async Task<Subscription?> ReconcileSubscriptionAsync(
        string reference,
        string? userId,
        SubscriptionPlanDto? fallbackPlan,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadSubscriptionByReferenceAsync(reference, userId, fallbackPlan, cancellationToken);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "Maxio subscription reconciliation remains pending for user {UserId}; failure kind {FailureKind}; trace {TraceId}.",
                userId,
                ex.Kind,
                CurrentTraceId());
            return null;
        }
    }

    private async Task<(MaxioCustomerMapping Claim, bool OwnsClaim)> AcquireCustomerClaimAsync(
        string claimKey,
        string userId,
        CancellationToken cancellationToken)
    {
        var existing = await _db.MaxioCustomerMappings.FirstOrDefaultAsync(
            mapping => mapping.ClaimKey == claimKey,
            cancellationToken);
        if (existing is null)
        {
            var claim = new MaxioCustomerMapping
            {
                ClaimKey = claimKey,
                SiteKey = _siteKey,
                UserId = userId,
                Status = Claimed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerMappings.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (claim, true);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                existing = await _db.MaxioCustomerMappings.FirstOrDefaultAsync(
                    mapping => mapping.ClaimKey == claimKey,
                    cancellationToken);
                if (existing is null)
                {
                    throw;
                }
            }
        }

        if (existing.Status == Claimed && existing.CreatedAtUtc < DateTimeOffset.UtcNow - ClaimLease)
        {
            existing.CreatedAtUtc = DateTimeOffset.UtcNow;
            existing.UpdatedAtUtc = existing.CreatedAtUtc;
            existing.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (existing, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached;
                existing = await _db.MaxioCustomerMappings.FirstAsync(
                    mapping => mapping.ClaimKey == claimKey,
                    cancellationToken);
            }
        }

        return (existing, false);
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool OwnsClaim)> AcquireSubscriptionClaimAsync(
        string claimKey,
        string userId,
        string planHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
            claim => claim.ClaimKey == claimKey,
            cancellationToken);
        if (existing is null)
        {
            var claim = new MaxioSubscriptionClaim
            {
                ClaimKey = claimKey,
                SiteKey = _siteKey,
                UserId = userId,
                PlanHandle = planHandle,
                MaxioReference = reference,
                Status = Claimed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.MaxioSubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (claim, true);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                existing = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
                    candidate => candidate.ClaimKey == claimKey,
                    cancellationToken);
                if (existing is null)
                {
                    throw;
                }
            }
        }

        var canResume = existing.Status == CustomerPending ||
            (existing.Status == Claimed && existing.CreatedAtUtc < DateTimeOffset.UtcNow - ClaimLease);
        if (canResume)
        {
            existing.Status = Claimed;
            existing.CreatedAtUtc = DateTimeOffset.UtcNow;
            existing.UpdatedAtUtc = existing.CreatedAtUtc;
            existing.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (existing, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached;
                existing = await _db.MaxioSubscriptionClaims.FirstAsync(
                    candidate => candidate.ClaimKey == claimKey,
                    cancellationToken);
            }
        }

        return (existing, false);
    }

    private async Task SetCustomerClaimStatusAsync(
        MaxioCustomerMapping mapping,
        string status,
        int? customerId,
        CancellationToken cancellationToken)
    {
        mapping.Status = status;
        mapping.MaxioCustomerId = customerId ?? mapping.MaxioCustomerId;
        mapping.UpdatedAtUtc = DateTimeOffset.UtcNow;
        mapping.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteCustomerClaimAsync(MaxioCustomerMapping mapping, int customerId, CancellationToken cancellationToken)
    {
        mapping.MaxioCustomerId = customerId;
        mapping.Status = Complete;
        mapping.UpdatedAtUtc = DateTimeOffset.UtcNow;
        mapping.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteCustomerClaimAsync(MaxioCustomerMapping mapping, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerMappings.Remove(mapping);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task SetSubscriptionClaimStatusAsync(
        MaxioSubscriptionClaim claim,
        string status,
        CancellationToken cancellationToken,
        int? customerId = null)
    {
        claim.Status = status;
        if (customerId is not null)
        {
            claim.MaxioCustomerId = customerId;
        }

        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        claim.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        Subscription? subscription,
        CancellationToken cancellationToken,
        int? customerId = null)
    {
        if (subscription?.Id is not int subscriptionId)
        {
            throw MalformedSuccess("CreateSubscription", claim.UserId);
        }

        claim.MaxioSubscriptionId = subscriptionId;
        claim.MaxioCustomerId = customerId ?? subscription.Customer?.Id ?? claim.MaxioCustomerId;
        claim.Status = Complete;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        claim.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<T> InvokeMaxioAsync<T>(
        string operation,
        string? userId,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken,
        bool preserveCallerErrors = false)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            var providerStatus = (int)ex.StatusCode;
            _logger.LogError(
                "Maxio {Operation} returned an unreadable response with status {ProviderStatusCode} for user {UserId}; trace {TraceId}.",
                operation, providerStatus, userId, CurrentTraceId());
            var callerStatus = IsCallerStatus(providerStatus, preserveCallerErrors);
            throw new MaxioBillingException(
                callerStatus ? providerStatus : StatusCodeForProviderFailure(providerStatus),
                callerStatus
                    ? "The billing provider could not process the supplied details."
                    : "The billing provider returned a response that could not be processed.",
                MaxioBillingFailureKind.UnreadableResponse,
                providerStatus);
        }
        catch (SdkTimeoutException)
        {
            _logger.LogError("Maxio {Operation} timed out for user {UserId}; trace {TraceId}.", operation, userId, CurrentTraceId());
            throw new MaxioBillingException(504, "The billing provider did not respond in time.", MaxioBillingFailureKind.Connection);
        }
        catch (SdkConnectionException)
        {
            _logger.LogError("Maxio {Operation} could not connect for user {UserId}; trace {TraceId}.", operation, userId, CurrentTraceId());
            throw new MaxioBillingException(502, "The billing provider is unavailable.", MaxioBillingFailureKind.Connection);
        }
        catch (AuthSchemeException)
        {
            _logger.LogError("Maxio {Operation} could not authenticate; trace {TraceId}.", operation, CurrentTraceId());
            throw new MaxioBillingException(502, "The billing provider is unavailable.", MaxioBillingFailureKind.Authentication);
        }
        catch (ApiException ex)
        {
            var providerStatus = (int)ex.StatusCode;
            var callerStatus = IsCallerStatus(providerStatus, preserveCallerErrors);
            var status = callerStatus ? providerStatus : StatusCodeForProviderFailure(providerStatus);
            _logger.LogWarning(
                "Maxio {Operation} returned status {ProviderStatusCode} for user {UserId}; trace {TraceId}.",
                operation, providerStatus, userId, CurrentTraceId());
            throw new MaxioBillingException(
                status,
                callerStatus
                    ? "The billing provider rejected the supplied details."
                    : providerStatus == 429
                        ? "The billing provider is temporarily throttling requests."
                        : "The billing provider is unavailable.",
                MaxioBillingFailureKind.ApiResponse,
                providerStatus);
        }
    }

    private async Task<ApplicationUser> GetAuthenticatedUserAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "An authenticated eShop user is required.", MaxioBillingFailureKind.ApiResponse, 401);
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new MaxioBillingException(401, "The authenticated eShop user could not be found.", MaxioBillingFailureKind.ApiResponse, 401);
        }

        return user;
    }

    private static SubscriptionOperationResponse Confirmed(Subscription subscription, SubscriptionPlanDto plan, string reference)
    {
        var summary = MapSubscription(subscription, reference, plan);
        if (summary is null)
        {
            throw MalformedSuccess("CreateSubscription", null);
        }

        return new SubscriptionOperationResponse { IsPending = false, Subscription = summary };
    }

    private static SubscriptionOperationResponse Pending(SubscriptionPlanDto plan) => new()
    {
        IsPending = true,
        Subscription = new SubscriptionSummaryDto(
            null, plan.Handle, plan.Name, null, null, "pending", null, plan.Interval, plan.IntervalUnit)
    };

    private static SubscriptionSummaryDto? MapSubscription(
        Subscription? subscription,
        string? expectedReference,
        SubscriptionPlanDto? fallbackPlan)
    {
        if (subscription?.Id is null || subscription.State is null)
        {
            return null;
        }

        if (expectedReference is not null && !string.Equals(subscription.Reference, expectedReference, StringComparison.Ordinal))
        {
            return null;
        }

        var product = subscription.Product;
        var handle = product?.Handle ?? fallbackPlan?.Handle;
        var name = product?.Name ?? fallbackPlan?.Name;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents;
        var currency = subscription.Currency ?? fallbackPlan?.Currency;
        if (string.IsNullOrWhiteSpace(handle) || string.IsNullOrWhiteSpace(name) ||
            priceInCents is null || string.IsNullOrWhiteSpace(currency))
        {
            return null;
        }

        return new SubscriptionSummaryDto(
            subscription.Id,
            handle,
            name,
            priceInCents.Value / 100m,
            currency,
            subscription.State.Value,
            subscription.NextAssessmentAt,
            product?.Interval ?? fallbackPlan?.Interval,
            product?.IntervalUnit?.Value ?? fallbackPlan?.IntervalUnit);
    }

    private static bool IsConfirmedSubscription(Subscription? subscription, SubscriptionPlanDto? expectedPlan, string expectedReference) =>
        MapSubscription(subscription, expectedReference, expectedPlan) is not null;

    private static bool IsProviderNotFound(MaxioBillingException exception) =>
        exception.Kind == MaxioBillingFailureKind.ApiResponse && exception.ProviderStatusCode == 404;

    private static bool IsKnownRejectedWrite(MaxioBillingException exception)
    {
        if (exception.Kind == MaxioBillingFailureKind.Authentication)
        {
            return true;
        }

        var status = exception.ProviderStatusCode;
        return (exception.Kind == MaxioBillingFailureKind.ApiResponse || exception.Kind == MaxioBillingFailureKind.UnreadableResponse) &&
            status is >= 400 and < 500 && status is not (408 or 425 or 429);
    }

    private static bool IsCallerStatus(int status, bool preserveCallerErrors) =>
        preserveCallerErrors && status is >= 400 and < 500 && status is not 401 and not 403 and not 429;

    private static int StatusCodeForProviderFailure(int providerStatus) => providerStatus == 429 ? 503 : 502;

    private static MaxioBillingException InputFailure(string message) =>
        new(400, message, MaxioBillingFailureKind.ApiResponse, 400);

    private static MaxioBillingException MalformedSuccess(string operation, string? userId) =>
        new(502, $"The billing provider returned an incomplete {operation} response.", MaxioBillingFailureKind.UnreadableResponse, 200);

    private static MaxioBillingException DeadlineFailure() =>
        new(504, "The billing operation exceeded its time limit. Its final status is being reconciled.", MaxioBillingFailureKind.Deadline);

    private static CancellationTokenSource CreateDeadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestBudget);
        return deadline;
    }

    private void LogDeadline(string operation, string? userId) =>
        _logger.LogError("Maxio {Operation} exceeded the request budget for user {UserId}; trace {TraceId}.", operation, userId, CurrentTraceId());

    private static string? CurrentTraceId() => Activity.Current?.TraceId.ToString();

    private static string StableHash(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));

    private static string CreateSubscriptionReference(string siteKey, string userId, string planHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{siteKey}\n{userId}\n{planHandle}"));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes).ToString("D");
    }

    private sealed record CustomerProvisioning(int? CustomerId, bool IsPending);
}
