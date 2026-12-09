using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Sites;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string? Currency,
    int? Interval, string? IntervalUnit, string? Brand);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Complete);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid,
    bool PaidCheckComplete, decimal BalanceDue, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Total,
    IReadOnlyList<UsageEntryDto> Entries, bool Complete);

public record DayUsageDto(int SubscriptionId, string Date, bool Complete, IReadOnlyList<ComponentUsageDto> Components);

public record CreatedPlanDto(int Id, string Handle, string Name, decimal Price, string Brand, int? PricePointId);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDto(int SubscriptionId, DateTimeOffset NextBillingAt);

/// <summary>
/// Everything that talks to Maxio. Failures surface as <see cref="BillingException"/> (a 4xx/5xx with a reason).
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly CatalogContext _catalog;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        CatalogContext catalog, IReadRepository<CatalogBrand> brands, IMemoryCache cache,
        ILogger<BillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _catalog = catalog;
        _brands = brands;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- shared plumbing

    private sealed class BodyCapture
    {
        public string? Body;
    }

    /// <summary>
    /// Runs one Maxio call and turns every SDK failure into a <see cref="BillingException"/>.
    /// Reads keep the SDK retries; writes never let the SDK resend (the app owns write retries).
    /// </summary>
    private async Task<T> Send<T>(Func<RequestOptions, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        var capture = new BodyCapture();
        var options = new RequestOptions
        {
            Timeout = write ? WriteTimeout : ReadTimeout,
            MaxRetries = write ? 0 : null,
            Hooks =
            [
                SdkHook.OnResponse(async (response, _, token) =>
                {
                    if (!response.IsSuccessStatusCode && response.Content != null)
                    {
                        await response.Content.LoadIntoBufferAsync();
                        capture.Body = await response.Content.ReadAsStringAsync(token);
                    }
                })
            ]
        };

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            return await call(options, budget.Token);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, capture.Body);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call failed to connect");
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private BillingException Translate(ApiException ex, string? body)
    {
        var status = (int)ex.StatusCode;
        var reason = ExtractReason(body);
        if (ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "Maxio returned a body that could not be read (HTTP {Status})", status);
            return status >= 400 && status < 500
                ? new BillingException(status, "The billing system refused the request.", ex)
                : new BillingException(502, "The billing system returned an unreadable response.", ex);
        }

        _logger.LogWarning("Maxio answered HTTP {Status}: {Reason}", status, reason);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is not available.", ex),
            404 => new BillingException(404, "Not found in the billing system.", ex),
            429 => new BillingException(429, "The billing system is busy, retry later.", ex),
            400 or 409 or 422 => new BillingException(status == 409 ? 409 : status == 400 ? 400 : 422,
                reason ?? "The billing system refused the request.", ex),
            >= 400 and < 500 => new BillingException(422, reason ?? "The billing system refused the request.", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    private static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Collect(doc.RootElement, null, parts);
            if (parts.Count > 0) return Truncate(string.Join("; ", parts));
        }
        catch (JsonException)
        {
            // not JSON: fall through
        }
        return null;
    }

    private static void Collect(JsonElement e, string? name, List<string> parts)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(name is null || name == "errors" || name == "error" ? e.GetString()! : $"{name}: {e.GetString()}");
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) Collect(item, name, parts);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject()) Collect(p.Value, p.Name, parts);
                break;
        }
    }

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];

    private static bool IsNotFound(BillingException ex) => ex.StatusCode == 404;

    // Write claims: claim -> SDK call -> release. The store (primary key) refuses the second claimant.
    private async Task Claim(string key, string refusal)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _catalog.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow });
                await _catalog.SaveChangesAsync();
                return;
            }
            catch (DbUpdateException)
            {
                _catalog.ChangeTracker.Clear();
                var existing = await _catalog.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                if (attempt == 0 && existing != null && existing.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                {
                    // a stale claim left by a crashed request: expire it and claim again
                    await Release(key);
                    continue;
                }
                throw new BillingException(409, refusal);
            }
        }
        throw new BillingException(409, refusal);
    }

    private async Task Release(string key)
    {
        try
        {
            _catalog.ChangeTracker.Clear();
            _catalog.MaxioWriteClaims.Remove(new MaxioWriteClaim { Key = key });
            await _catalog.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // already gone
        }
        finally
        {
            _catalog.ChangeTracker.Clear();
        }
    }

    // ---------------------------------------------------------------- identity & ownership

    private sealed record Shopper(string Id, string Email);

    private async Task<Shopper> GetShopper(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(name) ? null : await _userManager.FindByNameAsync(name);
        if (user == null || string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(401, "The signed-in user could not be identified.");
        return new Shopper(user.Id, user.Email);
    }

    private async Task<Subscription> ReadOwned(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        Subscription? subscription;
        try
        {
            var response = await Send((o, t) => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, t), false, ct);
            subscription = response.Subscription;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            throw new BillingException(404, "Subscription not found.");
        }

        if (subscription == null || subscription.Customer?.Reference != shopper.Id)
            throw new BillingException(404, "Subscription not found.");
        return subscription;
    }

    private async Task<Subscription> Reread(int subscriptionId, CancellationToken ct)
    {
        var response = await Send((o, t) => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, t), false, ct);
        return response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Complete)> ListAllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var items = await Send((o, t) => _client.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PerPage }, o, t), false, ct);
            if (items.Count == 0) return (all, true);
            all.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (items.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    private static PlanDto ToPlan(Product p, string? currency) => new(
        p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description,
        (p.PriceInCents ?? 0) / 100m, currency, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    private async Task<Site> GetSite(CancellationToken ct)
    {
        if (_cache.TryGetValue<Site>("maxio:site", out var cached) && cached != null) return cached;
        var site = (await Send((o, t) => _client.Sites.ReadSite(o, t), false, ct)).Site;
        _cache.Set("maxio:site", site, TimeSpan.FromMinutes(5));
        return site;
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (products, complete) = await ListAllProducts(ct);
        var site = await GetSite(ct);
        return new PlanListDto(products.Select(p => ToPlan(p, site.Currency)).ToList(), complete);
    }

    private async Task<Product> FindPlan(string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (products, complete) = await ListAllProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match != null) return match;
        if (!complete) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"There is no plan with handle '{handle}' that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscribe

    private static bool IsLive(SubscriptionState? state) =>
        state != null && state != SubscriptionState.Canceled && state != SubscriptionState.Expired;

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string planHandle, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var plan = await FindPlan(planHandle, ct);
        var site = await GetSite(ct);
        var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(shopper, ct);

        var existing = await Send((o, t) => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, t), false, ct);
        if (existing.Any(s => IsLive(s.Subscription?.State) && s.Subscription?.Product?.Handle == plan.Handle))
            throw new BillingException(409, "You already have a subscription to this plan.");

        var claimKey = $"subscribe:{shopper.Id}:{plan.Handle}";
        await Claim(claimKey, "A subscription to this plan is already being created.");
        try
        {
            var reference = Guid.NewGuid().ToString("N");
            Subscription? created;
            try
            {
                var response = await Send((o, t) => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collection,
                                Reference = reference,
                            }
                        }
                    }, o, t), true, ct);
                created = response.Subscription;
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                // unknown outcome: settle it by looking the write up by the reference we sent
                created = await FindByReference(reference, ct);
                if (created == null)
                    throw new BillingException(503, "The subscription could not be confirmed; please check your subscriptions and retry.", ex);
            }

            if (created?.Id == null)
                throw new BillingException(502, "The billing system returned no subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} created for shopper {UserId}", created.Id, shopper.Id);
            return await ToDto(await Reread(created.Id.Value, ct), ct);
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var found = await Send((o, t) => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, o, t), false, ct);
            return found.Subscription;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct)
    {
        var found = await FindCustomer(shopper.Id, ct);
        if (found != null) return found.Value;

        var claimKey = $"customer:{shopper.Id}";
        try
        {
            await Claim(claimKey, "Your billing profile is being created.");
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            // the winner is creating it: reuse its customer when it is there
            found = await FindCustomer(shopper.Id, ct);
            if (found != null) return found.Value;
            throw;
        }

        try
        {
            var local = shopper.Email.Split('@')[0];
            try
            {
                var response = await Send((o, t) => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "Shopper",
                                Email = shopper.Email,
                                Reference = shopper.Id,
                            }
                        }
                    }, o, t), true, ct);
                return response.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer.");
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                found = await FindCustomer(shopper.Id, ct);
                if (found != null) return found.Value;
                throw new BillingException(503, "Your billing profile could not be confirmed; please retry.", ex);
            }
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Send((o, t) => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, o, t), false, ct);
            return response.Customer.Id;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- read

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var balanceCents = s.BalanceInCents;
        var owes = balanceCents == null || balanceCents > 0;
        var complete = true;

        var site = await GetSite(ct);
        if (site.RelationshipInvoicingEnabled == true && s.Id != null)
        {
            // on Relationship Invoicing sites the debt also lives on open invoices
            var subscriptionId = s.Id.Value;
            for (var page = 1; ; page++)
            {
                if (page > 10) { complete = false; owes = true; break; }
                var current = page;
                var invoices = await Send((o, t) => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = subscriptionId,
                    Status = InvoiceStatus.Open,
                    Page = current,
                    PerPage = PerPage,
                }, o, t), false, ct);
                var list = invoices.Invoices;
                if (list.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                {
                    owes = true;
                    break;
                }
                if (list.Count < PerPage) break;
            }
        }

        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, !owes, complete,
            (balanceCents ?? 0) / 100m, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscription(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        return await ToDto(await ReadOwned(shopper, subscriptionId, ct), ct);
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    private static BillingException Refuse(string reason) => new(409, reason);

    public async Task<SubscriptionDto> Pause(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var s = await ReadOwned(shopper, id, ct);
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw Refuse($"A subscription that is {s.State?.Value} cannot be paused.");
        if (s.NextAssessmentAt != null && s.NextAssessmentAt < DateTimeOffset.UtcNow.AddHours(24))
            throw Refuse("A subscription cannot be paused within 24 hours of its next billing.");

        await Write(() => Send((o, t) => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest { Hold = new AutoResume() } }, o, t),
            true, ct), id, st => st == SubscriptionState.OnHold, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Resume(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var s = await ReadOwned(shopper, id, ct);
        if (s.State != SubscriptionState.OnHold)
            throw Refuse($"A subscription that is {s.State?.Value} cannot be resumed; only a paused one can.");

        await Write(() => Send((o, t) => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, o, t), true, ct),
            id, st => st != SubscriptionState.OnHold, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Cancel(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var s = await ReadOwned(shopper, id, ct);
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired)
            throw Refuse("This subscription is already cancelled.");

        await Write(() => Send((o, t) => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, o, t),
            true, ct), id, st => st == SubscriptionState.Canceled, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Restart(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var s = await ReadOwned(shopper, id, ct);
        if (s.State != SubscriptionState.Canceled)
            throw Refuse("Only a cancelled subscription can be restarted.");

        await Write(() => Send((o, t) => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
            }, o, t), true, ct), id, st => st != SubscriptionState.Canceled, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    /// <summary>
    /// Runs a state-changing write. When the connection fails after Maxio may have acted, the outcome is
    /// settled right here by re-reading the subscription and checking the target state.
    /// </summary>
    private async Task Write<T>(Func<Task<T>> write, int subscriptionId, Func<SubscriptionState?, bool> reached, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var now = await Reread(subscriptionId, ct);
            if (reached(now.State)) return;
            throw new BillingException(503, "The change could not be confirmed; please check the subscription and retry.", ex);
        }
    }

    // ---------------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string planHandle, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        var s = await ReadOwned(shopper, id, ct);
        var plan = await FindPlan(planHandle, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw Refuse("The subscription is already on this plan.");

        var prorated = s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;
        Func<Task> write = prorated
            ? async () => await Send((o, t) => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, o, t), true, ct)
            : async () => await Send((o, t) => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, o, t), true, ct);

        try
        {
            await write();
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var now = await Reread(id, ct);
            if (now.Product?.Handle != plan.Handle)
                throw new BillingException(503, "The plan change could not be confirmed; please check the subscription and retry.", ex);
        }

        var after = await Reread(id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        return await ToDto(after, ct);
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<DayUsageDto> UsageForDay(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date formatted yyyy-MM-dd.");
        var shopper = await GetShopper(principal);
        await ReadOwned(shopper, id, ct);

        var components = await Send((o, t) => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, o, t), false, ct);

        var allComplete = true;
        var result = new List<ComponentUsageDto>();
        foreach (var wrapper in components)
        {
            var c = wrapper.Component;
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;

            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var current = page;
                var usages = await Send((o, t) => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    // date-only filters read as midnight; until is inclusive, so ask for [D, D+1] and trim below
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = current,
                    PerPage = PerPage,
                }, o, t), false, ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // the usage's own (site-offset) calendar day must be the requested day
                    if (u.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, ReadQuantity(u.Quantity), u.Memo));
                }
                if (usages.Count < PerPage) { complete = true; break; }
            }
            allComplete &= complete;
            result.Add(new ComponentUsageDto(componentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity ?? 0), entries, complete));
        }
        return new DayUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), allComplete, result);
    }

    private static decimal? ReadQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- staff: new plan

    private static readonly Regex Slug = new("[^a-z0-9]+", RegexOptions.Compiled);

    public async Task<CreatedPlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (monthlyPrice == null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most 2 decimals.");

        var catalogBrand = (await _brands.ListAsync(ct))
            .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog.");

        var handle = Slug.Replace($"{catalogBrand.Brand}-{name}".ToLowerInvariant(), "-").Trim('-');
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m, 0);

        var familyId = await EnsureFamily(catalogBrand.Brand, ct);

        // a plan with this handle already there? refuse before any write
        if (await ProductByHandle(handle, ct) != null)
            throw new BillingException(409, "A plan with this name already exists for this brand.");

        var claimKey = $"plan:{catalogBrand.Brand.ToLowerInvariant()}:{name.Trim().ToLowerInvariant()}";
        await Claim(claimKey, "This plan is already being created.");
        try
        {
            Product? product;
            try
            {
                var response = await Send((o, t) => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = $"{name.Trim()} - {catalogBrand.Brand}",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        }
                    }
                }, o, t), true, ct);
                product = response.Product;
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                product = await ProductByHandle(handle, ct);
                if (product == null)
                    throw new BillingException(503, "The plan could not be confirmed; please check the plan list and retry.", ex);
            }

            if (product?.Id == null) throw new BillingException(502, "The billing system returned no plan.");
            return new CreatedPlanDto(product.Id.Value, product.Handle ?? handle, product.Name ?? name.Trim(),
                (product.PriceInCents ?? cents) / 100m, catalogBrand.Brand, product.DefaultProductPricePointId);
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<Product?> ProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            var r = await Send((o, t) => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, o, t), false, ct);
            return r.Product;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    private async Task<int?> FindFamily(string brand, CancellationToken ct)
    {
        var families = await Send((o, t) => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), o, t), false, ct);
        return families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<int> EnsureFamily(string brand, CancellationToken ct)
    {
        var found = await FindFamily(brand, ct);
        if (found != null) return found.Value;

        var claimKey = $"family:{brand.ToLowerInvariant()}";
        try
        {
            await Claim(claimKey, "The brand's product family is being created.");
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            found = await FindFamily(brand, ct);
            if (found != null) return found.Value;
            throw;
        }

        try
        {
            try
            {
                var r = await Send((o, t) => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
                    }, o, t), true, ct);
                return r.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                found = await FindFamily(brand, ct);
                if (found != null) return found.Value;
                throw new BillingException(503, "The brand could not be confirmed; please retry.", ex);
            }
        }
        finally
        {
            await Release(claimKey);
        }
    }

    // ---------------------------------------------------------------- staff: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var site = await GetSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's primary currency; the plan price already applies to it.");
        if (site.NonPrimaryCurrencies == null ||
            !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency enabled for this shop.");

        var (products, complete) = await ListAllProducts(ct);
        var plan = products.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw complete ? new BillingException(404, "Plan not found.")
                           : new BillingException(503, "The plan catalog is too large to verify the plan.");
        var pricePointId = plan.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no price point to price in another currency.");

        var point = (await Send((o, t) => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductIdModel.Int(planId),
            PricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, o, t), false, ct)).PricePoint;

        var existing = point.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var write = existing?.Id != null
            ? (Func<Task<CurrencyPricesResponse>>)(() => Send((o, t) => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }]
                    }
                }, o, t), true, ct))
            : () => Send((o, t) => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice
                        {
                            Currency = currency,
                            Price = (int)price.Value,
                            Role = CurrencyPriceRole.Baseline,
                        }]
                    }
                }, o, t), true, ct);

        if (existing == null && decimal.Truncate(price.Value) != price.Value)
        {
            // the create call only takes whole units: create with the whole part, then set the exact value
            await WriteCurrency(write, planId, pricePointId, currency, ct);
            var created = await ReadCurrency(planId, pricePointId, currency, ct)
                ?? throw new BillingException(502, "The currency price was not found after creating it.");
            var fix = await Send((o, t) => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = created.Id!.Value, Price = (double)price.Value }]
                    }
                }, o, t), true, ct);
            var updated = fix.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, pricePointId, currency, (decimal)(updated?.Price ?? (double)price.Value), updated?.FormattedPrice);
        }

        await WriteCurrency(write, planId, pricePointId, currency, ct);
        var result = await ReadCurrency(planId, pricePointId, currency, ct);
        return new CurrencyPriceDto(planId, pricePointId, currency, (decimal)(result?.Price ?? (double)price.Value), result?.FormattedPrice);
    }

    private async Task WriteCurrency(Func<Task<CurrencyPricesResponse>> write, int planId, int pricePointId, string currency, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            // unknown outcome: settle by reading the price point for that currency
            if (await ReadCurrency(planId, pricePointId, currency, ct) == null)
                throw new BillingException(503, "The currency price could not be confirmed; please retry.", ex);
        }
    }

    private async Task<CurrencyPrice?> ReadCurrency(int planId, int pricePointId, string currency, CancellationToken ct)
    {
        var point = (await Send((o, t) => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductIdModel.Int(planId),
            PricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, o, t), false, ct)).PricePoint;
        return point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a valid calendar date formatted yyyy-MM-dd.");

        var s = await Reread(id, ct);
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw Refuse($"The next billing date of a subscription that is {s.State?.Value} cannot be set.");

        // a bare date means noon in the site's time zone; take the site's offset from the subscription itself
        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        Func<Task> write = async () => await Send((o, t) => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, o, t), true, ct);
        try
        {
            await write();
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var now = await Reread(id, ct);
            if (now.CurrentPeriodEndsAt?.Date != day.Date)
                throw new BillingException(503, "The billing date could not be confirmed; please retry.", ex);
        }

        var after = await Reread(id, ct);
        var effective = after.CurrentPeriodEndsAt ?? after.NextAssessmentAt;
        if (effective == null || effective.Value.Date != day.Date)
            throw new BillingException(502, "The billing system did not apply the next billing date.");
        _logger.LogInformation("Next billing date of subscription {SubscriptionId} set to {Date}", id, day);
        return new NextBillingDto(id, effective.Value);
    }
}
