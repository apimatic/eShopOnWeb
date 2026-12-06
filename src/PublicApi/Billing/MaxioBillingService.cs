using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; nothing is cached or faked.
/// Plans, subscribing, reading and lifecycle live here; admin and usage in the other partial file.
/// </summary>
public partial class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxProductPages = 50;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaims claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ identity

    /// <summary>The Maxio customer reference for the caller: the normalized JWT name claim.</summary>
    public static string CallerReference(System.Security.Claims.ClaimsPrincipal user)
    {
        var name = user.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return Normalize(name);
    }

    private static string Normalize(string s) => s.Trim().ToLowerInvariant();

    // ------------------------------------------------------------------ plans

    public async Task<PlanListResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var (offered, truncated) = await Guard(() => OfferedAsync(cts.Token), ct);
        return new PlanListResponse(offered.Select(ToPlanDto).ToList(), truncated);
    }

    private async Task<(List<Product> Plans, bool Truncated)> OfferedAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        var truncated = true;
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: ct);
            foreach (var r in batch)
            {
                var p = r.Product;
                if (p == null || p.ArchivedAt != null || p.RequireCreditCard == true) continue;
                if (p.ProductFamily?.ArchivedAt != null) continue;
                if (string.IsNullOrEmpty(p.Handle) || p.Id == null) continue;
                plans.Add(p);
            }
            if (batch.Count < PageSize) { truncated = false; break; }
        }
        return (plans, truncated);
    }

    private async Task<Product> OfferedByHandleAsync(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await OfferedAsync(ct);
        var hit = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (hit != null) return hit;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the requested plan.");
        throw new BillingException(422, $"Plan '{handle}' is not one of the plans offered.");
    }

    private static PlanDto ToPlanDto(Product p) => new(
        p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m,
        p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var cts = Bounded(ct);
        var t = cts.Token;

        return await Guard(async () =>
        {
            await OfferedByHandleAsync(planHandle, t);

            await using var claim = await _claims.AcquireAsync($"sub-create:{caller}:{planHandle}",
                "A subscription to this plan is already being created.", t);

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customerId = await EnsureCustomerAsync(caller, t);

            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = claim.Token
                }
            };
            body.AdditionalProperties.Set("uniqueness_token", claim.Token);

            var created = await Write(
                async () => (await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest { Body = body },
                    cancellationToken: t)).Subscription,
                async () => await FindByReferenceAsync(claim.Token, t));
            if (created?.Id == null) throw new BillingException(502, "Maxio returned no subscription.");
            return await ToDtoAsync(created, t);
        }, ct);
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>) { return null; }
    }

    private async Task<int> EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        var existing = await ReadCustomerAsync(caller, ct);
        if (existing?.Id != null) return existing.Id.Value;

        BillingClaims.ClaimHandle claim;
        try
        {
            claim = await _claims.AcquireAsync($"customer:{caller}", "Your billing profile is being created.", ct);
        }
        catch (BillingException)
        {
            // another request is creating it: use its result
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                var again = await ReadCustomerAsync(caller, ct);
                if (again?.Id != null) return again.Id.Value;
            }
            throw;
        }
        await using (claim)
        {
            var (first, last, email) = DeriveName(caller);
            var created = await Write(
                async () => (await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first, LastName = last, Email = email, Reference = caller
                            }
                        }
                    }, cancellationToken: ct)).Customer,
                async () => await ReadCustomerAsync(caller, ct));
            if (created?.Id == null) throw new BillingException(502, "Maxio returned no customer.");
            return created.Id.Value;
        }
    }

    private async Task<Customer?> ReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static (string First, string Last, string Email) DeriveName(string caller)
    {
        var at = caller.IndexOf('@');
        var local = at > 0 ? caller[..at] : caller;
        var email = at > 0 && at < caller.Length - 1 ? caller : $"{Slug(caller, "shopper")}@example.invalid";
        return (string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper", email);
    }

    // ------------------------------------------------------------------ read

    public async Task<SubscriptionDto> GetAsync(string caller, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(async () =>
        {
            var sub = await OwnedAsync(caller, id, cts.Token);
            return await ToDtoAsync(sub, cts.Token);
        }, ct);
    }

    private async Task<Subscription> OwnedAsync(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct)
                  ?? throw new BillingException(404, "Subscription not found.");
        var owner = sub.Customer?.Reference;
        if (owner == null || !string.Equals(Normalize(owner), caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var (paid, incomplete) = await IsPaidAsync(s, ct);
        return new SubscriptionDto(
            s.Id!.Value, s.State?.Value, s.State == SubscriptionState.OnHold, paid, incomplete,
            s.Product?.Handle, s.Product?.Name, s.BalanceInCents, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>Owes nothing: balance is zero and no open invoice of the subscription has an amount due.</summary>
    private async Task<(bool Paid, bool Incomplete)> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return (false, false);
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var batch = (await _client.Invoices.ListInvoices(
                new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize
                }, cancellationToken: ct)).Invoices;
            foreach (var inv in batch)
            {
                if (inv.SubscriptionId != null && inv.SubscriptionId != s.Id) continue;
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due))
                    return (false, true);
                if (due > 0) return (false, false);
            }
            if (batch.Count < PageSize) return (true, false);
        }
        return (false, true); // never optimistic when the check was cut short
    }

    // ------------------------------------------------------------------ lifecycle

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        Lifecycle(caller, id, ct,
            guard: s =>
            {
                if (s.State == SubscriptionState.OnHold) throw new BillingException(409, "The subscription is already paused.");
                if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing && s.State != SubscriptionState.PastDue)
                    throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be paused.");
                if (s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                    throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
            },
            call: (s, t) => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            settled: s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        Lifecycle(caller, id, ct,
            guard: s =>
            {
                if (s.State != SubscriptionState.OnHold)
                    throw new BillingException(409, "Only a paused subscription can be resumed.");
            },
            call: (s, t) => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            settled: s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        Lifecycle(caller, id, ct,
            guard: s =>
            {
                if (s.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
                if (s.State == SubscriptionState.Expired) throw new BillingException(409, "The subscription has expired.");
            },
            call: (s, t) => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            settled: s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        Lifecycle(caller, id, ct,
            guard: s =>
            {
                if (s.State != SubscriptionState.Canceled)
                    throw new BillingException(409, "Only a cancelled subscription can be restarted.");
            },
            call: (s, t) => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // keep what the shopper still owes instead of silently clearing it
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: t),
            settled: s => s.State != SubscriptionState.Canceled);

    public async Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            var current = await OwnedAsync(caller, id, t);
            await OfferedByHandleAsync(planHandle, t);
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription is already on this plan.");

            await using var claim = await _claims.AcquireAsync($"sub:{id}", "Another change to this subscription is in progress.", t);
            var updated = await Write(
                async () => (await _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
                    }, cancellationToken: t)).Subscription,
                async () =>
                {
                    var s = await ReadSubscriptionAsync(id, t);
                    return s?.Product?.Handle == planHandle ? s : null;
                });
            // read back: the page must show the plan the shopper is now on
            var after = await ReadSubscriptionAsync(id, t) ?? updated;
            return await ToDtoAsync(after!, t);
        }, ct);
    }

    private async Task<SubscriptionDto> Lifecycle(string caller, int id, CancellationToken ct,
        Action<Subscription> guard,
        Func<Subscription, CancellationToken, Task<SubscriptionResponse>> call,
        Func<Subscription, bool> settled)
    {
        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            var current = await OwnedAsync(caller, id, t);
            guard(current);
            await using var claim = await _claims.AcquireAsync($"sub:{id}", "Another change to this subscription is in progress.", t);
            var result = await Write(
                async () => (await call(current, t)).Subscription,
                async () =>
                {
                    var s = await ReadSubscriptionAsync(id, t);
                    return s != null && settled(s) ? s : null;
                });
            var after = await ReadSubscriptionAsync(id, t) ?? result;
            return await ToDtoAsync(after!, t);
        }, ct);
    }
}
