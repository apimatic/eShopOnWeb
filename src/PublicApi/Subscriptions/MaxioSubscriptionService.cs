using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> settings,
    AppIdentityDbContext dbContext,
    MaxioProvisioningLock provisioningLock)
{
    private const string PreferredPlanHandle = "eshop-pro";
    private const string SubscriptionReferencePrefix = "eshop-sub-";
    private const int ProductsPerPage = 200;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);

    private readonly MaxioSettings _settings = settings.Value;

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        return await ListPlansCoreAsync(budget.Token);
    }

    public async Task<SubscribeResponse> SubscribeAsync(
        string userId,
        string? requestedPlanHandle,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        var token = budget.Token;
        var user = await GetUserAsync(userId, token);
        var plans = await ListPlansCoreAsync(token);
        var plan = ResolvePlan(plans, requestedPlanHandle);
        var customerId = await EnsureCustomerAsync(user, token);

        await using var subscriptionLock = await provisioningLock.AcquireAsync(
            $"subscription:{user.Id}:{plan.Handle}", token);

        var operationKey = CreateOperationKey(user.Id, plan.Handle);
        var mapping = await dbContext.MaxioSubscriptionMappings
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, token);

        if (mapping is null)
        {
            var remoteExisting = await FindExistingEshopSubscriptionAsync(customerId, plan.Handle, token);
            if (remoteExisting is not null)
            {
                mapping = new MaxioSubscriptionMapping
                {
                    OperationKey = operationKey,
                    UserId = user.Id,
                    PlanHandle = plan.Handle,
                    AttemptReference = remoteExisting.Reference!,
                    CustomerId = customerId,
                    SubscriptionId = remoteExisting.Id,
                    Status = "Completed",
                    UpdatedAt = DateTimeOffset.UtcNow
                };
            }
            else
            {
                mapping = new MaxioSubscriptionMapping
                {
                    OperationKey = operationKey,
                    UserId = user.Id,
                    PlanHandle = plan.Handle,
                    AttemptReference = NewSubscriptionReference(),
                    CustomerId = customerId,
                    Status = "Reserved",
                    UpdatedAt = DateTimeOffset.UtcNow
                };
            }

            mapping = await InsertSubscriptionClaimAsync(mapping, token);
        }

        return await ContinueSubscriptionClaimAsync(mapping, plan, customerId, token);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        var token = budget.Token;
        var user = await GetUserAsync(userId, token);
        var customerId = await FindCustomerForAccountAsync(user, token);
        if (customerId is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var items = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
            cancellationToken: token);

        return items
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null &&
                                   subscription.Reference?.StartsWith(SubscriptionReferencePrefix, StringComparison.Ordinal) == true)
            .Select(subscription => ToDto(subscription!))
            .OrderByDescending(subscription => subscription.NextBillingAt)
            .ToArray();
    }

    private async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansCoreAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var response = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = ProductsPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            products.AddRange(response
                .Select(item => item.Product)
                .Where(product => product is not null && product.ArchivedAt is null));

            if (response.Count < ProductsPerPage)
            {
                var activePlans = products
                    .Where(product =>
                        !string.IsNullOrWhiteSpace(product.Handle) &&
                        !string.IsNullOrWhiteSpace(product.Name) &&
                        product.PriceInCents.HasValue &&
                        product.Interval is > 0 &&
                        product.IntervalUnit is not null &&
                        product.RequireCreditCard == false)
                    .Select(product => new SubscriptionPlanDto(
                        product.Handle!,
                        product.Name!,
                        product.PriceInCents!.Value,
                        product.PriceInCents.Value / 100m,
                        product.Interval!.Value,
                        product.IntervalUnit!.Value,
                        RequiresPaymentMethod: false,
                        IsDefault: false))
                    .ToList();

                var defaultHandle = activePlans.FirstOrDefault(plan => plan.Handle == PreferredPlanHandle)?.Handle
                                    ?? activePlans.OrderBy(plan => plan.Handle, StringComparer.Ordinal).FirstOrDefault()?.Handle;

                return activePlans
                    .Select(plan => plan with { IsDefault = plan.Handle == defaultHandle })
                    .OrderByDescending(plan => plan.IsDefault)
                    .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }
    }

    private static SubscriptionPlanDto ResolvePlan(
        IReadOnlyList<SubscriptionPlanDto> plans,
        string? requestedPlanHandle)
    {
        var selected = string.IsNullOrWhiteSpace(requestedPlanHandle)
            ? plans.FirstOrDefault(plan => plan.IsDefault)
            : plans.SingleOrDefault(plan => string.Equals(plan.Handle, requestedPlanHandle.Trim(), StringComparison.Ordinal));

        return selected ?? throw new SubscriptionPlanUnavailableException();
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        await using var customerLock = await provisioningLock.AcquireAsync($"customer:{user.Id}", cancellationToken);
        var customer = await FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is not null)
        {
            var existingId = RequireCustomerId(customer);
            await SaveCustomerMappingAsync(user.Id, existingId, cancellationToken);
            return existingId;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionAccountIncompleteException();
        }

        var mapping = await ClaimCustomerMappingAsync(user.Id, cancellationToken);
        if (mapping.Status != "Reserved")
        {
            mapping.Status = "Unknown";
            mapping.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new SubscriptionOutcomePendingException();
        }

        var name = user.UserName ?? user.Email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(name) ? "eShop" : name.Split('@')[0].Trim();
        if (firstName.Length > 50)
        {
            firstName = firstName[..50];
        }

        var createRequest = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = firstName,
                    LastName = "Shopper",
                    Email = user.Email,
                    Reference = user.Id
                }
            }
        };

        mapping.Status = "Writing";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        try
        {
            var created = await client.Customers.CreateCustomer(createRequest, cancellationToken: cancellationToken);
            var customerId = RequireCustomerId(created.Customer);
            await CompleteCustomerMappingAsync(mapping, customerId, cancellationToken);
            return customerId;
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCustomerWriteAsync(mapping, user.Id, cancellationToken);
        }
        catch (ResponseDeserializationException)
        {
            return await ReconcileCustomerWriteAsync(mapping, user.Id, cancellationToken);
        }
        catch (ApiException<CreateCustomerError> createFailure)
        {
            var recovered = await FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (recovered is not null)
            {
                var recoveredId = RequireCustomerId(recovered);
                await CompleteCustomerMappingAsync(mapping, recoveredId, cancellationToken);
                return recoveredId;
            }

            if ((int)createFailure.StatusCode >= 500)
            {
                return await ReconcileCustomerWriteAsync(mapping, user.Id, cancellationToken);
            }

            mapping.Status = "Reserved";
            mapping.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    private async Task<int> ReconcileCustomerWriteAsync(
        MaxioCustomerMapping mapping,
        string userId,
        CancellationToken cancellationToken)
    {
        mapping.Status = "Unknown";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        var recovered = await FindCustomerByReferenceAsync(userId, cancellationToken);
        if (recovered is null)
        {
            throw new SubscriptionOutcomePendingException();
        }

        var customerId = RequireCustomerId(recovered);
        await CompleteCustomerMappingAsync(mapping, customerId, cancellationToken);
        return customerId;
    }

    private async Task<int?> FindCustomerForAccountAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        await using var customerLock = await provisioningLock.AcquireAsync($"customer:{user.Id}", cancellationToken);
        var customer = await FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            return null;
        }

        var customerId = RequireCustomerId(customer);
        await SaveCustomerMappingAsync(user.Id, customerId, cancellationToken);
        return customerId;
    }

    private async Task<Customer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioSubscriptionMapping> InsertSubscriptionClaimAsync(
        MaxioSubscriptionMapping mapping,
        CancellationToken cancellationToken)
    {
        dbContext.MaxioSubscriptionMappings.Add(mapping);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return mapping;
        }
        catch (DbUpdateException)
        {
            dbContext.Entry(mapping).State = EntityState.Detached;
            var winner = await dbContext.MaxioSubscriptionMappings
                .SingleOrDefaultAsync(item => item.OperationKey == mapping.OperationKey, cancellationToken);
            if (winner is not null)
            {
                return winner;
            }

            throw;
        }
        catch (InvalidOperationException)
        {
            dbContext.Entry(mapping).State = EntityState.Detached;
            var winner = await dbContext.MaxioSubscriptionMappings
                .SingleOrDefaultAsync(item => item.OperationKey == mapping.OperationKey, cancellationToken);
            if (winner is not null)
            {
                return winner;
            }

            throw;
        }
    }

    private async Task<SubscribeResponse> ContinueSubscriptionClaimAsync(
        MaxioSubscriptionMapping mapping,
        SubscriptionPlanDto plan,
        int customerId,
        CancellationToken cancellationToken)
    {
        mapping.CustomerId = customerId;
        var found = await FindSubscriptionAsync(mapping.AttemptReference, cancellationToken);
        if (found?.Subscription is { } existingSubscription)
        {
            EnsureSubscriptionMatches(existingSubscription, customerId, plan.Handle, mapping.AttemptReference);
            if (IsTerminal(existingSubscription))
            {
                mapping.AttemptReference = NewSubscriptionReference();
                mapping.SubscriptionId = null;
                mapping.Status = "Reserved";
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(cancellationToken);
                return await CreateSubscriptionAsync(mapping, plan, customerId, cancellationToken);
            }

            await CompleteClaimAsync(mapping, existingSubscription, cancellationToken);
            return new SubscribeResponse(ToDto(existingSubscription), Created: false);
        }

        var remoteExistingSubscription = await FindExistingEshopSubscriptionAsync(
            customerId,
            plan.Handle,
            cancellationToken);
        if (remoteExistingSubscription is not null)
        {
            EnsureSubscriptionMatches(
                remoteExistingSubscription,
                customerId,
                plan.Handle,
                remoteExistingSubscription.Reference!);
            mapping.AttemptReference = remoteExistingSubscription.Reference!;
            await CompleteClaimAsync(mapping, remoteExistingSubscription, cancellationToken);
            return new SubscribeResponse(ToDto(remoteExistingSubscription), Created: false);
        }

        if (mapping.Status is not "Reserved")
        {
            mapping.Status = "Unknown";
            mapping.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new SubscriptionOutcomePendingException();
        }

        return await CreateSubscriptionAsync(mapping, plan, customerId, cancellationToken);
    }

    private async Task<SubscribeResponse> CreateSubscriptionAsync(
        MaxioSubscriptionMapping mapping,
        SubscriptionPlanDto plan,
        int customerId,
        CancellationToken cancellationToken)
    {
        mapping.CustomerId = customerId;
        mapping.Status = "Pending";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
                    Reference = mapping.AttemptReference
                }
            }
        };

        try
        {
            var response = await client.Subscriptions.CreateSubscription(request, cancellationToken: cancellationToken);
            if (response.Subscription is { Id: not null } subscription)
            {
                EnsureSubscriptionMatches(subscription, customerId, plan.Handle, mapping.AttemptReference);
                await CompleteClaimAsync(mapping, subscription, cancellationToken);
                return new SubscribeResponse(ToDto(subscription), Created: true);
            }

            mapping.Status = "Unknown";
            mapping.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            return await ReconcileSubscriptionAsync(mapping, customerId, plan.Handle, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await MarkUnknownAndReconcileAsync(mapping, customerId, plan.Handle, cancellationToken);
        }
        catch (ResponseDeserializationException)
        {
            return await MarkUnknownAndReconcileAsync(mapping, customerId, plan.Handle, cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            if ((int)exception.StatusCode >= 500)
            {
                return await MarkUnknownAndReconcileAsync(mapping, customerId, plan.Handle, cancellationToken);
            }

            var reconciled = await FindSubscriptionAsync(mapping.AttemptReference, cancellationToken);
            if (reconciled?.Subscription is { } existing)
            {
                EnsureSubscriptionMatches(existing, customerId, plan.Handle, mapping.AttemptReference);
                await CompleteClaimAsync(mapping, existing, cancellationToken);
                return new SubscribeResponse(ToDto(existing), Created: true);
            }

            dbContext.MaxioSubscriptionMappings.Remove(mapping);
            await dbContext.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    private async Task<SubscribeResponse> MarkUnknownAndReconcileAsync(
        MaxioSubscriptionMapping mapping,
        int customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        mapping.Status = "Unknown";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return await ReconcileSubscriptionAsync(mapping, customerId, planHandle, cancellationToken);
    }

    private async Task<SubscribeResponse> ReconcileSubscriptionAsync(
        MaxioSubscriptionMapping mapping,
        int customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var found = await FindSubscriptionAsync(mapping.AttemptReference, cancellationToken);
        if (found?.Subscription is not { } subscription)
        {
            mapping.Status = "Unknown";
            mapping.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new SubscriptionOutcomePendingException();
        }

        EnsureSubscriptionMatches(subscription, customerId, planHandle, mapping.AttemptReference);
        await CompleteClaimAsync(mapping, subscription, cancellationToken);
        return new SubscribeResponse(ToDto(subscription), Created: true);
    }

    private async Task<SubscriptionResponse?> FindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindExistingEshopSubscriptionAsync(
        int customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        return subscriptions
            .Select(item => item.Subscription)
            .FirstOrDefault(subscription =>
                subscription is not null &&
                subscription.Reference?.StartsWith(SubscriptionReferencePrefix, StringComparison.Ordinal) == true &&
                string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal) &&
                !IsTerminal(subscription));
    }

    private static bool IsTerminal(Subscription subscription) =>
        subscription.State?.Is("canceled") == true ||
        subscription.State?.Is("expired") == true ||
        subscription.State?.Is("failed_to_create") == true ||
        subscription.State?.Is("trial_ended") == true;

    private async Task CompleteClaimAsync(
        MaxioSubscriptionMapping mapping,
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        mapping.SubscriptionId = subscription.Id;
        mapping.Status = "Completed";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static void EnsureSubscriptionMatches(
        Subscription subscription,
        int customerId,
        string planHandle,
        string attemptReference)
    {
        if (subscription.Id is null ||
            subscription.Product?.Handle is not { } actualHandle ||
            !string.Equals(actualHandle, planHandle, StringComparison.Ordinal))
        {
            throw new SubscriptionOutcomePendingException();
        }

        if (subscription.Customer?.Id is not { } actualCustomerId || actualCustomerId != customerId)
        {
            throw new SubscriptionOutcomePendingException();
        }

        if (!string.Equals(subscription.Reference, attemptReference, StringComparison.Ordinal))
        {
            throw new SubscriptionOutcomePendingException();
        }
    }

    private async Task SaveCustomerMappingAsync(string userId, int customerId, CancellationToken cancellationToken)
    {
        var mapping = await ClaimCustomerMappingAsync(userId, cancellationToken);
        await CompleteCustomerMappingAsync(mapping, customerId, cancellationToken);
    }

    private async Task<MaxioCustomerMapping> ClaimCustomerMappingAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var mapping = await dbContext.MaxioCustomerMappings
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (mapping is not null)
        {
            return mapping;
        }

        mapping = new MaxioCustomerMapping
        {
            UserId = userId,
            Status = "Reserved",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.MaxioCustomerMappings.Add(mapping);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return mapping;
        }
        catch (DbUpdateException)
        {
            dbContext.Entry(mapping).State = EntityState.Detached;
            var winner = await dbContext.MaxioCustomerMappings
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (winner is not null)
            {
                return winner;
            }

            throw;
        }
        catch (InvalidOperationException)
        {
            dbContext.Entry(mapping).State = EntityState.Detached;
            var winner = await dbContext.MaxioCustomerMappings
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (winner is not null)
            {
                return winner;
            }

            throw;
        }
    }

    private async Task CompleteCustomerMappingAsync(
        MaxioCustomerMapping mapping,
        int customerId,
        CancellationToken cancellationToken)
    {
        mapping.CustomerId = customerId;
        mapping.Status = "Completed";
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<ApplicationUser> GetUserAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
        return user ?? throw new SubscriptionAccountIncompleteException();
    }

    private static int RequireCustomerId(Customer customer) =>
        customer.Id ?? throw new MaxioBillingContractException("Maxio returned a customer without an ID.");

    private static SubscriptionDto ToDto(Subscription subscription)
    {
        var price = subscription.ProductPriceInCents;
        return new SubscriptionDto(
            subscription.Id ?? throw new MaxioBillingContractException("Maxio returned a subscription without an ID."),
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name ?? "Subscription",
            price,
            price / 100m,
            subscription.Currency,
            subscription.State?.Value ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static string CreateOperationKey(string userId, string planHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}:{planHandle}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NewSubscriptionReference() =>
        SubscriptionReferencePrefix + Guid.NewGuid().ToString("N");

    private static CancellationTokenSource CreateBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }
}

public sealed class MaxioBillingContractException(string message) : Exception(message);
