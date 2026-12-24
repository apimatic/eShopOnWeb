using System;
using System.Collections.Generic;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal enum CustomerAccessStatus
{
    Ready,
    NotFound,
    Pending,
    InFlight
}

internal sealed record CustomerAccess(CustomerAccessStatus Status, int? CustomerId, string Reference);

internal sealed class MaxioCustomerProvisioner
{
    private readonly CatalogContext _dbContext;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCallExecutor _executor;
    private readonly ILogger<MaxioCustomerProvisioner> _logger;

    public MaxioCustomerProvisioner(
        CatalogContext dbContext,
        MaxioAdvancedBillingClient client,
        MaxioCallExecutor executor,
        ILogger<MaxioCustomerProvisioner> logger)
    {
        _dbContext = dbContext;
        _client = client;
        _executor = executor;
        _logger = logger;
    }

    public async Task<CustomerAccess> EnsureCustomerAsync(
        BillingUserContext user,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.UserId);
        var now = DateTimeOffset.UtcNow;
        var link = await _dbContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(x => x.UserId == user.UserId, cancellationToken);

        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = user.UserId,
                Reference = reference,
                Status = BillingClaimStatus.Pending,
                ClaimedUtc = now,
                CreatedUtc = now,
                UpdatedUtc = now
            };
            _dbContext.MaxioCustomerLinks.Add(link);

            try
            {
                // The primary-key insert is the duplicate claim. A read-before-write is not.
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(link).State = EntityState.Detached;
                link = await _dbContext.MaxioCustomerLinks
                    .SingleOrDefaultAsync(x => x.UserId == user.UserId, cancellationToken);

                if (link is null)
                {
                    throw;
                }

                return await ResolveExistingClaimAsync(user, link, cancellationToken);
            }
        }
        else if (link.Status == BillingClaimStatus.Ready && link.MaxioCustomerId.HasValue)
        {
            return new CustomerAccess(CustomerAccessStatus.Ready, link.MaxioCustomerId, reference);
        }
        else
        {
            return await ResolveExistingClaimAsync(user, link, cancellationToken);
        }

        return await CreateOrReconcileAsync(user, link, cancellationToken);
    }

    public async Task<CustomerAccess> FindCustomerForReadAsync(
        BillingUserContext user,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var reference = CustomerReference(user.UserId);
        var link = await _dbContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(x => x.UserId == user.UserId, cancellationToken);

        if (!forceRefresh && link?.Status == BillingClaimStatus.Ready && link.MaxioCustomerId.HasValue)
        {
            return new CustomerAccess(CustomerAccessStatus.Ready, link.MaxioCustomerId, reference);
        }

        var customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (customer?.Id is int customerId)
        {
            if (link is not null)
            {
                MarkReady(link, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            return new CustomerAccess(CustomerAccessStatus.Ready, customerId, reference);
        }

        if (forceRefresh && link is not null)
        {
            link.MaxioCustomerId = null;
            link.Status = BillingClaimStatus.Unknown;
            link.UpdatedUtc = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return link?.Status switch
        {
            BillingClaimStatus.Pending or BillingClaimStatus.Unknown =>
                new CustomerAccess(CustomerAccessStatus.Pending, null, reference),
            _ => new CustomerAccess(CustomerAccessStatus.NotFound, null, reference)
        };
    }

    public async Task<CustomerAccess> RefreshCustomerForWriteAsync(
        BillingUserContext user,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.UserId);
        var customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        var link = await _dbContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(x => x.UserId == user.UserId, cancellationToken);

        if (customer?.Id is int customerId)
        {
            if (link is null)
            {
                link = new MaxioCustomerLink
                {
                    UserId = user.UserId,
                    Reference = reference,
                    ClaimedUtc = DateTimeOffset.UtcNow,
                    CreatedUtc = DateTimeOffset.UtcNow
                };
                _dbContext.MaxioCustomerLinks.Add(link);
            }

            MarkReady(link, customerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new CustomerAccess(CustomerAccessStatus.Ready, customerId, reference);
        }

        if (link is not null)
        {
            link.Status = BillingClaimStatus.Unknown;
            link.MaxioCustomerId = null;
            link.UpdatedUtc = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return await EnsureCustomerAsync(user, cancellationToken);
    }

    public static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private async Task<CustomerAccess> ResolveExistingClaimAsync(
        BillingUserContext user,
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        if (link.Status == BillingClaimStatus.Ready && link.MaxioCustomerId.HasValue)
        {
            return new CustomerAccess(CustomerAccessStatus.Ready, link.MaxioCustomerId, link.Reference);
        }

        if (link.Status == BillingClaimStatus.Pending &&
            !MaxioClaimPolicy.IsStale(link.ClaimedUtc, DateTimeOffset.UtcNow))
        {
            var inFlightCustomer = await ReadCustomerByReferenceAsync(link.Reference, cancellationToken);
            if (inFlightCustomer?.Id is int inFlightCustomerId)
            {
                MarkReady(link, inFlightCustomerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return new CustomerAccess(CustomerAccessStatus.Ready, inFlightCustomerId, link.Reference);
            }

            return new CustomerAccess(CustomerAccessStatus.InFlight, null, link.Reference);
        }

        // A stale or unknown claim can be retried. The provider-unique customer
        // reference makes the create safe to repeat.
        link.Status = BillingClaimStatus.Pending;
        link.ClaimedUtc = DateTimeOffset.UtcNow;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);

        var customer = await ReadCustomerByReferenceAsync(link.Reference, cancellationToken);
        if (customer?.Id is int customerId)
        {
            MarkReady(link, customerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new CustomerAccess(CustomerAccessStatus.Ready, customerId, link.Reference);
        }

        return await CreateOrReconcileAsync(user, link, cancellationToken);
    }

    private async Task<CustomerAccess> CreateOrReconcileAsync(
        BillingUserContext user,
        MaxioCustomerLink link,
        CancellationToken cancellationToken)
    {
        // A claim left by a previous process is not enough: check the
        // provider-unique reference before attempting a create.
        var existing = await ReadCustomerByReferenceAsync(link.Reference, cancellationToken);
        if (existing?.Id is int existingCustomerId)
        {
            MarkReady(link, existingCustomerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new CustomerAccess(CustomerAccessStatus.Ready, existingCustomerId, link.Reference);
        }

        try
        {
            var response = await _executor.ExecuteAsync(
                "CreateCustomer",
                token => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = "eShopOnWeb",
                                LastName = user.UserName,
                                Email = user.Email,
                                Reference = link.Reference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    token),
                cancellationToken);

            if (response.Customer.Id is int customerId)
            {
                MarkReady(link, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.",
                    customerId,
                    user.UserId);
                return new CustomerAccess(CustomerAccessStatus.Ready, customerId, link.Reference);
            }

            _logger.LogWarning(
                "Maxio CreateCustomer returned no customer id for eShopOnWeb user {UserId}.",
                user.UserId);
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            var reconciled = await TryReadAfterWriteAsync(link.Reference, cancellationToken);
            if (reconciled?.Id is int customerId)
            {
                MarkReady(link, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return new CustomerAccess(CustomerAccessStatus.Ready, customerId, link.Reference);
            }

            if (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ExtractCustomerErrors(exception.Error);
                await ReleaseClaimAsync(link, cancellationToken);
                throw MaxioErrorMapper.Validation(errors);
            }

            await ReleaseClaimAsync(link, cancellationToken);
            throw MaxioErrorMapper.FromApiException(
                exception,
                "The billing customer could not be created.");
        }
        catch (Exception exception) when (
            exception is BillingUnknownOutcomeException or BillingTransportException)
        {
            var reconciled = await TryReadAfterWriteAsync(link.Reference, cancellationToken);
            if (reconciled?.Id is int customerId)
            {
                MarkReady(link, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return new CustomerAccess(CustomerAccessStatus.Ready, customerId, link.Reference);
            }

            await MarkUnknownAsync(link, cancellationToken);
            _logger.LogWarning(
                "Maxio customer creation for eShopOnWeb user {UserId} has an unknown outcome; the claim was left for reconciliation.",
                user.UserId);
            return new CustomerAccess(CustomerAccessStatus.Pending, null, link.Reference);
        }

        var unknown = await TryReadAfterWriteAsync(link.Reference, cancellationToken);
        if (unknown?.Id is int unknownCustomerId)
        {
            MarkReady(link, unknownCustomerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new CustomerAccess(CustomerAccessStatus.Ready, unknownCustomerId, link.Reference);
        }

        await MarkUnknownAsync(link, cancellationToken);
        return new CustomerAccess(CustomerAccessStatus.Pending, null, link.Reference);
    }

    private async Task<Customer?> TryReadAfterWriteAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (BillingProviderException)
        {
            return null;
        }
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _executor.ExecuteAsync(
                "ReadCustomerByReference",
                token => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token),
                cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> exception)
        {
            throw MaxioErrorMapper.FromApiException(
                exception,
                "The billing customer could not be read.");
        }
    }

    private static IReadOnlyList<string?> ExtractCustomerErrors(CreateCustomerError error)
    {
        var errors = new List<string?>();
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            model.Errors.Match(
                onCustomerError: customerError => errors.Add(customerError.Customer),
                onListOfString: list => errors.AddRange(list),
                otherwise: _ => errors.Add(null));
        }

        return errors;
    }

    private static void MarkReady(MaxioCustomerLink link, int customerId)
    {
        link.MaxioCustomerId = customerId;
        link.Status = BillingClaimStatus.Ready;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private async Task MarkUnknownAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        link.Status = BillingClaimStatus.Unknown;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        _dbContext.MaxioCustomerLinks.Remove(link);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(link).State = EntityState.Detached;
        }
    }
}
