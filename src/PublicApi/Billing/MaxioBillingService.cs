using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Raised when the connection to Maxio failed (or its 2xx body was unreadable): the write may have landed.</summary>
public class MaxioTransportException : MaxioProblemException
{
    public MaxioTransportException(int statusCode, string message, Exception? inner = null)
        : base(statusCode, message, inner) { }
}

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every outcome the app cannot carry out
/// surfaces as a <see cref="MaxioProblemException"/> carrying a 4xx/5xx and a reason.
/// </summary>
public class MaxioBillingService
{
    public const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(3);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var (plans, complete) = await ReadOfferedPlansAsync(cts.Token);
        return new ListPlansResponse { Plans = plans, Complete = complete };
    }

    private async Task<(List<PlanDto> Plans, bool Complete)> ReadOfferedPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var plan = ToPlan(item.Product);
                if (plan != null && item.Product!.ArchivedAt == null) plans.Add(plan);
            }
            if (batch.Count < PAGE_SIZE)
            {
                complete = true;
                break;
            }
        }
        return (plans, complete);
    }

    private static PlanDto? ToPlan(Product? p)
    {
        var family = p?.ProductFamily;
        if (p == null || family?.Handle == null || !family.Handle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal))
            return null;
        if (!int.TryParse(family.Handle[BRAND_FAMILY_PREFIX.Length..], out var brandId)) return null;
        return new PlanDto
        {
            PlanId = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            BrandId = brandId,
            BrandName = family.Name ?? string.Empty
        };
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioProblemException(400, "planHandle is required.");
        var (plans, complete) = await ReadOfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (!complete)
            throw new MaxioProblemException(502, "The plan list is too large to verify the plan right now; try again later.");
        throw new MaxioProblemException(400, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var plan = await RequireOfferedPlanAsync(planHandle, token);

        var claimKey = $"{userName}/{plan.Handle}";
        var claimId = await ClaimAsync("subscribe", claimKey, "a subscribe to this plan is already in progress", token);
        var keepClaim = false;
        try
        {
            var customerId = await EnsureCustomerAsync(userName, token);

            var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var existing = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && IsLive(s.Subscription.State)))
                throw new MaxioProblemException(409, "You already hold a subscription to this plan.");

            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = claimId
                }
            };

            Subscription? created;
            try
            {
                created = (await Call(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = body }, cancellationToken: token))).Subscription;
            }
            catch (MaxioTransportException ex)
            {
                // outcome unknown: look the write up by the reference we sent
                var found = await TryFindByReferenceAsync(claimId, token);
                if (found == null)
                {
                    keepClaim = true; // unknown: the claim stays until it goes stale
                    throw new MaxioProblemException(504,
                        "Maxio did not answer; the subscription may or may not have been created. Check your subscriptions before retrying.", ex);
                }
                created = found;
            }

            _logger.LogInformation("Subscribed {User} to {Plan}: subscription {Id}", userName, plan.Handle, created?.Id);
            return ToDto(created ?? throw new MaxioProblemException(502, "Maxio returned no subscription."));
        }
        finally
        {
            if (!keepClaim) await ReleaseAsync("subscribe", claimKey);
        }
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError>) { return null; }
        catch (SdkException) { return null; }
    }

    private static bool IsLive(SubscriptionState? state) =>
        state != SubscriptionState.Canceled && state != SubscriptionState.Expired && state != SubscriptionState.FailedToCreate;

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userName, ct);
        if (customer?.Id != null) return customer.Id.Value;

        var claimId = await TryClaimQuietAsync("customer", userName);
        if (claimId == null)
        {
            // someone else is creating it; give them a moment, then use theirs
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                customer = await FindCustomerAsync(userName, ct);
                if (customer?.Id != null) return customer.Id.Value;
            }
            throw new MaxioProblemException(409, "Your customer record is being created; try again shortly.");
        }

        try
        {
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : $"{userName}@example.com");
            var local = email.Split('@')[0];
            var body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? userName : local,
                    LastName = "Customer",
                    Email = email,
                    Reference = userName
                }
            };
            try
            {
                var created = await Call(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest { Body = body }, cancellationToken: ct));
                return created.Customer?.Id ?? throw new MaxioProblemException(502, "Maxio returned no customer id.");
            }
            catch (MaxioTransportException ex)
            {
                customer = await FindCustomerAsync(userName, ct);
                if (customer?.Id != null) return customer.Id.Value;
                throw new MaxioProblemException(504, "Maxio did not answer while creating your customer record.", ex);
            }
        }
        finally
        {
            await ReleaseAsync("customer", userName);
        }
    }

    private async Task<Customer?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct))).Customer;
        }
        catch (MaxioProblemException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------ subscription page

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return ToDto(await ReadOwnedAsync(userName, id, cts.Token));
    }

    private async Task<Subscription> ReadOwnedAsync(string? userName, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (MaxioProblemException ex) when (ex.StatusCode == 404)
        {
            throw NotFound();
        }
        if (sub == null) throw NotFound();
        if (userName != null && !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw NotFound();
        return sub;
    }

    private static MaxioProblemException NotFound() => new(404, "Subscription not found.");

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents == null)
            throw new MaxioProblemException(502, "Maxio did not report the subscription balance.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents.Value,
            Paid = s.BalanceInCents.Value <= 0,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
    }

    // ------------------------------------------------------ state transitions

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, s =>
            {
                if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
                    return $"A subscription in state '{s.State?.Value}' cannot be paused.";
                if (s.NextAssessmentAt != null && s.NextAssessmentAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                    return "A subscription cannot be paused within 24 hours of its next billing.";
                return null;
            },
            (sid, t) => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = sid }, cancellationToken: t),
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, s =>
                s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            (sid, t) => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = sid }, cancellationToken: t),
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, s =>
                s.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null,
            (sid, t) => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = sid,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: t),
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, s =>
                s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded
                    ? null
                    : "Only a cancelled subscription can be restarted.",
            (sid, t) => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = sid,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: t),
            s => s.State != SubscriptionState.Canceled, ct);

    private async Task<SubscriptionDto> TransitionAsync(string? userName, int id,
        Func<Subscription, string?> refuse,
        Func<int, CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> achieved, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await ReadOwnedAsync(userName, id, token);
        var reason = refuse(sub);
        if (reason != null) throw new MaxioProblemException(409, reason);

        var key = id.ToString(CultureInfo.InvariantCulture);
        await ClaimAsync("sub-transition", key, "another change to this subscription is in progress", token);
        try
        {
            try
            {
                var result = await Call(() => write(id, token));
                return ToDto(result.Subscription ?? throw new MaxioProblemException(502, "Maxio returned no subscription."));
            }
            catch (MaxioTransportException ex)
            {
                var again = await TryReadAsync(id, token);
                if (again != null && achieved(again)) return ToDto(again);
                throw new MaxioProblemException(504,
                    again == null
                        ? "Maxio did not answer; the outcome of the change is unknown. Check the subscription before retrying."
                        : "Maxio did not answer and the change did not take effect.", ex);
            }
        }
        finally
        {
            await ReleaseAsync("sub-transition", key);
        }
    }

    private async Task<Subscription?> TryReadAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (SdkException) { return null; }
    }

    // ------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await ReadOwnedAsync(userName, id, token);
        var plan = await RequireOfferedPlanAsync(planHandle, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new MaxioProblemException(409, "The subscription is already on that plan.");

        var key = id.ToString(CultureInfo.InvariantCulture);
        await ClaimAsync("sub-transition", key, "another change to this subscription is in progress", token);
        try
        {
            var live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
            try
            {
                if (live)
                {
                    await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: token));
                }
                else
                {
                    await Call(() => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: token));
                }
            }
            catch (MaxioTransportException ex)
            {
                var again = await TryReadAsync(id, token);
                if (again?.Product?.Handle != plan.Handle)
                    throw new MaxioProblemException(504,
                        again == null
                            ? "Maxio did not answer; the outcome of the switch is unknown. Check the subscription before retrying."
                            : "Maxio did not answer and the plan was not switched.", ex);
            }

            var after = await ReadOwnedAsync(userName, id, token);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new MaxioProblemException(409, "Maxio accepted the request but the subscription is still on its previous plan.");
            return ToDto(after);
        }
        finally
        {
            await ReleaseAsync("sub-transition", key);
        }
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> UsageAsync(string userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new MaxioProblemException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        using var cts = Bounded(ct);
        var token = cts.Token;
        await ReadOwnedAsync(userName, id, token);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new UsageDto { Date = dateText! };

        foreach (var item in components)
        {
            var c = item.Component;
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;

            decimal sum = 0;
            var done = false;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE
                    }, cancellationToken: token));
                foreach (var u in batch)
                {
                    var usage = u.Usage;
                    if (usage?.CreatedAt == null) continue;
                    // the upper bound is inclusive of midnight: keep only rows of the picked day
                    if (DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != date) continue;
                    sum += ReadQuantity(usage.Quantity);
                }
                if (batch.Count < PAGE_SIZE)
                {
                    done = true;
                    break;
                }
            }
            if (!done) result.Complete = false;
            result.Components.Add(new UsageComponentDto
            {
                ComponentId = componentId,
                Name = c.Name,
                UnitName = c.UnitName,
                Quantity = sum
            });
            result.Total += sum;
        }
        return result;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioProblemException(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------- admin: plans

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioProblemException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw new MaxioProblemException(400, "monthlyPrice is required and cannot be negative.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new MaxioProblemException(400, "monthlyPrice can have at most two decimal places.");
        if (brandId == null) throw new MaxioProblemException(400, "brandId is required.");

        using var cts = Bounded(ct);
        var token = cts.Token;

        var brand = await _brands.GetByIdAsync(brandId.Value, token);
        if (brand == null) throw new MaxioProblemException(400, $"Brand {brandId} is not in the catalog.");

        var handle = Slug(name) + "-b" + brandId.Value.ToString(CultureInfo.InvariantCulture);
        var claimId = await ClaimAsync("plan", handle, "a plan with this name and brand is being created", token);
        try
        {
            var familyId = await EnsureBrandFamilyAsync(brand, token);

            var body = new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle
                    }
                }
            };

            Product? product;
            try
            {
                product = (await Call(() => _client.Products.CreateProduct(body, cancellationToken: token))).Product;
            }
            catch (MaxioTransportException ex)
            {
                product = await TryReadProductByHandleAsync(handle, token)
                    ?? throw new MaxioProblemException(504, "Maxio did not answer; the plan may or may not exist. Check the plan list before retrying.", ex);
            }
            catch (MaxioProblemException ex) when (ex.StatusCode == 422)
            {
                if (await TryReadProductByHandleAsync(handle, token) != null)
                    throw new MaxioProblemException(409, $"A plan '{handle}' already exists.", ex);
                throw;
            }
            return ToPlan(product) ?? throw new MaxioProblemException(502, "Maxio returned an unreadable plan.");
        }
        finally
        {
            await ReleaseAsync("plan", handle);
        }
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug.Length > 60 ? slug[..60] : slug;
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (SdkException) { return null; }
    }

    private async Task<int> EnsureBrandFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var familyHandle = BRAND_FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        var found = await FindFamilyAsync(familyHandle, ct);
        if (found?.Id != null) return found.Id.Value;

        await ClaimAsync("family", familyHandle, "the brand's plan family is being created", ct);
        try
        {
            try
            {
                var created = await Call(() => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                        }
                    }, cancellationToken: ct));
                return created.ProductFamily?.Id ?? throw new MaxioProblemException(502, "Maxio returned no product family id.");
            }
            catch (MaxioTransportException ex)
            {
                found = await FindFamilyAsync(familyHandle, ct);
                if (found?.Id != null) return found.Id.Value;
                throw new MaxioProblemException(504, "Maxio did not answer while creating the brand family.", ex);
            }
        }
        finally
        {
            await ReleaseAsync("family", familyHandle);
        }
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await Call(() => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new MaxioProblemException(400, "currency is required.");
        if (price == null || price < 0) throw new MaxioProblemException(400, "price is required and cannot be negative.");
        currency = currency.Trim().ToUpperInvariant();

        using var cts = Bounded(ct);
        var token = cts.Token;

        Product? product;
        try
        {
            product = (await Call(() => _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        }
        catch (MaxioProblemException ex) when (ex.StatusCode == 404)
        {
            throw new MaxioProblemException(404, "Plan not found.");
        }
        if (product == null || ToPlan(product) == null || product.ArchivedAt != null)
            throw new MaxioProblemException(404, "Plan not found.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
        if (site?.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<string> enabled = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
            throw new MaxioProblemException(400, enabled.Count == 0
                ? $"Currency '{currency}' cannot be priced: no additional currency is enabled on the billing site."
                : $"Currency '{currency}' is not enabled on the billing site. Enabled: {string.Join(", ", enabled)}.");
        }
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new MaxioProblemException(400, "That is the plan's primary currency; set its price on the plan itself.");

        var pricePointId = product.DefaultProductPricePointId
            ?? throw new MaxioProblemException(502, "The plan has no default price point.");

        var claimKey = $"{pricePointId}/{currency}";
        await ClaimAsync("currency", claimKey, "a price in this currency is being set", token);
        try
        {
            var point = await ReadPricePointAsync(pricePointId, token);
            var existing = point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            try
            {
                if (existing?.Id != null)
                {
                    await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }]
                            }
                        }, cancellationToken: token));
                }
                else
                {
                    if (decimal.Truncate(price.Value) != price.Value)
                        throw new MaxioProblemException(400, "A new currency price must be a whole number of currency units.");
                    await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = currency,
                                        Price = (int)price.Value,
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                ]
                            }
                        }, cancellationToken: token));
                }
            }
            catch (MaxioTransportException ex)
            {
                var again = await ReadPricePointAsync(pricePointId, token);
                if (again?.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) != true)
                    throw new MaxioProblemException(504, "Maxio did not answer; the price may or may not have been set.", ex);
            }

            var final = await ReadPricePointAsync(pricePointId, token);
            var stored = final?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = stored?.Price };
        }
        finally
        {
            await ReleaseAsync("currency", claimKey);
        }
    }

    private async Task<ProductPricePoint?> ReadPricePointAsync(int pricePointId, CancellationToken ct)
    {
        var resp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(pricePointId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct));
        return resp.PricePoint;
    }

    // ------------------------------------------------- admin: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new MaxioProblemException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        if (at <= DateTimeOffset.UtcNow)
            throw new MaxioProblemException(400, "The next billing date must be in the future.");

        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await ReadOwnedAsync(null, id, token);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new MaxioProblemException(409, $"The next billing date of a subscription in state '{sub.State?.Value}' cannot be set.");

        var key = id.ToString(CultureInfo.InvariantCulture);
        await ClaimAsync("sub-transition", key, "another change to this subscription is in progress", token);
        try
        {
            try
            {
                await Call(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: token));
            }
            catch (MaxioTransportException ex)
            {
                var again = await TryReadAsync(id, token);
                if (again?.CurrentPeriodEndsAt == null || !SameDay(again.CurrentPeriodEndsAt.Value, date))
                    throw new MaxioProblemException(504, "Maxio did not answer; the billing date may or may not have been set.", ex);
            }

            var after = await ReadOwnedAsync(null, id, token);
            if (after.CurrentPeriodEndsAt == null || !SameDay(after.CurrentPeriodEndsAt.Value, date))
                throw new MaxioProblemException(502, "Maxio accepted the request but the subscription's billing date did not change.");
            return new NextBillingDateDto { SubscriptionId = id, NextBillingAt = after.CurrentPeriodEndsAt };
        }
        finally
        {
            await ReleaseAsync("sub-transition", key);
        }
    }

    private static bool SameDay(DateTimeOffset value, DateOnly date) =>
        DateOnly.FromDateTime(value.DateTime) == date || DateOnly.FromDateTime(value.UtcDateTime) == date;

    // ------------------------------------------------------------ claims

    private async Task<string> ClaimAsync(string scope, string key, string conflictReason, CancellationToken ct)
    {
        var id = await TryClaimQuietAsync(scope, key);
        if (id == null) throw new MaxioProblemException(409, "Conflict: " + conflictReason + ".");
        return id;
    }

    /// <summary>Inserts the claim row; the (Scope, Key) primary key refuses a second claim.</summary>
    private async Task<string?> TryClaimQuietAsync(string scope, string key)
    {
        var claim = new MaxioWriteClaim
        {
            Scope = scope,
            Key = key,
            ClaimId = Guid.NewGuid().ToString("N"),
            CreatedAtUtc = DateTime.UtcNow
        };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.MaxioWriteClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync();
                return claim.ClaimId;
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
            {
                // the (Scope, Key) primary key refused the claim: someone else holds it
                _db.Entry(claim).State = EntityState.Detached;
                // a claim left behind by a crashed request goes stale and is replaced
                var cutoff = DateTime.UtcNow - StaleClaim;
                var stale = await _db.MaxioWriteClaims
                    .Where(c => c.Scope == scope && c.Key == key && c.CreatedAtUtc < cutoff)
                    .ToListAsync();
                if (stale.Count == 0) return null;
                _db.MaxioWriteClaims.RemoveRange(stale);
                try { await _db.SaveChangesAsync(); }
                catch (DbUpdateException) { return null; } // another request replaced it first
            }
        }
        return null;
    }

    private async Task ReleaseAsync(string scope, string key)
    {
        try
        {
            var held = await _db.MaxioWriteClaims.Where(c => c.Scope == scope && c.Key == key).ToListAsync();
            if (held.Count == 0) return;
            _db.MaxioWriteClaims.RemoveRange(held);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Scope}/{Key}; it will go stale", scope, key);
        }
    }

    // ------------------------------------------------------------ SDK boundary

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>One catch ladder for every SDK call: failures become problems with a status and a reason.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            string text;
            try { text = ex.Error.ReadAsString(); } catch (Exception) { text = string.Empty; }
            throw Map(ex, string.IsNullOrWhiteSpace(text) ? null : Trim(text));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response");
            if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
                throw new MaxioTransportException(502, "Maxio returned a response that could not be read.", ex);
            throw Map(ex, null);
        }
        catch (ApiException ex)
        {
            throw Map(ex, DescribeTyped(ex));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new MaxioTransportException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new MaxioTransportException(502, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new MaxioProblemException(502, "The billing system is not available.", ex);
        }
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;

    private MaxioProblemException Map(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);
        return status switch
        {
            401 or 403 => new MaxioProblemException(502, "The billing system is not available.", ex),
            429 => new MaxioProblemException(503, "The billing system is busy; try again shortly.", ex),
            >= 400 and < 500 => new MaxioProblemException(status,
                detail ?? $"The billing system refused the request (HTTP {status}).", ex),
            _ => new MaxioProblemException(502, "The billing system failed to process the request.", ex)
        };
    }

    /// <summary>Reads the typed 4xx body of an operation's error, when it has one.</summary>
    private static string? DescribeTyped(ApiException ex)
    {
        static string? FromList(ErrorListResponse1? l) => l == null ? null : Trim(string.Join("; ", l.Errors));
        return ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l1) ? FromList(l1) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l2) ? FromList(l2) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l3) ? FromList(l3) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l4) ? FromList(l4) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l5) ? FromList(l5) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l6) ? FromList(l6) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l7) ? FromList(l7) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l8) ? FromList(l8) : null,
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Trim(JsonSerializer.Serialize(c)) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m1) ? Trim(JsonSerializer.Serialize(m1)) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m2) ? Trim(JsonSerializer.Serialize(m2)) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var x) ? Trim(JsonSerializer.Serialize(x)) : null,
            _ => null
        };
    }
}
