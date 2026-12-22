using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Ensures a Maxio customer exists for an app user — find-or-create, idempotent, so a
/// double-clicked Subscribe never creates two customers. Every call follows the order
/// claim → SDK call → record the result:
/// the claim row (<see cref="MaxioCustomerLink"/>, primary key = Identity user id) is written
/// BEFORE any Maxio call, and the store's duplicate-key refusal — enforced by every provider this
/// app runs against, the in-memory one included — stops the second caller before it reaches the
/// provider. Ambiguous write outcomes are settled inside the failing call's own catch by
/// re-reading with the provider-side reference business key; the claim is released when the
/// provider definitively refuses.
/// </summary>
public class MaxioCustomerService
{
    /// <summary>
    /// A Pending claim older than this is treated as an abandoned (crashed) attempt and taken over
    /// by the next caller, after a reference re-read tries to settle it first.
    /// </summary>
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _dbContext;
    private readonly MaxioCallRunner _callRunner;
    private readonly ILogger<MaxioCustomerService> _logger;

    public MaxioCustomerService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext,
        MaxioCallRunner callRunner,
        ILogger<MaxioCustomerService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _callRunner = callRunner;
        _logger = logger;
    }

    /// <summary>
    /// Returns the Maxio customer id for the caller, creating the customer when the provider does
    /// not hold one for the user's reference yet. Idempotent per app user.
    /// </summary>
    public async Task<int> EnsureCustomerAsync(SubscriptionUser user, Guid correlationId, CancellationToken cancellationToken = default)
    {
        var claim = await AcquireOrTakeOverClaimAsync(user, correlationId, cancellationToken);
        return await FindOrCreateAsync(user, claim, correlationId, cancellationToken);
    }

    /// <summary>
    /// Claim → record-result flow: insert the claim row; on the store's duplicate-key refusal,
    /// replay a Done claim, settle-or-refuse a fresh Pending one (reference re-read), take over a
    /// stale Pending one, or reuse a Failed row. The provider's per-reference uniqueness plus the
    /// reference re-read bound this to at most one customer per user even across claim-store loss.
    /// </summary>
    private async Task<MaxioCustomerLink> AcquireOrTakeOverClaimAsync(SubscriptionUser user, Guid correlationId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var claim = new MaxioCustomerLink
        {
            // The user id is both the claim primary key and the Maxio customer reference.
            UserId = user.UserId,
            State = MaxioClaimState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        try
        {
            _dbContext.MaxioCustomerLinks.Add(claim);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // Primary-key refusal: another caller already holds the claim for this user.
            // SQL Server surfaces the duplicate key as a DbUpdateException; the in-memory
            // provider surfaces the store's raw duplicate-key ArgumentException — the reload
            // below is the real check that this was a duplicate refusal.
            _dbContext.Entry(claim).State = EntityState.Detached;

            var existingLink = await _dbContext.MaxioCustomerLinks
                .FirstOrDefaultAsync(link => link.UserId == user.UserId, cancellationToken);

            if (existingLink is null)
            {
                // Not a duplicate refusal (or the row is gone) — surface the original fault.
                throw new MaxioProviderException("The subscription billing claim store rejected the request unexpectedly.", 500, ex);
            }

            if (existingLink.State == MaxioClaimState.Done && existingLink.MaxioCustomerId is int confirmedId)
            {
                _logger.LogInformation(
                    "Maxio customer already claimed for user '{UserId}' (customer {CustomerId}, correlation {CorrelationId}).",
                    user.UserId, confirmedId, correlationId);
                return DoneLink(existingLink, confirmedId);
            }

            if (existingLink.State == MaxioClaimState.Pending)
            {
                if (DateTime.UtcNow - existingLink.UpdatedAtUtc < StaleClaimAge)
                {
                    // The first attempt may still be in flight — settle it by reference re-read if
                    // its customer landed; otherwise refuse (a read-before-write alone is not the refusal).
                    var settledId = await TrySettleByReferenceAsync(existingLink, correlationId, cancellationToken);
                    if (settledId is int settled)
                    {
                        return DoneLink(existingLink, settled);
                    }

                    throw new DuplicateException("A Maxio customer creation for this account is already in progress.");
                }

                // Stale Pending (crashed attempt): take the claim over.
                _logger.LogWarning(
                    "Taking over stale Maxio customer claim for user '{UserId}' (age {Age}, correlation {CorrelationId}).",
                    user.UserId, DateTime.UtcNow - existingLink.UpdatedAtUtc, correlationId);
                existingLink.UpdatedAtUtc = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync(cancellationToken);
                return existingLink;
            }

            // Failed: the previous attempt was definitively refused — reuse the row as a fresh claim.
            existingLink.State = MaxioClaimState.Pending;
            existingLink.MaxioCustomerId = null;
            existingLink.UpdatedAtUtc = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
            return existingLink;
        }
    }

    /// <summary>
    /// Find-or-create against Maxio for a held claim. Read-first covers the case where the
    /// provider already holds the customer from an earlier run (the claim store may not survive
    /// restarts; the provider's reference uniqueness does).
    /// </summary>
    private async Task<int> FindOrCreateAsync(SubscriptionUser user, MaxioCustomerLink claim, Guid correlationId, CancellationToken cancellationToken)
    {
        // 1. Read by the provider-side reference business key.
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = claim.UserId },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Customer is { } customer && customer.Id is int customerId)
            {
                await SettleClaimAsync(claim, customerId);
                _logger.LogInformation(
                    "Maxio customer '{CustomerId}' resolved by reference for user '{UserId}' (correlation {CorrelationId}).",
                    customerId, user.UserId, correlationId);
                return customerId;
            }

            throw new MaxioProviderException("The billing provider returned a customer response without an id.", 502);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No customer exists for this reference yet — create one. (Case B: RawError, no typed body.)
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio customer lookup by reference '{Reference}' failed (correlation {CorrelationId}).",
                claim.UserId, correlationId);
            throw new MaxioProviderException("The billing provider could not be reached to look up the subscription account.", 502, ex);
        }

        // 2. Create.
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user.FirstName,
                                LastName = user.LastName,
                                Email = user.Email,
                                // The provider-side business key: only one customer per reference.
                                Reference = claim.UserId
                            }
                        }
                    },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Customer is { } customer && customer.Id is int createdId)
            {
                await SettleClaimAsync(claim, createdId);
                _logger.LogInformation(
                    "Created Maxio customer '{CustomerId}' for user '{UserId}' (correlation {CorrelationId}).",
                    createdId, user.UserId, correlationId);
                return createdId;
            }

            throw new MaxioProviderException("The billing provider returned a customer response without an id.", 502);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.Error.TryGetCustomerErrorResponseModel(out var errorResponse))
            {
                // Definitive rejection (422 typed body) — release the claim so the caller can retry.
                await ReleaseClaimAsync(claim);
                var detail = DescribeCustomerError(errorResponse);
                _logger.LogError(ex, "Maxio customer creation rejected for user '{UserId}': {Detail} (correlation {CorrelationId}).",
                    user.UserId, detail, correlationId);
                throw new MaxioProviderException($"The billing provider rejected the subscription account request: {detail}", (int)ex.StatusCode, ex);
            }

            // Other typed statuses on a write are ambiguous — settle by reference re-read.
            return await ReconcileAsync(user, claim, correlationId, cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(user, claim, correlationId, cancellationToken, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(user, claim, correlationId, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            return await ReconcileAsync(user, claim, correlationId, cancellationToken, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Our credential is missing or could not be applied — nothing was sent; definitive.
            await ReleaseClaimAsync(claim);
            _logger.LogError(ex, "Maxio credentials missing or rejected (correlation {CorrelationId}).", correlationId);
            throw new MaxioProviderException("The billing provider could not be reached with the configured credentials.", 502, ex);
        }
        catch (SdkException ex)
        {
            // Safety net for any other SDK-raised failure on a write: outcome unknown → reconcile.
            return await ReconcileAsync(user, claim, correlationId, cancellationToken, ex);
        }
    }

    /// <summary>
    /// Settles an ambiguous CreateCustomer outcome inside the failing call's own path, before
    /// returning: re-read by the reference that was sent. Found → record the claim result and
    /// return success. Definitive 404 → not created: release the claim and surface the failure.
    /// Re-read itself failing → the outcome remains unknown: the claim stays Pending and a later
    /// attempt's stale-claim takeover plus this same re-read settles it.
    /// </summary>
    private async Task<int> ReconcileAsync(SubscriptionUser user, MaxioCustomerLink claim, Guid correlationId, CancellationToken cancellationToken, Exception? cause = null)
    {
        _logger.LogWarning(cause,
            "Maxio customer write outcome unknown — re-reading by reference '{Reference}' (correlation {CorrelationId}).",
            claim.UserId, correlationId);

        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = claim.UserId },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Customer is { } customer && customer.Id is int customerId)
            {
                await SettleClaimAsync(claim, customerId);
                _logger.LogWarning(
                    "Reconciled ambiguous Maxio customer write: customer '{CustomerId}' exists for reference '{Reference}' (correlation {CorrelationId}).",
                    customerId, claim.UserId, correlationId);
                return customerId;
            }

            throw new MaxioProviderException("The billing provider's outcome for the subscription account is temporarily unknown. Please try again shortly.", 503);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The write definitively did not land — release the claim and surface the failure.
            await ReleaseClaimAsync(claim);
            _logger.LogWarning(
                "Reconciliation found no Maxio customer for reference '{Reference}' — the write did not land (correlation {CorrelationId}).",
                claim.UserId, correlationId);
            throw new MaxioProviderException("The billing provider did not record the subscription account. Please try again.", 502);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex,
                "Reconciliation read for reference '{Reference}' also failed — outcome remains unknown; claim left Pending (correlation {CorrelationId}).",
                claim.UserId, correlationId);
            throw new MaxioProviderException("The billing provider's outcome is temporarily unknown. Please try again shortly.", 503, ex);
        }
    }

    /// <summary>
    /// Reference re-read used when a second caller meets a fresh Pending claim: settles it when the
    /// first caller's customer landed; returns null on a definitive miss (the caller then refuses
    /// with "in progress"). Failures other than 404 propagate — the claim stays Pending and is
    /// settled by a later attempt.
    /// </summary>
    private async Task<int?> TrySettleByReferenceAsync(MaxioCustomerLink claim, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = claim.UserId },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Customer is { } customer && customer.Id is int customerId)
            {
                await SettleClaimAsync(claim, customerId);
                _logger.LogWarning(
                    "Settled in-flight Maxio customer claim for user '{UserId}' by reference re-read (customer {CustomerId}, correlation {CorrelationId}).",
                    claim.UserId, customerId, correlationId);
                return customerId;
            }

            return null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Not landed yet — the other caller is still working.
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "In-flight settlement read for reference '{Reference}' failed (correlation {CorrelationId}).",
                claim.UserId, correlationId);
            throw new MaxioProviderException("The billing provider could not be reached to settle an in-flight request.", 502, ex);
        }
    }

    private async Task SettleClaimAsync(MaxioCustomerLink claim, int maxioCustomerId)
    {
        claim.State = MaxioClaimState.Done;
        claim.MaxioCustomerId = maxioCustomerId;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(MaxioCustomerLink claim)
    {
        _dbContext.MaxioCustomerLinks.Remove(claim);
        await _dbContext.SaveChangesAsync();
    }

    /// <summary>Wraps an already-Done link so callers receive the confirmed id uniformly.</summary>
    private MaxioCustomerLink DoneLink(MaxioCustomerLink link, int customerId)
    {
        link.State = MaxioClaimState.Done;
        link.MaxioCustomerId = customerId;
        return link;
    }

    private static string DescribeCustomerError(CustomerErrorResponseModel errorResponse)
    {
        var errors = errorResponse.Errors;
        if (errors is null)
        {
            return "the request was rejected";
        }

        if (errors.TryGetCustomerError(out var customerError))
        {
            return customerError.Customer ?? "the request was rejected";
        }

        if (errors.TryGetListOfString(out var strings) && strings is { Count: > 0 })
        {
            return string.Join("; ", strings);
        }

        return "the request was rejected";
    }
}