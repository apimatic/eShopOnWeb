using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int PlanId, string Handle, string Name, string? Description, decimal MonthlyPrice, string? Brand);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId, string State, string? PlanHandle, string? PlanName, bool? Paid, decimal? BalanceDue,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, string? Note = null);

public record UsageRecordDto(DateTimeOffset RecordedAt, string Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? Unit, decimal Total, IReadOnlyList<UsageRecordDto> Records, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public partial class MaxioBillingService
{
    /// <summary>Total budget of one request across all its Maxio calls (remedies included).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 20;
    private const int MaxUsagePages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    /// <summary>One shared deadline for the whole request.</summary>
    public static async Task<T> Bounded<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return await work(cts.Token);
    }

    // ───────────────────────────── Plans ─────────────────────────────

    /// <summary>The plans a shopper can subscribe to: Maxio's non-archived products.</summary>
    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var batch = await RunRaw(t => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PlanPageSize }, cancellationToken: t), ct);
            foreach (var p in batch.Select(b => b.Product).Where(p => p is { Id: not null, Handle: not null } && p.ArchivedAt is null))
                plans.Add(ToPlan(p!));
            if (batch.Count < PlanPageSize) break;
        }
        return new PlanList(plans, truncated);
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    // ─────────────────────────── Subscribe ───────────────────────────

    public async Task<SubscriptionDto> SubscribeAsync(string user, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        if (!user.Contains('@')) throw new BillingException(422, "Billing needs an account whose user name is an email address.");

        // I1: the handle must be one the plan list offers (not merely a product that exists).
        var offered = await ListPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null) throw new BillingException(422, $"'{planHandle}' is not a plan that can be subscribed to.");

        var key = $"sub:{user.ToLowerInvariant()}:{plan.Handle}";
        var token = Guid.NewGuid().ToString("N");
        if (!await _claims.TryClaimAsync(key, token, ct))
            throw await AlreadyClaimedAsync(key, user, ct);

        try
        {
            var site = await RunRaw(t => _client.Sites.ReadSite(cancellationToken: t), ct);
            var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customerId = await EnsureCustomerAsync(user, ct);

            var created = await Settled(
                () => Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(t => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collection,
                                Reference = token,
                            }
                        }
                    }, cancellationToken: t), Reason, ct),
                async () => (await FindByReferenceAsync(token, ct))?.Subscription is { } found ? new SubscriptionResponse { Subscription = found } : null,
                ct);

            var sub = created.Subscription;
            await _claims.CompleteAsync(key, sub.Id!.Value.ToString(CultureInfo.InvariantCulture));
            return ToDto(sub, strict: false);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown || ex.Status == 503)
        {
            await _claims.ReleaseAsync(key); // Maxio refused (or nothing was created): free the claim
            throw;
        }
    }

    private async Task<BillingException> AlreadyClaimedAsync(string key, string user, CancellationToken ct)
    {
        var claim = await _claims.GetAsync(key, ct);
        if (claim?.ResultId is { } id)
            return new BillingException(409, $"You are already subscribed to this plan (subscription {id}).");
        if (claim is not null)
        {
            // An earlier attempt did not record its result: settle it by the reference it sent.
            var found = await FindByReferenceAsync(claim.Token, ct);
            if (found?.Subscription?.Id is { } foundId)
            {
                await _claims.CompleteAsync(key, foundId.ToString(CultureInfo.InvariantCulture));
                return new BillingException(409, $"You are already subscribed to this plan (subscription {foundId}).");
            }
        }
        return new BillingException(409, "A subscription to this plan is already being created.");
    }

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), Reason, ct);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            return null;
        }
    }

    /// <summary>Finds the Maxio customer for the shopper (reference = user name) or creates it.</summary>
    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await ReadCustomerAsync(user, ct);
        if (existing is not null) return existing.Value;

        var local = user[..user.IndexOf('@')];
        try
        {
            var created = await Settled(
                () => Run<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(t => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = user, Reference = user }
                        }
                    }, cancellationToken: t), Reason, ct),
                async () => await ReadCustomerAsync(user, ct) is { } id ? new CustomerResponse { Customer = new Customer { Id = id, Reference = user } } : null,
                ct);
            return created.Customer.Id!.Value;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 422)
        {
            // REFUSAL REMEDY: the reference is taken, e.g. another request just created this customer: use that customer.
            var again = await ReadCustomerAsync(user, ct);
            if (again is not null)
            {
                _logger.LogWarning("Customer {Reference} already existed; using it", user);
                return again.Value;
            }
            throw;
        }
    }

    private async Task<int?> ReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await RunRaw(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs a write. When its outcome is unknown (transport failure, 5xx, unreadable 2xx) the provider is re-read
    /// by the reference sent: found = the write landed (answer with it), not found = it did not.
    /// </summary>
    private async Task<T> Settled<T>(Func<Task<T>> write, Func<Task<T?>> reread, CancellationToken ct) where T : class
    {
        try { return await write(); }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            T? found;
            try { found = await reread(); }
            catch (BillingException) { throw new BillingException(504, "The outcome of the billing request is unknown; please check before retrying.", inner: ex); }
            if (found is not null)
            {
                _logger.LogWarning("Write outcome was unknown; re-read shows it landed");
                return found;
            }
            throw new BillingException(504, "Billing did not complete the request; nothing was changed.", inner: ex);
        }
    }

    // ──────────────────── Ownership + subscription page ────────────────────

    /// <summary>The ownership gate: only the shopper whose reference is on the Maxio customer can see or act on it.</summary>
    private async Task<Subscription> OwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(subscriptionId, ct);
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await RunRaw(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
            return r.Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct)
        => ToDto(await OwnedAsync(user, id, ct), strict: true);

    private static SubscriptionDto ToDto(Subscription s, bool strict, string? note = null)
    {
        decimal? balance = s.BalanceInCents is { } c ? c / 100m : null;
        // paid: the shopper owes nothing. An unknown balance is unknown, never "not paid".
        if (balance is null && strict)
            throw new BillingException(502, "Billing did not report the balance of this subscription.");
        bool? paid = balance is null ? null : balance <= 0;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, balance,
            s.CurrentPeriodEndsAt, s.CanceledAt, note);
    }

    // ───────────────────── Pause / resume / cancel / restart ─────────────────────

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(user, id, ct);
        if (s.State == SubscriptionState.OnHold) return ToDto(s, false, "Already paused.");
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be paused.");

        return await StateWrite(id,
            () => Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), Reason, ct),
            now => now.State == SubscriptionState.OnHold,
            now => new BillingException(409, $"The subscription is {now.State?.Value} and cannot be paused."), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(user, id, ct);
        if (IsLive(s)) return ToDto(s, false, "Already active.");
        if (s.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be resumed; only paused ones can.");

        return await StateWrite(id,
            () => Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), Reason, ct),
            IsLive,
            now => new BillingException(409, $"The subscription is {now.State?.Value} and cannot be resumed."), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(user, id, ct);
        if (s.State == SubscriptionState.Canceled) return ToDto(s, false, "Already cancelled.");

        return await StateWrite(id,
            () => Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
                t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), Reason, ct),
            now => now.State == SubscriptionState.Canceled,
            now => new BillingException(409, $"The subscription is {now.State?.Value} and cannot be cancelled."), ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        var s = await OwnedAsync(user, id, ct);
        if (IsLive(s)) return ToDto(s, false, "Already active.");
        if (!IsRestartable(s))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be restarted; only cancelled ones can.");

        return await StateWrite(id, () => ReactivateAsync(id, resume: true, ct), IsLive,
            now => new BillingException(409, $"The subscription is {now.State?.Value} and cannot be restarted."), ct);
    }

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;
    private static bool IsRestartable(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded;

    private Task<SubscriptionResponse> ReactivateAsync(int id, bool resume, CancellationToken ct) =>
        Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true, // what the shopper owed stays owed
                    Resume = resume ? Resume.Bool(true) : null,
                }
            }, cancellationToken: t), Reason, ct);

    /// <summary>
    /// A state-changing write. REFUSAL REMEDY / unknown outcome: when Maxio refuses (4xx) or the outcome is unknown,
    /// the subscription is re-read; if it is already in the state asked for, that is the answer.
    /// </summary>
    private async Task<SubscriptionDto> StateWrite(int id, Func<Task<SubscriptionResponse>> write,
        Func<Subscription, bool> isDone, Func<Subscription, BillingException> refusal, CancellationToken ct)
    {
        try
        {
            return ToDto((await write()).Subscription, strict: false);
        }
        catch (BillingException ex) when (ex.MaxioStatus is 422 || ex.OutcomeUnknown)
        {
            var now = await ReadSubscriptionAsync(id, ct);
            if (isDone(now))
            {
                _logger.LogWarning("Write on subscription {Id} was refused/unknown but it is already in the requested state", id);
                return ToDto(now, strict: false);
            }
            if (ex.OutcomeUnknown) throw new BillingException(504, "Billing did not complete the request; the subscription is unchanged.", inner: ex);
            if (ex.MaxioStatus == 422 && (now.State == SubscriptionState.Canceled || now.State == SubscriptionState.OnHold
                || now.State == SubscriptionState.Active || now.State == SubscriptionState.Trialing)) throw refusal(now);
            throw;
        }
    }

    // ───────────────────────────── Switch plan ─────────────────────────────

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string newHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newHandle)) throw new BillingException(400, "planHandle is required.");
        var s = await OwnedAsync(user, id, ct);

        var offered = await ListPlansAsync(ct);
        if (offered.Plans.All(p => p.Handle != newHandle))
            throw new BillingException(422, $"'{newHandle}' is not a plan that can be subscribed to.");
        if (s.Product?.Handle == newHandle && IsLive(s))
            throw new BillingException(409, "The subscription is already on that plan.");

        var key = $"switch:{id}";
        if (!await _claims.TryClaimAsync(key, Guid.NewGuid().ToString("N"), ct))
            throw new BillingException(409, "A plan switch for this subscription is already in progress.");
        try
        {
            if (s.State == SubscriptionState.OnHold)
            {
                await Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                    t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), Reason, ct);
                s = await ReadSubscriptionAsync(id, ct);
            }

            if (IsLive(s))
            {
                if (s.Product?.Handle != newHandle) await MigrateAsync(id, newHandle, ct);
            }
            else if (IsRestartable(s) || s.State == SubscriptionState.Expired)
            {
                // A cancelled subscription cannot be migrated: change its product first, then reactivate so it
                // ends up active on the NEW plan (reactivating first would bill the old one).
                if (s.Product?.Handle != newHandle)
                    await Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = newHandle } }
                        }, cancellationToken: t), Reason, ct);
                await ReactivateAsync(id, resume: false, ct);
            }
            else
            {
                throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be switched.");
            }

            var after = await ReadSubscriptionAsync(id, ct);
            if (!IsLive(after) || after.Product?.Handle != newHandle)
                throw new BillingException(502, $"The switch did not complete: the subscription is {after.State?.Value} on '{after.Product?.Handle}'.");
            return ToDto(after, strict: false);
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task MigrateAsync(int id, string handle, CancellationToken ct)
    {
        Task<SubscriptionResponse> Migrate(bool preservePeriod) =>
            Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod }
                    }
                }, cancellationToken: t), Reason, ct);
        try
        {
            await Migrate(true);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 422)
        {
            // REFUSAL REMEDY: not eligible for a prorated migration -> migrate once more with a new period.
            var now = await ReadSubscriptionAsync(id, ct);
            if (now.Product?.Handle == handle) return; // it did land
            _logger.LogWarning("Prorated migration refused for {Id}; retrying without preserve_period", id);
            await Migrate(false);
        }
    }

    // ──────────────────────────── Usage for a day ────────────────────────────

    public async Task<UsageDto> GetUsageAsync(string user, int id, DateOnly date, CancellationToken ct)
    {
        var s = await OwnedAsync(user, id, ct);
        // "A day" is the site's calendar day; the site offset is the one Maxio stamps on the subscription.
        var offset = s.CreatedAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var comps = await RunRaw(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in comps.Select(x => x.Component)
                     .Where(c => c?.ComponentId is not null && c.ArchivedAt is null
                                 && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            var records = new List<UsageRecordDto>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { truncated = true; break; }
                var batch = await RunRaw(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = start,
                    UntilDate = end,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not { } at || at < start || at >= end) continue;
                    records.Add(new UsageRecordDto(at, QuantityText(u.Quantity), u.Memo));
                }
                if (batch.Count < 200) break;
            }
            anyTruncated |= truncated;
            var total = records.Sum(r => decimal.TryParse(r.Quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out var q) ? q : 0m);
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, records, truncated));
        }
        return new UsageDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static string QuantityText(Quantity1? q)
    {
        if (q is null) return "0";
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "0";
    }

    // ───────────────────────────── Staff: plans ─────────────────────────────

    private static readonly Regex NonSlug = new("[^a-z0-9]+", RegexOptions.Compiled);

    public static string Slug(string s)
    {
        var d = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return NonSlug.Replace(sb.ToString(), "-").Trim('-');
    }

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        // I2: the brand must be one of the shop's catalog brands (the shop's own store, not Maxio).
        var catalogBrand = (await _brands.ListAsync(ct))
            .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null) throw new BillingException(422, $"'{brand}' is not a brand in the catalog.");

        var familyHandle = Slug(catalogBrand.Brand);
        var key = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(key, Guid.NewGuid().ToString("N"), ct))
            throw new BillingException(409, $"A plan named '{name}' already exists or is being created.");

        try
        {
            await EnsureFamilyAsync(catalogBrand.Brand, familyHandle, ct);
            var cents = (long)decimal.Round(monthlyPrice * 100, 0);

            Task<ProductResponse> Create() => Settled(
                () => Run<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = $"{name.Trim()} ({catalogBrand.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: t), Reason, ct),
                async () => await ReadProductByHandleAsync(handle, ct) is { } p ? new ProductResponse { Product = p } : null, ct);

            ProductResponse created;
            try
            {
                created = await Create();
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                // A plan with this handle already exists in Maxio: that is a conflict, not something to retry.
                if (await ReadProductByHandleAsync(handle, ct) is not null)
                    throw new BillingException(409, $"A plan named '{name.Trim()}' already exists.");
                // REFUSAL REMEDY: the product family it depends on is missing: create it, then send once more.
                if (await FindFamilyAsync(familyHandle, ct) is not null) throw;
                _logger.LogWarning("Product family {Family} was missing; creating it and retrying CreateProduct", familyHandle);
                await EnsureFamilyAsync(catalogBrand.Brand, familyHandle, ct);
                created = await Create();
            }

            await _claims.CompleteAsync(key, created.Product.Id!.Value.ToString(CultureInfo.InvariantCulture));
            return ToPlan(created.Product);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    private async Task<Product?> ReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try { return (await RunRaw(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct)).Product; }
        catch (BillingException ex) when (ex.MaxioStatus == 404) { return null; }
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var all = await RunRaw(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt is null);
    }

    private async Task EnsureFamilyAsync(string name, string handle, CancellationToken ct)
    {
        if (await FindFamilyAsync(handle, ct) is not null) return;
        try
        {
            await Settled(
                () => Run<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(t => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
                    }, cancellationToken: t), Reason, ct),
                async () => await FindFamilyAsync(handle, ct) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null, ct);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 422)
        {
            // REFUSAL REMEDY: "handle already taken" (another request just made it): use the existing family.
            if (await FindFamilyAsync(handle, ct) is null) throw;
            _logger.LogWarning("Product family {Family} already existed; using it", handle);
        }
    }

    // ─────────────────────── Staff: price in another currency ───────────────────────

    public async Task<object> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price <= 0) throw new BillingException(400, "price must be positive.");
        if (decimal.Round(price, 0) != price)
            throw new BillingException(400, "price must be a whole number of the currency's unit.");
        currency = currency.Trim().ToUpperInvariant();

        var product = (await RunRaw(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no price point to attach a currency price to.");

        // I3: the currency must be one the site prices in besides its own.
        var site = (await RunRaw(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (!(site.NonPrimaryCurrencies ?? []).Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"'{currency}' is not a currency this site can price in other than {site.Currency}.");

        var key = $"cur:{pricePointId}:{currency}";
        if (!await _claims.TryClaimAsync(key, Guid.NewGuid().ToString("N"), ct))
            throw new BillingException(409, "A price for this plan and currency is already being set.");
        try
        {
            var existing = await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct);
            IReadOnlyList<CurrencyPrice> prices;
            if (existing?.Id is { } existingId)
            {
                prices = (await Settled(
                    () => Run<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }] }
                        }, cancellationToken: t), Reason, ct),
                    async () => await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct) is { } c && (decimal?)c.Price == price
                        ? new CurrencyPricesResponse { CurrencyPrices = [c] } : null, ct)).CurrencyPrices;
            }
            else
            {
                prices = (await Settled(
                    () => Run<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(t => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }]
                            }
                        }, cancellationToken: t), Reason, ct),
                    async () => await ReadCurrencyPriceAsync(planId, pricePointId, currency, ct) is { } c && (decimal?)c.Price == price
                        ? new CurrencyPricesResponse { CurrencyPrices = [c] } : null, ct)).CurrencyPrices;
            }
            var mine = prices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new { planId, currency, price = (decimal?)mine?.Price ?? price };
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string currency, CancellationToken ct)
    {
        var pp = (await RunRaw(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: t), ct)).PricePoint;
        return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    // ───────────────────────── Staff: next billing date ─────────────────────────

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (!(IsLive(s) || s.State == SubscriptionState.PastDue))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} is not billed, so it has no next billing date to set.");

        var offset = s.CreatedAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        var updated = await Settled(
            () => Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: t), Reason, ct),
            async () => DateOnlyOf((await ReadSubscriptionAsync(id, ct)).CurrentPeriodEndsAt) == date
                ? new SubscriptionResponse { Subscription = await ReadSubscriptionAsync(id, ct) } : null, ct);

        // Confirm what Maxio now holds: the update answer carries no next billing field.
        var now = await ReadSubscriptionAsync(id, ct);
        if (DateOnlyOf(now.CurrentPeriodEndsAt) != date)
            throw new BillingException(502, "Billing accepted the request but does not show the new billing date.");
        return ToDto(now, strict: false, note: $"Next billing on {date:yyyy-MM-dd}.");
    }

    private static DateOnly? DateOnlyOf(DateTimeOffset? d) => d is null ? null : DateOnly.FromDateTime(d.Value.DateTime);
}
