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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record CallerIdentity(string UserId, string Username, string Email)
{
    public string FirstName
    {
        get
        {
            var parts = GetNameParts();
            return parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        }
    }

    public string LastName
    {
        get
        {
            var parts = GetNameParts();
            return parts.Length > 1 ? Capitalize(parts[1]) : "Customer";
        }
    }

    private string[] GetNameParts()
    {
        var localPart = Email.Split('@')[0];
        return localPart
            .Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part.Length > 0)
            .ToArray();
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    public static CallerIdentity Create(string username, string? email)
    {
        var trimmedUsername = username.Trim();
        var normalizedUserId = trimmedUsername.ToLowerInvariant();
        var effectiveEmail = !string.IsNullOrWhiteSpace(email)
            ? email!.Trim()
            : trimmedUsername.Contains('@')
                ? trimmedUsername
                : $"{trimmedUsername}@example.com";

        return new CallerIdentity(normalizedUserId, trimmedUsername, effectiveEmail);
    }
}

public sealed record SubscriptionPlanCatalog(
    string ProductFamilyHandle,
    string? ProductFamilyName,
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool Truncated,
    int LastPage,
    SubscriptionPlanDto? DefaultPlan);

public sealed record SubscribeOutcome(
    bool Created,
    SubscriptionCustomerDto Customer,
    SubscriptionDto Subscription);

public sealed record MySubscriptionsOutcome(
    SubscriptionCustomerDto? Customer,
    IReadOnlyList<SubscriptionDto> Subscriptions);

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeOutcome> SubscribeAsync(CallerIdentity caller, string? planHandle, CancellationToken cancellationToken);
    Task<MySubscriptionsOutcome> GetMySubscriptionsAsync(CallerIdentity caller, CancellationToken cancellationToken);
}

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private const int MaxProductPages = 10;
    private const int ProductsPerPage = 200;
    private const int PendingPollAttempts = 8;
    private static readonly TimeSpan PendingPollDelay = TimeSpan.FromMilliseconds(150);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ISubscriptionClaimStore _claims;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ISubscriptionClaimStore claims,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _claims = claims;
        _logger = logger;
    }

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteBoundedAsync(GetPlansInternalAsync, cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio plan listing failed for product family handle {ProductFamilyHandle}.", _settings.ProductFamilyHandle);
            throw MaxioFailureMapper.Map(ex);
        }
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        CallerIdentity caller,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteBoundedAsync(token => SubscribeInternalAsync(caller, planHandle, token), cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription flow failed for plan {PlanHandle}.", planHandle);
            throw MaxioFailureMapper.Map(ex);
        }
    }

    public async Task<MySubscriptionsOutcome> GetMySubscriptionsAsync(
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteBoundedAsync(token => GetMySubscriptionsInternalAsync(caller, token), cancellationToken);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription listing failed for customer reference {CustomerReference}.", BuildCustomerReference(caller.UserId));
            throw MaxioFailureMapper.Map(ex);
        }
    }

    private async Task<T> ExecuteBoundedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TotalBudget);
        try
        {
            return await action(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.Timeout,
                "The billing provider did not respond in time.");
        }
    }

    private async Task<SubscriptionPlanCatalog> GetPlansInternalAsync(CancellationToken cancellationToken)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var (products, truncated, lastPage) = await ListProductsAsync(family, cancellationToken);

        var plans = products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .ToList();

        var defaultPlan = SelectDefaultPlan(plans);
        foreach (var plan in plans)
        {
            plan.IsDefault = ReferenceEquals(plan, defaultPlan);
        }

        _logger.LogInformation(
            "Loaded {PlanCount} subscription plans for product family {ProductFamilyHandle} (truncated: {Truncated}).",
            plans.Count,
            _settings.ProductFamilyHandle,
            truncated);

        return new SubscriptionPlanCatalog(
            _settings.ProductFamilyHandle,
            family.Name,
            plans,
            truncated,
            lastPage,
            defaultPlan);
    }

    private async Task<SubscribeOutcome> SubscribeInternalAsync(
        CallerIdentity caller,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        var catalog = await GetPlansInternalAsync(cancellationToken);
        var requestedHandle = string.IsNullOrWhiteSpace(planHandle)
            ? catalog.DefaultPlan?.Handle
            : planHandle!.Trim();

        if (string.IsNullOrWhiteSpace(requestedHandle))
        {
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.Validation,
                "No subscription plan is available to subscribe to.");
        }

        var plan = catalog.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.Validation,
                $"Subscription plan '{requestedHandle}' is not offered for this site.");
        }

        var customer = await EnsureCustomerAsync(caller, cancellationToken);
        var reference = BuildSubscriptionReference(caller.UserId, plan.Handle);
        var claimResult = await _claims.TryClaimSubscriptionAsync(caller.UserId, plan.Handle, reference, cancellationToken);

        if (claimResult.Outcome == ClaimAcquisition.Existing)
        {
            return await ResolveExistingSubscriptionClaimAsync(caller, customer, plan, claimResult.Claim, reference, cancellationToken);
        }

        return await CreateSubscriptionWithClaimAsync(caller, customer, plan, reference, cancellationToken);
    }

    private async Task<SubscribeOutcome> ResolveExistingSubscriptionClaimAsync(
        CallerIdentity caller,
        CustomerInfo customer,
        SubscriptionPlanDto plan,
        ApplicationCore.Entities.SubscriptionBilling.SubscriptionClaim claim,
        string reference,
        CancellationToken cancellationToken)
    {
        if (claim.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Completed &&
            claim.MaxioSubscriptionId.HasValue)
        {
            var existing = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                existing = await SettleSubscriptionAsync(existing, reference, cancellationToken);
                _logger.LogInformation(
                    "Returning existing subscription {SubscriptionId} for reference {SubscriptionReference}.",
                    existing.Id,
                    reference);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(existing, plan));
            }

            throw new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "The existing subscription could not be confirmed with the billing provider.");
        }

        if (claim.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Unknown)
        {
            var reconciled = await TryFindSubscriptionSafeAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, reconciled.Id ?? claim.MaxioSubscriptionId ?? 0);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(reconciled, plan));
            }

            throw new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "A previous subscription attempt has an unknown outcome. Please try again later.");
        }

        for (var attempt = 0; attempt < PendingPollAttempts; attempt++)
        {
            var reconciled = await TryFindSubscriptionSafeAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, reconciled.Id ?? 0);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(reconciled, plan));
            }

            var latest = await _claims.GetSubscriptionClaimAsync(caller.UserId, plan.Handle, CancellationToken.None);
            if (latest is null)
            {
                var retry = await _claims.TryClaimSubscriptionAsync(caller.UserId, plan.Handle, reference, cancellationToken);
                if (retry.Outcome == ClaimAcquisition.Acquired)
                {
                    return await CreateSubscriptionWithClaimAsync(caller, customer, plan, reference, cancellationToken);
                }

                claim = retry.Claim;
            }
            else if (latest.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Completed &&
                     latest.MaxioSubscriptionId.HasValue)
            {
                var confirmed = await TryFindSubscriptionAsync(reference, cancellationToken);
                if (confirmed is not null)
                {
                    confirmed = await SettleSubscriptionAsync(confirmed, reference, cancellationToken);
                    return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(confirmed, plan));
                }

                break;
            }
            else if (latest.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Unknown)
            {
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "A previous subscription attempt has an unknown outcome. Please try again later.");
            }

            await Task.Delay(PendingPollDelay, cancellationToken);
        }

        throw new SubscriptionBillingException(
            SubscriptionFailureKind.Conflict,
            "A subscription for this plan is already being created. Please try again shortly.");
    }

    private async Task<SubscribeOutcome> CreateSubscriptionWithClaimAsync(
        CallerIdentity caller,
        CustomerInfo customer,
        SubscriptionPlanDto plan,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                existing = await SettleSubscriptionAsync(existing, reference, cancellationToken);
                await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, existing.Id ?? 0);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(existing, plan));
            }

            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var subscription = response.Subscription;
            if (subscription is null || subscription.Id is null)
            {
                await MarkSubscriptionClaimUnknownSafeAsync(caller.UserId, plan.Handle);
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "The billing provider returned an incomplete subscription response.");
            }

            subscription = await SettleSubscriptionAsync(subscription, reference, cancellationToken);
            if (subscription.Id is not int subscriptionId)
            {
                await MarkSubscriptionClaimUnknownSafeAsync(caller.UserId, plan.Handle);
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "The billing provider returned an incomplete subscription response.");
            }

            await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, subscriptionId);
            _logger.LogInformation(
                "Created subscription {SubscriptionId} for plan {PlanHandle} with state {SubscriptionState}.",
                subscriptionId,
                plan.Handle,
                subscription.State);

            return new SubscribeOutcome(true, MapCustomer(customer.Id, customer.Reference), MapSubscription(subscription, plan));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var reconciled = await TryFindSubscriptionSafeAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, reconciled.Id ?? 0);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(reconciled, plan));
            }

            await ReleaseSubscriptionClaimSafeAsync(caller.UserId, plan.Handle);
            _logger.LogWarning(
                "Maxio rejected subscription creation with HTTP {StatusCode} for reference {SubscriptionReference}.",
                (int)ex.StatusCode,
                reference);
            throw MaxioFailureMapper.FromProviderStatus(
                ex.StatusCode,
                null,
                MaxioFailureMapper.ExtractSubscriptionErrors(ex.Error),
                ex);
        }
        catch (ApiException<RawError> ex)
        {
            await ReleaseSubscriptionClaimSafeAsync(caller.UserId, plan.Handle);
            _logger.LogWarning(
                "Maxio subscription creation failed with HTTP {StatusCode} for reference {SubscriptionReference}.",
                (int)ex.StatusCode,
                reference);
            throw MaxioFailureMapper.FromProviderStatus(ex.StatusCode, null, null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
            {
                var reconciled = await TryFindSubscriptionSafeAsync(reference, cancellationToken);
                if (reconciled is not null)
                {
                    await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, reconciled.Id ?? 0);
                    return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(reconciled, plan));
                }

                await MarkSubscriptionClaimUnknownSafeAsync(caller.UserId, plan.Handle);
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "The subscription request outcome is unknown because the provider response could not be read.",
                    ex.StatusCode,
                    innerException: ex);
            }

            await ReleaseSubscriptionClaimSafeAsync(caller.UserId, plan.Handle);
            throw MaxioFailureMapper.FromDeserialization(ex);
        }
        catch (SdkConnectionException ex)
        {
            var reconciled = await TryFindSubscriptionSafeAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                await CompleteSubscriptionClaimSafeAsync(caller.UserId, plan.Handle, reconciled.Id ?? 0);
                return new SubscribeOutcome(false, MapCustomer(customer.Id, customer.Reference), MapSubscription(reconciled, plan));
            }

            await MarkSubscriptionClaimUnknownSafeAsync(caller.UserId, plan.Handle);
            _logger.LogWarning(
                ex,
                "Subscription creation outcome is unknown for reference {SubscriptionReference}.",
                reference);
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "The subscription request outcome is unknown. Please try again later.",
                innerException: ex);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownSafeAsync(caller.UserId, plan.Handle);
            throw;
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimSafeAsync(caller.UserId, plan.Handle);
            throw MaxioFailureMapper.Map(ex);
        }
        catch (SdkException ex)
        {
            await ReleaseSubscriptionClaimSafeAsync(caller.UserId, plan.Handle);
            throw MaxioFailureMapper.Map(ex);
        }
    }

    private async Task<CustomerInfo> EnsureCustomerAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(caller.UserId);
        var claimResult = await _claims.TryClaimCustomerAsync(caller.UserId, reference, cancellationToken);

        if (claimResult.Outcome == ClaimAcquisition.Existing)
        {
            return await ResolveExistingCustomerClaimAsync(caller, claimResult.Claim, reference, cancellationToken);
        }

        return await CreateCustomerWithClaimAsync(caller, reference, cancellationToken);
    }

    private async Task<CustomerInfo> ResolveExistingCustomerClaimAsync(
        CallerIdentity caller,
        ApplicationCore.Entities.SubscriptionBilling.CustomerClaim claim,
        string reference,
        CancellationToken cancellationToken)
    {
        if (claim.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Completed &&
            claim.MaxioCustomerId.HasValue)
        {
            return new CustomerInfo(claim.MaxioCustomerId.Value, claim.Reference);
        }

        if (claim.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Unknown)
        {
            var reconciled = await TryReadCustomerSafeAsync(reference, cancellationToken);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteCustomerClaimSafeAsync(caller.UserId, reconciledId);
                return new CustomerInfo(reconciledId, reconciled.Reference ?? reference);
            }

            throw new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "A previous customer creation attempt has an unknown outcome. Please try again later.");
        }

        for (var attempt = 0; attempt < PendingPollAttempts; attempt++)
        {
            var reconciled = await TryReadCustomerSafeAsync(reference, cancellationToken);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteCustomerClaimSafeAsync(caller.UserId, reconciledId);
                return new CustomerInfo(reconciledId, reconciled.Reference ?? reference);
            }

            var latest = await _claims.GetCustomerClaimAsync(caller.UserId, CancellationToken.None);
            if (latest is null)
            {
                var retry = await _claims.TryClaimCustomerAsync(caller.UserId, reference, cancellationToken);
                if (retry.Outcome == ClaimAcquisition.Acquired)
                {
                    return await CreateCustomerWithClaimAsync(caller, reference, cancellationToken);
                }

                claim = retry.Claim;
            }
            else if (latest.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Completed &&
                     latest.MaxioCustomerId.HasValue)
            {
                return new CustomerInfo(latest.MaxioCustomerId.Value, latest.Reference);
            }
            else if (latest.Status == ApplicationCore.Entities.SubscriptionBilling.BillingClaimStatus.Unknown)
            {
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "A previous customer creation attempt has an unknown outcome. Please try again later.");
            }

            await Task.Delay(PendingPollDelay, cancellationToken);
        }

        throw new SubscriptionBillingException(
            SubscriptionFailureKind.Conflict,
            "Customer creation is already in progress. Please try again shortly.");
    }

    private async Task<CustomerInfo> CreateCustomerWithClaimAsync(
        CallerIdentity caller,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (existing?.Id is int existingId)
            {
                await CompleteCustomerClaimSafeAsync(caller.UserId, existingId);
                return new CustomerInfo(existingId, existing.Reference ?? reference);
            }

            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var customer = response.Customer;
            if (customer.Id is null)
            {
                await MarkCustomerClaimUnknownSafeAsync(caller.UserId);
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "The billing provider returned an incomplete customer response.");
            }

            await CompleteCustomerClaimSafeAsync(caller.UserId, customer.Id.Value);
            _logger.LogInformation("Ensured Maxio customer {CustomerId} for reference {CustomerReference}.", customer.Id, reference);
            return new CustomerInfo(customer.Id.Value, customer.Reference ?? reference);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var reconciled = await TryReadCustomerSafeAsync(reference, cancellationToken);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteCustomerClaimSafeAsync(caller.UserId, reconciledId);
                return new CustomerInfo(reconciledId, reconciled.Reference ?? reference);
            }

            await ReleaseCustomerClaimSafeAsync(caller.UserId);
            _logger.LogWarning(
                "Maxio rejected customer creation with HTTP {StatusCode} for reference {CustomerReference}.",
                (int)ex.StatusCode,
                reference);
            throw MaxioFailureMapper.FromProviderStatus(
                ex.StatusCode,
                MaxioFailureMapper.ExtractCustomerError(ex.Error),
                null,
                ex);
        }
        catch (ApiException<RawError> ex)
        {
            await ReleaseCustomerClaimSafeAsync(caller.UserId);
            _logger.LogWarning(
                "Maxio customer creation failed with HTTP {StatusCode} for reference {CustomerReference}.",
                (int)ex.StatusCode,
                reference);
            throw MaxioFailureMapper.FromProviderStatus(ex.StatusCode, null, null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
            {
                var reconciled = await TryReadCustomerSafeAsync(reference, cancellationToken);
                if (reconciled?.Id is int reconciledId)
                {
                    await CompleteCustomerClaimSafeAsync(caller.UserId, reconciledId);
                    return new CustomerInfo(reconciledId, reconciled.Reference ?? reference);
                }

                await MarkCustomerClaimUnknownSafeAsync(caller.UserId);
                throw new SubscriptionBillingException(
                    SubscriptionFailureKind.UnknownOutcome,
                    "The customer request outcome is unknown because the provider response could not be read.",
                    ex.StatusCode,
                    innerException: ex);
            }

            await ReleaseCustomerClaimSafeAsync(caller.UserId);
            throw MaxioFailureMapper.FromDeserialization(ex);
        }
        catch (SdkConnectionException ex)
        {
            var reconciled = await TryReadCustomerSafeAsync(reference, cancellationToken);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteCustomerClaimSafeAsync(caller.UserId, reconciledId);
                return new CustomerInfo(reconciledId, reconciled.Reference ?? reference);
            }

            await MarkCustomerClaimUnknownSafeAsync(caller.UserId);
            _logger.LogWarning(ex, "Customer creation outcome is unknown for reference {CustomerReference}.", reference);
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.UnknownOutcome,
                "The customer request outcome is unknown. Please try again later.",
                innerException: ex);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerClaimUnknownSafeAsync(caller.UserId);
            throw;
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimSafeAsync(caller.UserId);
            throw MaxioFailureMapper.Map(ex);
        }
        catch (SdkException ex)
        {
            await ReleaseCustomerClaimSafeAsync(caller.UserId);
            throw MaxioFailureMapper.Map(ex);
        }
    }

    private async Task<MySubscriptionsOutcome> GetMySubscriptionsInternalAsync(
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(caller.UserId);
        var customer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        if (customer?.Id is not int customerId)
        {
            return new MySubscriptionsOutcome(null, Array.Empty<SubscriptionDto>());
        }

        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        var subscriptions = responses
            .Select(response => response.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => MapSubscription(subscription!, null))
            .ToList();

        return new MySubscriptionsOutcome(
            new SubscriptionCustomerDto
            {
                Id = customerId,
                Reference = customer.Reference ?? reference
            },
            subscriptions);
    }

    private async Task<ProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        var responses = await _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: cancellationToken);

        var family = responses
            .Select(response => response.ProductFamily)
            .Where(candidate => candidate is not null)
            .FirstOrDefault(candidate => string.Equals(
                candidate!.Handle,
                _settings.ProductFamilyHandle,
                StringComparison.OrdinalIgnoreCase));

        if (family?.Id is null)
        {
            throw new SubscriptionBillingException(
                SubscriptionFailureKind.Configuration,
                $"The configured Maxio product family '{_settings.ProductFamilyHandle}' was not found.");
        }

        return family;
    }

    private async Task<(List<Product> Products, bool Truncated, int LastPage)> ListProductsAsync(
        ProductFamily family,
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var truncated = false;
        var lastPage = 0;
        var familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);

        for (var page = 1; page <= MaxProductPages; page++)
        {
            IReadOnlyList<ProductResponse> responses;
            try
            {
                responses = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw MaxioFailureMapper.FromProviderStatus(
                    ex.StatusCode,
                    MaxioFailureMapper.ExtractProductFamilyError(ex.Error),
                    null,
                    ex);
            }

            lastPage = page;
            if (responses.Count == 0)
            {
                break;
            }

            foreach (var response in responses)
            {
                if (response.Product is not null && response.Product.ArchivedAt is null)
                {
                    products.Add(response.Product);
                }
            }

            if (responses.Count < ProductsPerPage)
            {
                break;
            }

            if (page == MaxProductPages)
            {
                truncated = true;
                break;
            }
        }

        return (products, truncated, lastPage);
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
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
    }

    private async Task<Customer?> TryReadCustomerSafeAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not reconcile customer reference {CustomerReference}.", reference);
            return null;
        }
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw MaxioFailureMapper.FromProviderStatus(ex.StatusCode, null, null, ex);
        }
    }

    private async Task<Subscription?> TryFindSubscriptionSafeAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await TryFindSubscriptionAsync(reference, cancellationToken);
            return subscription is null
                ? null
                : await SettleSubscriptionAsync(subscription, reference, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not reconcile subscription reference {SubscriptionReference}.", reference);
            return null;
        }
    }

    private async Task<Subscription> SettleSubscriptionAsync(
        Subscription subscription,
        string reference,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5 && NeedsSettlement(subscription); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            var refreshed = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (refreshed is not null)
            {
                subscription = refreshed;
            }
        }

        return subscription;
    }

    private static bool NeedsSettlement(Subscription subscription)
    {
        return subscription.State == SubscriptionState.Pending
            || subscription.State == SubscriptionState.Assessing
            || (subscription.NextAssessmentAt is null && subscription.CurrentPeriodEndsAt is null);
    }

    private async Task CompleteCustomerClaimSafeAsync(string userId, int customerId)
    {
        try
        {
            await _claims.CompleteCustomerClaimAsync(userId, customerId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record completed customer claim for reference {CustomerReference}.", BuildCustomerReference(userId));
        }
    }

    private async Task MarkCustomerClaimUnknownSafeAsync(string userId)
    {
        try
        {
            await _claims.MarkCustomerClaimUnknownAsync(userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record unknown customer claim for reference {CustomerReference}.", BuildCustomerReference(userId));
        }
    }

    private async Task ReleaseCustomerClaimSafeAsync(string userId)
    {
        try
        {
            await _claims.ReleaseCustomerClaimAsync(userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release customer claim for reference {CustomerReference}.", BuildCustomerReference(userId));
        }
    }

    private async Task CompleteSubscriptionClaimSafeAsync(string userId, string planHandle, int subscriptionId)
    {
        try
        {
            await _claims.CompleteSubscriptionClaimAsync(userId, planHandle, subscriptionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not record completed subscription claim for reference {SubscriptionReference}.",
                BuildSubscriptionReference(userId, planHandle));
        }
    }

    private async Task MarkSubscriptionClaimUnknownSafeAsync(string userId, string planHandle)
    {
        try
        {
            await _claims.MarkSubscriptionClaimUnknownAsync(userId, planHandle, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not record unknown subscription claim for reference {SubscriptionReference}.",
                BuildSubscriptionReference(userId, planHandle));
        }
    }

    private async Task ReleaseSubscriptionClaimSafeAsync(string userId, string planHandle)
    {
        try
        {
            await _claims.ReleaseSubscriptionClaimAsync(userId, planHandle, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not release subscription claim for reference {SubscriptionReference}.",
                BuildSubscriptionReference(userId, planHandle));
        }
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Handle = product.Handle!,
            Name = product.Name ?? product.Handle!,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.ToString(),
            RequireCreditCard = product.RequireCreditCard ?? false
        };
    }

    private static SubscriptionPlanDto? SelectDefaultPlan(IReadOnlyList<SubscriptionPlanDto> plans)
    {
        return plans
            .OrderByDescending(plan => plan.PriceInCents ?? -1)
            .ThenBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static SubscriptionDto MapSubscription(Subscription subscription, SubscriptionPlanDto? plan)
    {
        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle ?? plan?.Handle,
            PlanName = subscription.Product?.Name ?? plan?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            State = subscription.State?.ToString(),
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt
        };
    }

    private static SubscriptionCustomerDto MapCustomer(int customerId, string reference)
    {
        return new SubscriptionCustomerDto
        {
            Id = customerId > 0 ? customerId : null,
            Reference = reference
        };
    }

    public static string BuildCustomerReference(string userId)
    {
        return "eshop-cust-" + Hash(userId)[..40];
    }

    public static string BuildSubscriptionReference(string userId, string planHandle)
    {
        return "eshop-sub-" + Hash($"{userId}\n{planHandle.ToLowerInvariant()}")[..40];
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record CustomerInfo(int Id, string Reference);
}
