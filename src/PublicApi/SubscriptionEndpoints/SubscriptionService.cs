using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService(CatalogContext db, BillingGateway gateway, MaxioSettings settings,
    IHostEnvironment environment, ILogger<SubscriptionService> logger)
{
    private string Hash(params string[] parts)
    {
        // Length-prefix components so distinct identities cannot produce the same input.
        var input = string.Concat(parts.Select(x => $"{x.Length}:{x}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }
    // A proxy/BaseUrl change must not change the identity of a customer at the same site.
    private string SiteKey => settings.Subdomain.ToLowerInvariant();
    private async Task<Site> ReadSite(CancellationToken ct)
    {
        var site = (await gateway.Site(ct)).Site;
        if (!string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase))
            throw new BillingProblem(503, "The billing site does not match the configured subdomain.");
        return site;
    }
    private string CustomerReference(string userId) => "eshop-c-" + Hash(SiteKey, userId);
    private string SubscriptionReference(string userId, string product) => "eshop-s-" + Hash(SiteKey, userId, product);
    private string Key(string kind, string userId, string product = "") => Hash(SiteKey, kind, userId, product);

    public async Task<object> Plans(CancellationToken ct, int page = 1)
    {
        ValidatePage(page);
        var site = await ReadSite(ct);
        var products = await gateway.Products(ct, page);
        if (products.IsPartial) logger.LogWarning("The billing plan list reached its page cap.");
        return new { items = products.Items.Select(p => new { handle = p.Handle, name = p.Name, priceInCents = p.PriceInCents, currency = site.Currency, interval = p.Interval, intervalUnit = p.IntervalUnit?.Value, requiresPaymentMethod = p.RequireCreditCard }), isPartial = products.IsPartial, continuationPage = products.ContinuationPage };
    }

    public async Task<SubscribeResult> Subscribe(ApplicationUser user, string productHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(productHandle) || productHandle.Length > 200)
            throw new BillingProblem(400, "A valid product handle is required.");
        var site = await ReadSite(ct);
        if (!environment.IsProduction() && site.Test != true)
            throw new BillingProblem(503, "The billing site could not be verified as a sandbox.");
        if (site.RelationshipInvoicingEnabled == null)
            throw new BillingProblem(503, "The billing site's invoicing mode is unavailable.");
        var collectionMethod = site.RelationshipInvoicingEnabled.Value
            ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice;
        var products = await gateway.Products(ct);
        if (products.IsPartial) throw new BillingProblem(503, "The plan list is incomplete; please try again later.");
        if (!products.Items.Any(x => string.Equals(x.Handle, productHandle, StringComparison.Ordinal)))
            throw new BillingProblem(400, "The selected plan is not available.");
        if (string.IsNullOrWhiteSpace(user.Email)) throw new BillingProblem(400, "The account must have an email address.");

        var customer = await EnsureCustomer(user, ct);
        if (customer == null) return new(null, true);

        var reference = SubscriptionReference(user.Id, productHandle);
        var (claim, acquired) = await Claim(new SubscriptionClaim { Id = Key("subscription", user.Id, productHandle), Kind = "subscription", UserId = user.Id, ProductHandle = productHandle, Reference = reference, UpdatedAt = DateTimeOffset.UtcNow }, ct);
        if (!acquired)
        {
            var known = await FindMatchingSubscription(claim, ct);
            if (known != null) { await Complete(claim, known.Id!.Value, ct); return new(ToView(known), false); }
            return new(null, true);
        }

        // The lookup precedes a first send, and a lookup failure is never interpreted as absence.
        Subscription? existing;
        try { existing = await FindMatchingSubscription(claim, ct); }
        catch { await ReleaseBeforeSend(claim); throw; }
        if (existing != null) { await Complete(claim, existing.Id!.Value, ct); return new(ToView(existing), false); }
        try
        {
            var created = await gateway.CreateSubscription(CustomerReference(user.Id), productHandle, reference, collectionMethod, ct);
            if (Matches(claim, created))
            {
                await Complete(claim, created!.Id!.Value, CancellationToken.None);
                return new(ToView(created), false);
            }
            return await UnknownSubscription(claim);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            if (ex.Error.TryGetErrorListResponseModel(out var details))
            {
                var safeWords = new[] { "customer", "reference", "product", "payment", "profile", "credit", "card", "required", "invalid", "cannot", "must", "site", "subscription", "collection", "method", "currency", "invoice", "already", "exists", "blank", "missing", "handle", "price", "address", "tax", "gateway", "enabled", "configured", "maximum", "length", "characters", "too", "long" };
                var categories = safeWords.Where(word => details.Errors.Any(error => error.Contains(word, StringComparison.OrdinalIgnoreCase)));
                logger.LogWarning("Subscription validation categories: {Categories}", string.Join(", ", categories));
            }
            var reconciled = await UnknownSubscription(claim);
            if (!reconciled.Pending) return reconciled;
            throw new BillingProblem(422, "The billing provider could not complete the subscription; its outcome is being checked.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Subscription creation has an uncertain outcome ({FailureType}).", ex.GetType().Name);
            return await UnknownSubscription(claim);
        }
    }

    public async Task<object> Mine(ApplicationUser user, CancellationToken ct, int page = 1)
    {
        ValidatePage(page);
        await ReadSite(ct);
        var claim = await db.SubscriptionClaims.FindAsync(new object[] { Key("customer", user.Id) }, ct);
        if (claim == null) return new { items = Array.Empty<SubscriptionView>(), isPartial = false, continuationPage = (int?)null };
        if (claim.ProviderId == null) await Reconcile(claim, ct);
        if (claim.ProviderId == null) return new { items = Array.Empty<SubscriptionView>(), isPartial = false, continuationPage = (int?)null, pending = true };
        var list = await gateway.Subscriptions(claim.ProviderId.Value, ct, page);
        if (list.IsPartial) logger.LogWarning("The billing subscription list reached its page cap.");
        return new { items = list.Items.Select(ToView), isPartial = list.IsPartial, continuationPage = list.ContinuationPage };
    }

    private async Task<Customer?> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var (claim, acquired) = await Claim(new SubscriptionClaim { Id = Key("customer", user.Id), Kind = "customer", UserId = user.Id, Reference = reference, UpdatedAt = DateTimeOffset.UtcNow }, ct);
        if (!acquired)
        {
            var found = await gateway.CustomerByReference(reference, ct);
            if (found?.Id is int id && found.Reference == reference) { await Complete(claim, id, ct); return found; }
            return null;
        }
        Customer? customer;
        try { customer = await gateway.CustomerByReference(reference, ct); }
        catch { await ReleaseBeforeSend(claim); throw; }
        if (customer?.Id is int existingId && customer.Reference == reference) { await Complete(claim, existingId, ct); return customer; }
        if (customer != null) { await MarkUnknown(claim); return null; }
        try
        {
            var created = await gateway.CreateCustomer(reference, user.Email!, ct);
            if (created.Id is int id && created.Reference == reference) { await Complete(claim, id, CancellationToken.None); return created; }
            return await UnknownCustomer(claim);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A reference conflict can mean the customer already exists; reconcile before releasing.
            var found = await UnknownCustomer(claim);
            if (found != null) return found;
            throw new BillingProblem(422, "The billing provider rejected the customer details.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Customer creation has an uncertain outcome ({FailureType}).", ex.GetType().Name);
            return await UnknownCustomer(claim);
        }
    }

    private async Task<(SubscriptionClaim Claim, bool Acquired)> Claim(SubscriptionClaim claim, CancellationToken ct)
    {
        db.SubscriptionClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException)
        {
            db.Entry(claim).State = EntityState.Detached;
            var prior = await db.SubscriptionClaims.SingleOrDefaultAsync(x => x.Id == claim.Id, ct);
            if (prior == null) throw;
            return (prior, false);
        }
    }

    private async Task Complete(SubscriptionClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId; claim.State = "Complete"; claim.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
    private async Task MarkUnknown(SubscriptionClaim claim)
    {
        claim.State = "Unknown"; claim.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }
    private async Task RemoveClaim(SubscriptionClaim claim) { db.SubscriptionClaims.Remove(claim); await db.SaveChangesAsync(CancellationToken.None); }
    private Task ReleaseBeforeSend(SubscriptionClaim claim) => RemoveClaim(claim);

    private bool Matches(SubscriptionClaim claim, Subscription? subscription) =>
        subscription?.Id != null && subscription.Reference == claim.Reference &&
        subscription.Customer?.Reference == CustomerReference(claim.UserId) &&
        subscription.Product?.Handle == claim.ProductHandle;
    private async Task<Subscription?> FindMatchingSubscription(SubscriptionClaim claim, CancellationToken ct)
    {
        var found = await gateway.SubscriptionByReference(claim.Reference, ct);
        if (found != null && !Matches(claim, found)) throw new BillingProblem(502, "The billing provider returned an inconsistent subscription.");
        return found;
    }
    private async Task<Customer?> UnknownCustomer(SubscriptionClaim claim)
    {
        await MarkUnknown(claim);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var found = await gateway.CustomerByReference(claim.Reference, timeout.Token);
            if (found?.Id is int id && found.Reference == claim.Reference) { await Complete(claim, id, CancellationToken.None); return found; }
        }
        catch (Exception ex) { logger.LogWarning("Customer reconciliation deferred ({FailureType}).", ex.GetType().Name); }
        return null;
    }
    private async Task<SubscribeResult> UnknownSubscription(SubscriptionClaim claim)
    {
        await MarkUnknown(claim);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var found = await FindMatchingSubscription(claim, timeout.Token);
            if (found?.Id is int id) { await Complete(claim, id, CancellationToken.None); return new(ToView(found), false); }
        }
        catch (Exception ex) { logger.LogWarning("Subscription reconciliation deferred ({FailureType}).", ex.GetType().Name); }
        return new(null, true);
    }

    public async Task Reconcile(SubscriptionClaim claim, CancellationToken ct)
    {
        if (claim.State == "Complete") return;
        await ReadSite(ct);
        if (claim.Kind == "customer")
        {
            var customer = await gateway.CustomerByReference(claim.Reference, ct);
            if (customer?.Id is int id && customer.Reference == claim.Reference) await Complete(claim, id, ct);
        }
        else if (claim.Kind == "subscription")
        {
            var subscription = await FindMatchingSubscription(claim, ct);
            if (subscription?.Id is int id) await Complete(claim, id, ct);
        }
    }

    private static void ValidatePage(int page)
    {
        if (page < 1 || page > int.MaxValue - 100) throw new BillingProblem(400, "The page number is invalid.");
    }

    private static SubscriptionView ToView(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
}

public sealed record SubscriptionView(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed record SubscribeResult(SubscriptionView? Subscription, bool Pending);
public sealed class BillingProblem(int status, string message) : Exception(message) { public int Status { get; } = status; }
