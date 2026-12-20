using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Ensures exactly one Maxio customer exists for an eShopOnWeb identity, using an
/// application-owned claim to make concurrent requests safe.
/// </summary>
public sealed class MaxioCustomerService(
    MaxioAdvancedBillingClient client,
    BillingClaimStore claims,
    UserManager<ApplicationUser> userManager,
    ILogger<MaxioCustomerService> logger)
{
    public static string ClaimKey(string userName) => "cust:" + userName;
    public static string CustomerReference(string userName) => userName;

    public async Task<int> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var key = ClaimKey(userName);
        var reference = CustomerReference(userName);
        var existing = await claims.GetAsync(key, cancellationToken);
        if (existing is not null) return await ResultFromClaimAsync(existing, cancellationToken);

        var claim = new BillingClaim(key, "customer", userName, reference);
        if (!await claims.TryAcquireAsync(claim, cancellationToken))
        {
            var winner = await claims.WaitForCompletionAsync(key, cancellationToken);
            return await ResultFromClaimAsync(winner, cancellationToken);
        }

        using var budget = MaxioCallBudget.Create(cancellationToken);

        int? customerId;
        try
        {
            customerId = await ResolveCustomerIdAsync(reference, budget.Token);
        }
        catch (BillingProviderException)
        {
            await claims.ReleaseAsync(claim, cancellationToken);
            throw;
        }

        if (customerId is null)
        {
            var user = await userManager.FindByNameAsync(userName);
            var email = user?.Email ?? userName;
            var parts = email.Split('@');
            var firstName = parts[0];
            var lastName = parts.Length > 1 && parts[1].Length > 0
                ? parts[1].Split('.')[0]
                : "Shopper";

            try
            {
                var response = await client.Customers.CreateCustomer(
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
                    cancellationToken: budget.Token);
                customerId = response.Customer.Id ?? throw new BillingProviderException(
                    "Maxio created a customer without returning an id.", 502);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
            {
                logger.LogWarning("Maxio customer creation failed (HTTP {Status}): {Detail}",
                    (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
                customerId = await ReconcileAsync(reference, cancellationToken, claim);
                if (customerId is null)
                {
                    await claims.ReleaseAsync(claim, cancellationToken);
                    throw new BillingProviderException("The billing account could not be created. Please try again.", (int)ex.StatusCode);
                }
            }
            catch (ResponseDeserializationException ex)
            {
                logger.LogError(ex, "Maxio customer creation returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
                if ((int)ex.StatusCode is >= 200 and < 300)
                {
                    customerId = await ReconcileAsync(reference, cancellationToken, claim);
                }
                if (customerId is null)
                {
                    await claims.ReleaseAsync(claim, cancellationToken);
                    throw new BillingProviderException("The billing account could not be created. Please try again.", (int)ex.StatusCode);
                }
            }
            catch (SdkTimeoutException ex)
            {
                logger.LogWarning(ex, "Maxio customer creation timed out; reconciling by reference.");
                customerId = await ReconcileAsync(reference, cancellationToken, claim);
            }
            catch (SdkConnectionException ex)
            {
                logger.LogWarning(ex, "Maxio customer creation lost its connection; reconciling by reference.");
                customerId = await ReconcileAsync(reference, cancellationToken, claim);
            }
            catch (AuthSchemeException ex)
            {
                logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
                await claims.ReleaseAsync(claim, cancellationToken);
                throw new BillingProviderException("Subscription billing is temporarily unavailable.");
            }
        }

        if (customerId is null)
        {
            claim.MarkUnknown();
            await claims.SaveAsync(claim, cancellationToken);
            throw new BillingProviderException(
                "Billing enrollment is being processed. Please check your subscriptions shortly.", 502);
        }

        claim.CompleteCustomer(customerId.Value);
        await claims.SaveAsync(claim, cancellationToken);
        logger.LogInformation("Maxio customer {CustomerId} is ready for {User}.", customerId, userName);
        return customerId.Value;
    }

    /// <summary>Looks up the customer by reference; a genuine miss is null, an unreadable answer is an error.</summary>
    public async Task<int?> ResolveCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        using var budget = MaxioCallBudget.Create(cancellationToken);
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: budget.Token);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (
            ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            logger.LogWarning("Maxio customer lookup failed (HTTP {Status}): {Detail}",
                (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
            throw new BillingProviderException("The billing account could not be checked. Please try again.", (int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            logger.LogError(ex, "Maxio customer lookup returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
            throw new BillingProviderException("The billing account could not be checked. Please try again.", (int)ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogWarning(ex, "Maxio customer lookup timed out.");
            throw new BillingProviderException("The billing account could not be checked. Please try again.");
        }
        catch (SdkConnectionException ex)
        {
            logger.LogWarning(ex, "Maxio customer lookup could not be reached.");
            throw new BillingProviderException("The billing account could not be checked. Please try again.");
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingProviderException("Subscription billing is temporarily unavailable.");
        }
    }

    private async Task<int?> ReconcileAsync(string reference, CancellationToken cancellationToken, BillingClaim claim)
    {
        try
        {
            using var budget = MaxioCallBudget.Create(cancellationToken);
            return await ResolveCustomerIdAsync(reference, budget.Token);
        }
        catch (BillingProviderException)
        {
            claim.MarkUnknown();
            await claims.SaveAsync(claim, cancellationToken);
            return null;
        }
    }

    private async Task<int> ResultFromClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        if (claim.State == BillingClaim.StateCompleted && claim.MaxioCustomerId.HasValue)
            return claim.MaxioCustomerId.Value;

        var settled = await claims.WaitForCompletionAsync(claim.Key, cancellationToken);
        if (settled.State == BillingClaim.StateCompleted && settled.MaxioCustomerId.HasValue)
            return settled.MaxioCustomerId.Value;
        if (settled.State == BillingClaim.StateUnknown)
            throw new BillingProviderException(
                "Billing enrollment is being processed. Please check your subscriptions shortly.", 502);

        throw new BillingProviderException("The billing account could not be created. Please try again.", 409);
    }
}
