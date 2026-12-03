using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the system of record; this class only keeps who owns a subscription
/// and the claims that stop one write reaching Maxio twice.
/// </summary>
public partial class MaxioBillingService
{
    private const int PlanPageSize = 200;
    private const int MaxPages = 25;
    private const string BrandFamilyPrefix = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaimService _claims;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, MaxioClaimService claims, CatalogContext db,
        UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _db = db;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlansResult> ListPlansAsync(CancellationToken ct) => Guard(async () =>
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PlanPageSize },
                cancellationToken: ct);
            if (batch.Count == 0) break;
            plans.AddRange(batch.Select(b => b.Product)
                .Where(p => p.ArchivedAt is null && p.Id is not null && p.Handle is not null)
                .Select(ToPlan));
            if (batch.Count < PlanPageSize) break;
        }
        return new PlansResult(plans, truncated);
    });

    private async Task<PlanDto> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var offered = await ListPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private static PlanDto ToPlan(Product p)
    {
        int? brandId = null;
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle is not null && familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(BrandFamilyPrefix.Length), out var id))
            brandId = id;
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value, brandId, null);
    }

    // ------------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) => Guard(async () =>
    {
        var user = await RequireUserAsync(userName);
        var plan = await RequirePlanAsync(planHandle, ct);
        var key = $"subscribe:{user.Id}:{plan.Handle}";

        // A second subscribe to the same plan answers with the first subscription.
        var earlier = await _claims.ReadSettledAsync(key, ct);
        if (earlier is not null && int.TryParse(earlier, out var earlierId))
        {
            var current = await ReadSubscriptionAsync(earlierId, ct);
            if (current.State == SubscriptionState.Canceled)
                throw new BillingException(409, "This plan was cancelled; restart that subscription or switch it to another plan instead.");
        }

        var outcome = await _claims.RunAsync(key, async token =>
        {
            var customerId = await GetOrCreateCustomerAsync(user, token);
            var method = await PickCollectionMethodAsync(token);
            var reference = $"eshop:{user.Id}:{plan.Handle}";
            MaxioAdvancedBilling.Models.Subscription created;
            try
            {
                created = (await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: token)).Subscription;
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            {
                throw SdkErrors.FromApi(ex, ex.Error.TryGetErrorListResponse1(out var body) ? SdkErrors.Join(body.Errors) : null);
            }
            catch (ApiException ex)
            {
                throw SdkErrors.FromApi(ex, null);
            }
            catch (SdkConnectionException)
            {
                // The write may have landed: look it up by the reference we sent.
                var found = await FindByReferenceAsync(reference, token);
                if (found is null) throw new BillingException(502, "The billing system did not confirm the subscription; nothing was created.");
                created = found;
            }

            _db.MaxioSubscriptionOwners.Add(new MaxioSubscriptionOwner
            {
                SubscriptionId = created.Id!.Value,
                OwnerUserId = user.Id,
                PlanHandle = plan.Handle,
            });
            await _db.SaveChangesAsync(token);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for claim {Claim}", created.Id, key);
            return created.Id.Value.ToString(CultureInfo.InvariantCulture);
        }, ct);

        var id = int.Parse(RequireResult(outcome), CultureInfo.InvariantCulture);
        return ToDto(await ReadSubscriptionAsync(id, ct));
    });

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct)).Subscription;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<CollectionMethod> PickCollectionMethodAsync(CancellationToken ct)
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        return site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<int> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var outcome = await _claims.RunAsync($"customer:{user.Id}", async token =>
        {
            var existing = await ReadCustomerAsync(user.Id, token);
            if (existing is not null) return existing.Value.ToString(CultureInfo.InvariantCulture);

            var email = user.Email ?? user.UserName ?? user.Id;
            var first = (user.UserName ?? email).Split('@')[0];
            try
            {
                var created = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user.Id },
                        },
                    }, cancellationToken: token);
                return created.Customer.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
            {
                // Refused because the reference exists now, or the write may have landed: re-read by the same reference.
                var winner = await ReadCustomerAsync(user.Id, token);
                if (winner is not null) return winner.Value.ToString(CultureInfo.InvariantCulture);
                if (ex is ApiException api) throw SdkErrors.FromApi(api, null);
                throw new BillingException(502, "The billing system did not confirm the customer.", ex);
            }
        }, ct);
        return int.Parse(RequireResult(outcome), CultureInfo.InvariantCulture);
    }

    private async Task<int?> ReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ read

    public Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct) => Guard(async () =>
    {
        await RequireOwnedAsync(userName, subscriptionId);
        return ToDto(await ReadSubscriptionAsync(subscriptionId, ct));
    });

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex)
        {
            throw SdkErrors.FromApi(ex, null);
        }
    }

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s)
    {
        // The shopper owes nothing when the balance Maxio reports is zero or a credit.
        var balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, balance <= 0, balance,
            s.NextAssessmentAt, s.CanceledAt);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new BillingException(401, "The signed-in user could not be identified.");
    }

    private async Task<MaxioSubscriptionOwner> RequireOwnedAsync(string? userName, int subscriptionId)
    {
        var user = await RequireUserAsync(userName);
        var owner = await _db.MaxioSubscriptionOwners.AsNoTracking()
            .FirstOrDefaultAsync(o => o.SubscriptionId == subscriptionId && o.OwnerUserId == user.Id);
        // Someone else's subscription looks exactly like one that does not exist.
        return owner ?? throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
    }

    private static string RequireResult(ClaimOutcome outcome) =>
        outcome.Result ?? throw new BillingException(202, "The billing system has not confirmed the outcome yet; check the subscription shortly.");

    private async Task<T> Guard<T>(Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogWarning(ex, "Maxio refused a call");
            throw SdkErrors.FromApi(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio did not answer in time");
            throw new BillingException(502, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio could not be reached");
            throw new BillingException(502, "The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }
}
