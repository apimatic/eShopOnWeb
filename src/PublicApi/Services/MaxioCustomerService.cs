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
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed record MaxioCustomerResult(int CustomerId, bool IsExisting);

public sealed class MaxioCustomerService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioCustomerService> _logger;

    public MaxioCustomerService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        ILogger<MaxioCustomerService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    public async Task<MaxioCustomerResult> EnsureCustomerAsync(
        MaxioUserProfile user,
        CancellationToken requestAborted)
    {
        return await EnsureCustomerInternalAsync(user, requestAborted);
    }

    public Task<int?> ReadCustomerByReferenceAsync(
        string reference,
        string userId,
        CancellationToken requestAborted)
    {
        return ReadCustomerByReferenceCoreAsync(reference, userId, requestAborted);
    }

    public async Task SweepUnknownAsync(CancellationToken cancellationToken)
    {
        var claims = await _db.MaxioCustomerClaims
            .Where(c => c.State == MaxioClaimStates.Unknown)
            .ToListAsync(cancellationToken);

        foreach (var claim in claims)
        {
            try
            {
                var customerId = await ReadCustomerByReferenceCoreAsync(
                    claim.CustomerReference,
                    claim.UserId,
                    cancellationToken);

                if (customerId.HasValue)
                {
                    await CompleteClaimAsync(claim, customerId.Value, cancellationToken);
                    _logger.LogInformation(
                        "Reconciled unknown Maxio customer claim for user {UserId}.",
                        claim.UserId);
                }
            }
            catch (MaxioProviderException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not reconcile unknown Maxio customer claim for user {UserId}.",
                    claim.UserId);
            }
        }
    }

    private async Task<MaxioCustomerResult> EnsureCustomerInternalAsync(
        MaxioUserProfile user,
        CancellationToken requestAborted)
    {
        var reference = MaxioReferences.Customer(user.UserId);
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerClaim
        {
            UserId = user.UserId,
            CustomerReference = reference,
            State = MaxioClaimStates.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        if (!await TryAcquireClaimAsync(claim, requestAborted))
        {
            var existing = await WaitForClaimAsync(user.UserId, requestAborted);
            if (existing is null)
            {
                throw new MaxioConflictException("Customer provisioning is already in progress.");
            }

            if (existing.State == MaxioClaimStates.Completed && existing.MaxioCustomerId.HasValue)
            {
                return new MaxioCustomerResult(existing.MaxioCustomerId.Value, true);
            }

            if (existing.State == MaxioClaimStates.Unknown)
            {
                var settledId = await TrySettleUnknownClaimAsync(existing, requestAborted);
                if (settledId.HasValue)
                {
                    return new MaxioCustomerResult(settledId.Value, true);
                }

                throw new MaxioUnknownOutcomeException(
                    "The customer provisioning outcome could not be confirmed yet. Retry shortly.");
            }

            throw new MaxioConflictException("Customer provisioning is already in progress.");
        }

        try
        {
            var existingId = await ReadCustomerByReferenceCoreAsync(reference, user.UserId, requestAborted);
            if (existingId.HasValue)
            {
                await CompleteClaimAsync(claim, existingId.Value, requestAborted);
                return new MaxioCustomerResult(existingId.Value, true);
            }

            var (firstName, lastName) = DeriveCustomerName(user.Email, user.UserName);
            var request = new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = user.Email,
                        Reference = reference
                    }
                }
            };

            var response = await MaxioCalls.Bounded(
                token => _client.Customers.CreateCustomer(
                    request,
                    new RequestOptions { MaxRetries = 0 },
                    token),
                requestAborted);

            var customerId = response.Customer?.Id;
            if (!customerId.HasValue)
            {
                return await SettleUnknownOrThrowAsync(claim, user.UserId, requestAborted);
            }

            await CompleteClaimAsync(claim, customerId.Value, requestAborted);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for user {UserId}.",
                customerId.Value,
                user.UserId);
            return new MaxioCustomerResult(customerId.Value, false);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if ((int)ex.StatusCode >= 500)
            {
                _logger.LogWarning(
                    "Maxio CreateCustomer returned status {StatusCode}; outcome unknown for user {UserId}.",
                    (int)ex.StatusCode,
                    user.UserId);
                return await SettleUnknownOrThrowAsync(claim, user.UserId, requestAborted);
            }

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var existingId = await TryReadAfterRefusalAsync(reference, user.UserId, requestAborted);
                if (existingId.HasValue)
                {
                    await CompleteClaimAsync(claim, existingId.Value, requestAborted);
                    return new MaxioCustomerResult(existingId.Value, true);
                }
            }

            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogWarning(
                "Maxio CreateCustomer was refused with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                user.UserId);
            throw new MaxioProviderException(
                ExtractCustomerError(ex.Error),
                MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccess((int)ex.StatusCode))
            {
                return await SettleUnknownOrThrowAsync(claim, user.UserId, requestAborted);
            }

            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogError(
                ex,
                "Maxio CreateCustomer returned an unreadable error response with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                user.UserId);
            throw new MaxioProviderException(
                "The billing provider returned an unreadable customer response.",
                MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateCustomer transport failure; outcome unknown for user {UserId}.",
                user.UserId);
            return await SettleUnknownOrThrowAsync(claim, user.UserId, requestAborted);
        }
        catch (MaxioBudgetExceededException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateCustomer exceeded the request budget; outcome unknown for user {UserId}.",
                user.UserId);
            return await SettleUnknownOrThrowAsync(claim, user.UserId, requestAborted);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseClaimAsync(claim, requestAborted);
            _logger.LogError(ex, "Maxio customer credentials could not be applied.");
            throw new MaxioProviderException(
                "Billing provider credentials are not configured correctly.",
                502,
                ex);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            await MarkClaimUnknownAsync(claim, CancellationToken.None);
            throw;
        }
    }

    private async Task<MaxioCustomerResult> SettleUnknownOrThrowAsync(
        MaxioCustomerClaim claim,
        string userId,
        CancellationToken requestAborted)
    {
        var settledId = await TrySettleUnknownClaimAsync(claim, requestAborted);
        if (settledId.HasValue)
        {
            _logger.LogInformation(
                "Reconciled Maxio customer {CustomerId} after unknown outcome for user {UserId}.",
                settledId.Value,
                userId);
            return new MaxioCustomerResult(settledId.Value, false);
        }

        throw new MaxioUnknownOutcomeException(
            "The customer provisioning outcome could not be confirmed yet. Retry shortly.");
    }

    private async Task<int?> TrySettleUnknownClaimAsync(
        MaxioCustomerClaim claim,
        CancellationToken requestAborted)
    {
        try
        {
            var customerId = await ReadCustomerByReferenceCoreAsync(
                claim.CustomerReference,
                claim.UserId,
                requestAborted);

            if (customerId.HasValue)
            {
                await CompleteClaimAsync(claim, customerId.Value, requestAborted);
                return customerId;
            }

            await MarkClaimUnknownAsync(claim, requestAborted);
            return null;
        }
        catch (MaxioProviderException)
        {
            await MarkClaimUnknownAsync(claim, requestAborted);
            return null;
        }
    }

    private async Task<int?> TryReadAfterRefusalAsync(
        string reference,
        string userId,
        CancellationToken requestAborted)
    {
        try
        {
            return await ReadCustomerByReferenceCoreAsync(reference, userId, requestAborted);
        }
        catch (MaxioProviderException)
        {
            return null;
        }
    }

    private async Task<int?> ReadCustomerByReferenceCoreAsync(
        string reference,
        string userId,
        CancellationToken requestAborted)
    {
        try
        {
            var response = await MaxioCalls.Bounded(
                token => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token),
                requestAborted);

            return response.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio ReadCustomerByReference was refused with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                userId);
            throw new MaxioProviderException(
                "The billing provider rejected the customer lookup.",
                MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio ReadCustomerByReference returned an unreadable body with status {StatusCode} for user {UserId}.",
                (int)ex.StatusCode,
                userId);
            throw new MaxioProviderException(
                "The billing provider returned an unreadable customer response.",
                MapProviderStatus((int)ex.StatusCode),
                ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio ReadCustomerByReference transport failure for user {UserId}.",
                userId);
            throw new MaxioProviderException(
                "The billing provider is unavailable.",
                ex is SdkTimeoutException ? 504 : 502,
                ex);
        }
        catch (MaxioBudgetExceededException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio ReadCustomerByReference exceeded the request budget for user {UserId}.",
                userId);
            throw new MaxioProviderException(
                "The billing provider request timed out.",
                504,
                ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio customer credentials could not be applied.");
            throw new MaxioProviderException(
                "Billing provider credentials are not configured correctly.",
                502,
                ex);
        }
    }

    private async Task<bool> TryAcquireClaimAsync(
        MaxioCustomerClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.MaxioCustomerClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            if (_db.Entry(claim).State != EntityState.Detached)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            _logger.LogDebug(
                ex,
                "Maxio customer claim already exists for user {UserId}.",
                claim.UserId);
            return false;
        }
    }

    private async Task<MaxioCustomerClaim?> WaitForClaimAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioCustomerClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);

            if (claim is null)
            {
                return null;
            }

            if (claim.State != MaxioClaimStates.Pending || DateTimeOffset.UtcNow >= deadline)
            {
                return claim;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task CompleteClaimAsync(
        MaxioCustomerClaim claim,
        int customerId,
        CancellationToken cancellationToken)
    {
        claim.MaxioCustomerId = customerId;
        claim.State = MaxioClaimStates.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await PersistClaimAsync(claim, cancellationToken);
    }

    private async Task MarkClaimUnknownAsync(
        MaxioCustomerClaim claim,
        CancellationToken cancellationToken)
    {
        claim.State = MaxioClaimStates.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await PersistClaimAsync(claim, cancellationToken);
    }

    private async Task PersistClaimAsync(
        MaxioCustomerClaim claim,
        CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.MaxioCustomerClaims.Update(claim);
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(
        MaxioCustomerClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to release Maxio customer claim for user {UserId}.",
                claim.UserId);
        }
    }

    private static (string FirstName, string LastName) DeriveCustomerName(string email, string userName)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = source.Split('@')[0];
        var parts = localPart.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? parts[^1] : "Customer";

        if (first.Length > 50)
        {
            first = first[..50];
        }

        if (last.Length > 50)
        {
            last = last[..50];
        }

        return (first, last);
    }

    private static string ExtractCustomerError(CreateCustomerError error)
    {
        return error.Match(
            onCustomerErrorResponseModel: model =>
            {
                if (model.Errors is null)
                {
                    return "The billing provider rejected the customer.";
                }

                return model.Errors.Match(
                    onCustomerError: customerError =>
                        string.IsNullOrWhiteSpace(customerError.Customer)
                            ? "The billing provider rejected the customer."
                            : customerError.Customer,
                    onListOfString: errors =>
                        errors.Count > 0
                            ? string.Join(" ", errors)
                            : "The billing provider rejected the customer.",
                    otherwise: _ => "The billing provider rejected the customer.");
            },
            otherwise: _ => "The billing provider rejected the customer.");
    }

    private static bool IsSuccess(int statusCode) => statusCode >= 200 && statusCode < 300;

    internal static int MapProviderStatus(int statusCode)
    {
        if (statusCode is 401 or 403)
        {
            return 502;
        }

        if (statusCode == 429)
        {
            return 503;
        }

        if (statusCode >= 500)
        {
            return 502;
        }

        return statusCode;
    }
}
