using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class InvoiceTerms
{
    public const string Disclosure = "Subscriptions use manual invoicing. Signup creates an amount due; payment is not collected or confirmed by this API.";
}
public sealed record SubscribeRequest(string ProductHandle, string FirstName, string LastName, bool AcceptInvoice);
public sealed record SubscriptionResult(string Status, BillingSubscription? Subscription, string InvoiceDisclosure = InvoiceTerms.Disclosure);
public sealed record PlanListResult(System.Collections.Generic.IReadOnlyList<BillingPlan> Items, bool IsPartial, int? NextPage, string InvoiceDisclosure = InvoiceTerms.Disclosure);
public sealed record SubscriptionListResult(System.Collections.Generic.IReadOnlyList<BillingSubscription> Items, bool IsPartial, int? NextPage, string Status = "complete", string InvoiceDisclosure = InvoiceTerms.Disclosure);

public sealed class SubscriptionInputException : Exception
{
    public SubscriptionInputException(string message) : base(message) { }
}

/// <summary>Coordinates durable claims and Maxio, which remains the billing system of record.</summary>
public sealed class SubscriptionService
{
    private readonly BillingClaimStore _claims;
    private readonly IMaxioBilling _billing;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly IHostEnvironment? _environment;

    public SubscriptionService(BillingClaimStore claims, IMaxioBilling billing, ILogger<SubscriptionService> logger, IHostEnvironment? environment = null)
    {
        _claims = claims;
        _billing = billing;
        _logger = logger;
        _environment = environment;
    }

    public async Task<PlanListResult> ListPlansAsync(int page, CancellationToken ct)
    {
        ValidatePage(page);
        await VerifySiteAsync(ct);
        var result = await _billing.ListPlansAsync(page, ct);
        return new(result.Items, result.HasMore, result.HasMore ? page + 1 : null);
    }

    public async Task<SubscriptionListResult> ListMineAsync(string userId, int page, CancellationToken ct)
    {
        ValidatePage(page);
        var claim = await _claims.GetAsync(userId, BillingClaimStore.CustomerKind, "", ct);
        if (claim is null)
            return new(Array.Empty<BillingSubscription>(), false, null);
        if (claim.State != BillingClaimStore.Complete || claim.ProviderId is null)
            return new(Array.Empty<BillingSubscription>(), false, null, "pending");
        await VerifySiteAsync(ct);
        var result = await _billing.ListSubscriptionsAsync(claim.ProviderId.Value, page, ct);
        // A provider-side filter is not an authorization boundary.
        if (result.Items.Any(s => s.CustomerId != claim.ProviderId))
            throw new InvalidOperationException("The billing provider returned an unverifiable subscription list.");
        var pending = await _claims.HasPendingSubscriptionsAsync(userId, ct);
        return new(result.Items, result.HasMore, result.HasMore ? page + 1 : null, pending ? "pending" : "complete");
    }

    public async Task<SubscriptionResult> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        if (!request.AcceptInvoice)
            throw new SubscriptionInputException("Accept the manual invoice terms before subscribing.");
        if (!ValidText(request.ProductHandle, 200) || !ValidText(request.FirstName, 100) ||
            !ValidText(request.LastName, 100) || string.IsNullOrWhiteSpace(user.Email) ||
            string.IsNullOrWhiteSpace(user.Id) || user.Id.Length > 128)
            throw new SubscriptionInputException("A valid plan handle, first name, last name and account email are required.");
        string handle = request.ProductHandle.Trim();
        var site = await VerifySiteAsync(ct);
        if (!await IsOfferedAsync(handle, ct))
            throw new SubscriptionInputException("The requested plan is not currently offered.");

        var (customerClaim, newCustomer) = await _claims.TryClaimAsync(user.Id, BillingClaimStore.CustomerKind, "", ct);
        if (newCustomer)
        {
            if (ct.IsCancellationRequested)
            {
                await PersistAsync(t => _claims.RemoveAsync(customerClaim, t));
                ct.ThrowIfCancellationRequested();
            }
            try
            {
                // The reference was created and committed with this claim and has never been dispatched before.
                var created = await _billing.CreateCustomerAsync(request.FirstName.Trim(), request.LastName.Trim(), user.Email!, customerClaim.Reference, ct);
                if (created.Id <= 0 || created.Reference != customerClaim.Reference)
                    throw new InvalidOperationException("The customer response could not be verified.");
                await PersistAsync(t => _claims.CompleteAsync(customerClaim, created.Id, t));
            }
            catch (BillingProviderException ex) when (!ex.OutcomeUnknown)
            {
                await PersistAsync(t => _claims.RemoveAsync(customerClaim, t));
                throw;
            }
            catch (Exception)
            {
                await MarkUnknownSafelyAsync(customerClaim);
                await ReconcileCustomerAsync(customerClaim);
                return new("pending", null);
            }
        }
        if (customerClaim.State != BillingClaimStore.Complete || customerClaim.ProviderId is null)
            return new("pending", null);

        var (subscriptionClaim, newSubscription) = await _claims.TryClaimAsync(user.Id, BillingClaimStore.SubscriptionKind, handle, ct);
        if (!newSubscription)
        {
            if (subscriptionClaim.State != BillingClaimStore.Complete || subscriptionClaim.ProviderId is null)
                return new("pending", null);
            var existing = await _billing.FindSubscriptionAsync(subscriptionClaim.Reference, ct);
            if (!Matches(existing, subscriptionClaim, customerClaim.ProviderId.Value))
                throw new InvalidOperationException("The billing provider returned an unverifiable subscription.");
            return new("complete", existing);
        }
        if (ct.IsCancellationRequested)
        {
            await PersistAsync(t => _claims.RemoveAsync(subscriptionClaim, t));
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerClaim.ProviderId.Value, handle, subscriptionClaim.Reference, site.RelationshipInvoicingEnabled.Value, ct);
            if (!Matches(created, subscriptionClaim, customerClaim.ProviderId.Value))
                throw new InvalidOperationException("The subscription response could not be verified.");
            await PersistAsync(t => _claims.CompleteAsync(subscriptionClaim, created.Id, t));
            return new("complete", created);
        }
        catch (BillingProviderException ex) when (!ex.OutcomeUnknown)
        {
            await PersistAsync(t => _claims.RemoveAsync(subscriptionClaim, t));
            throw;
        }
        catch (Exception)
        {
            await MarkUnknownSafelyAsync(subscriptionClaim);
            var found = await ReconcileSubscriptionAsync(subscriptionClaim, customerClaim.ProviderId.Value);
            return found is null ? new("pending", null) : new("complete", found);
        }
    }

    private async Task<BillingSite> VerifySiteAsync(CancellationToken ct)
    {
        var site = await _billing.GetSiteAsync(ct);
        if (site.RelationshipInvoicingEnabled is null ||
            (_environment is not null && !_environment.IsProduction() && site.Test != true))
            throw new InvalidOperationException("The billing site cannot be verified for this request.");
        return site;
    }

    private async Task<bool> IsOfferedAsync(string handle, CancellationToken ct)
    {
        bool found = false;
        for (int page = 1; page <= 10; page++)
        {
            var result = await _billing.ListPlansAsync(page, ct);
            found |= result.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
            if (!result.HasMore) return found;
        }
        // Even a match is not accepted when the configured offered set cannot be read completely.
        throw new InvalidOperationException("The plan catalog is incomplete; subscription is temporarily unavailable.");
    }

    internal static bool Matches(BillingSubscription? item, BillingClaim claim, int customerId) =>
        item is not null && item.Id > 0 && item.Reference == claim.Reference &&
        item.CustomerId == customerId && item.ProductHandle == claim.ProductHandle &&
        (claim.ProviderId is null || item.Id == claim.ProviderId);

    private async Task MarkUnknownSafelyAsync(BillingClaim claim)
    {
        try { await PersistAsync(t => _claims.MarkUnknownAsync(claim, t)); }
        catch (Exception ex) { _logger.LogWarning("Could not record an uncertain billing outcome ({ErrorType}); claim remains closed.", ex.GetType().Name); }
    }

    private async Task ReconcileCustomerAsync(BillingClaim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var found = await _billing.FindCustomerAsync(claim.Reference, timeout.Token);
            if (found is not null && found.Id > 0 && found.Reference == claim.Reference)
                await PersistAsync(t => _claims.CompleteAsync(claim, found.Id, t));
        }
        catch (Exception ex) { _logger.LogWarning("Customer outcome remains uncertain ({ErrorType}).", ex.GetType().Name); }
    }

    private async Task<BillingSubscription?> ReconcileSubscriptionAsync(BillingClaim claim, int customerId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var found = await _billing.FindSubscriptionAsync(claim.Reference, timeout.Token);
            if (Matches(found, claim, customerId))
            {
                await PersistAsync(t => _claims.CompleteAsync(claim, found!.Id, t));
                return found;
            }
        }
        catch (Exception ex) { _logger.LogWarning("Subscription outcome remains uncertain ({ErrorType}).", ex.GetType().Name); }
        return null;
    }

    private static async Task PersistAsync(Func<CancellationToken, Task> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await action(timeout.Token);
    }
    private static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= maxLength && !value.Any(char.IsControl);
    private static void ValidatePage(int page)
    {
        if (page < 1 || page > 10000) throw new SubscriptionInputException("Page must be between 1 and 10000.");
    }
}
