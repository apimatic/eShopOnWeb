using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An outcome the app answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int Id, string Handle, string Name, int BrandId, string? BrandName, long PriceInCents, string Price, int? Interval, string? IntervalUnit);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, DateTimeOffset CreatedAt, string? Quantity, string? Memo);
public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, string Price);
public record NextBillingDto(int SubscriptionId, DateTimeOffset NextBillingAt, string? State);

/// <summary>All Maxio calls of the billing endpoints, with ownership checks, refusal remedies and error mapping.</summary>
public class BillingService
{
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int MaxPages = 20;
    private const int PerPage = 200;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget + error mapping

    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static string Slug(string value)
    {
        var s = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s;
    }

    private static string ListMessage(ErrorListResponse1? body) => body is null ? "" : string.Join("; ", body.Errors);

    /// <summary>Maps a Maxio refusal (an ApiException) to the status and reason the caller gets.</summary>
    private BillingException Refusal(ApiException ex, string? detail = null)
    {
        var code = (int)ex.StatusCode;
        if (detail is null && ex is ApiException<RawError> raw)
        {
            try { detail = raw.Error.ReadAsString(); } catch { /* body not readable */ }
        }
        detail = string.IsNullOrWhiteSpace(detail) ? $"Maxio answered HTTP {code}." : detail;
        _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, code, detail);
        return code switch
        {
            404 => new BillingException(404, "Not found in the billing system. " + detail, ex),
            400 or 409 or 422 => new BillingException(code == 422 ? 422 : 409, detail, ex),
            401 or 403 => new BillingException(502, "The billing system rejected this application's credentials.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            _ => new BillingException(502, "The billing system failed to process the request. " + detail, ex),
        };
    }

    /// <summary>A body that did not match: a 2xx is an unknown (502); a non-2xx keeps its status, only the detail was lost.</summary>
    private BillingException Unreadable(ResponseDeserializationException ex) =>
        (int)ex.StatusCode is >= 400 and < 500
            ? Refusal(ex, "The billing system refused the request without a readable reason.")
            : new BillingException(502, "The billing system returned a response that could not be processed.", ex);

    private static BillingException Transport(SdkException ex) => ex switch
    {
        SdkTimeoutException => new BillingException(504, "The billing system did not answer in time.", ex),
        AuthSchemeException => new BillingException(502, "The billing system credentials are missing or were not accepted.", ex),
        _ => new BillingException(502, "The billing system is unreachable.", ex),
    };

    private static bool IsOutcomeUnknown(Exception ex) =>
        ex is SdkConnectionException || (ex is ApiException api && (int)api.StatusCode >= 500) || ex is ResponseDeserializationException { StatusCode: >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices };

    /// <summary>Runs an SDK call, turning every SDK failure into a BillingException.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<CreateProductError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException<CreateCustomerError> ex) { throw Refusal(ex, "The billing system refused the customer details."); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Refusal(ex, "The billing system refused the cancellation."); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Refusal(ex, "The billing system refused the currency price."); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Refusal(ex, "The billing system refused the currency price."); }
        catch (ApiException<ListProductsForProductFamilyError> ex) { throw Refusal(ex, "The billing system could not list plans."); }
        catch (ApiException<FindSubscriptionError> ex) { throw Refusal(ex, "Subscription lookup failed."); }
        catch (ResponseDeserializationException ex) { throw Unreadable(ex); }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    }

    private static string? Typed(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(CreateProductError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;
    private static string? Typed(CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null;

    // ---------------------------------------------------------------- catalog / plans

    private static string FamilyHandle(int brandId) => BRAND_FAMILY_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);

    private static string FormatPrice(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The plans this app offers: non-archived products in the family of each current catalog brand.</summary>
    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in brands)
        {
            var page = 1;
            while (true)
            {
                IReadOnlyList<ProductResponse> items;
                try
                {
                    items = await _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + FamilyHandle(brand.Id),
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) when ((int)ex.StatusCode == 404)
                {
                    break; // the brand has no family yet, so no plans
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) { throw Refusal(ex, "The billing system could not list plans."); }
                catch (ResponseDeserializationException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    break; // 404 with an empty body: the brand has no family yet
                }
                catch (ResponseDeserializationException ex) { throw Unreadable(ex); }
                catch (ApiException ex) { throw Refusal(ex); }
                catch (SdkException ex) { throw Transport(ex); }

                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p?.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, brand.Id, brand.Brand, p.PriceInCents ?? 0,
                        FormatPrice(p.PriceInCents ?? 0), p.Interval, p.IntervalUnit?.Value));
                }
                if (items.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
                page++;
            }
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan list is too long to verify the plan; try again later.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Bounded(ct, async t =>
    {
        var (plans, truncated) = await OfferedPlans(t);
        return new PlanListDto(plans, truncated);
    });

    // ---------------------------------------------------------------- subscriptions

    private static bool IsLive(SubscriptionState? s) => s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired;

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id is null) throw new BillingException(502, "The billing system returned a subscription without an id.");
        if (s.BalanceInCents is null) throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.Product?.Handle, s.Product?.Name, s.State?.Value, s.BalanceInCents <= 0, s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var response = await Call(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads a subscription and refuses (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwned(string user, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public Task<SubscriptionDto> Get(string user, int id, CancellationToken ct) => Bounded(ct, async t => ToDto(await ReadOwned(user, id, t)));

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        if (!user.Contains('@'))
            throw new BillingException(400, "Your sign-in name is not an email address, so no billing account can be created.");

        async Task<int?> Find()
        {
            try
            {
                var r = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
                return r.Customer?.Id;
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            catch (ResponseDeserializationException ex) { throw Unreadable(ex); }
            catch (ApiException ex) { throw Refusal(ex); }
            catch (SdkException ex) { throw Transport(ex); }
        }

        var existing = await Find();
        if (existing is not null) return existing.Value;

        var local = user[..user.IndexOf('@')];
        try
        {
            var created = await _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = local, Email = user, Reference = user },
                },
            }, cancellationToken: ct);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode == 422)
        {
            // Remedy: the reference may already exist (another request just created it): re-read by reference.
            var again = await Find();
            if (again is not null) return again.Value;
            throw Refusal(ex, "The billing system refused the customer details.");
        }
        catch (Exception ex) when (IsOutcomeUnknown(ex))
        {
            // Unknown outcome: settle by re-reading the customer by the reference we sent.
            var again = await Find();
            if (again is not null) return again.Value;
            throw ex is SdkException sdk ? Transport(sdk) : new BillingException(502, "The billing system failed to create the customer.", ex);
        }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    }

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        var plan = await RequireOfferedPlan(planHandle, t);
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var gate = Gates.GetOrAdd(user.ToLowerInvariant() + "|" + plan.Handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(t);
        try
        {
            var customerId = await EnsureCustomer(user, t);
            var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t));
            if (subs.Any(s => s.Subscription is { } x && IsLive(x.State) && string.Equals(x.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(409, $"You already have a subscription to '{plan.Handle}'.");

            var reference = Guid.NewGuid().ToString("N");
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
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
                }, cancellationToken: t);
                return ToDto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
            }
            catch (Exception ex) when (IsOutcomeUnknown(ex))
            {
                // Unknown outcome: settle by looking the write up by the reference we sent.
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                    if (found.Subscription is { } s) return ToDto(s);
                }
                catch (Exception inner) when (inner is SdkException or ApiException) { /* still unknown */ }
                throw new BillingException(502, "The subscription may or may not have been created; check your subscriptions before retrying.", ex);
            }
            catch (ApiException<CreateSubscriptionError> ex) { throw Refusal(ex, Typed(ex.Error)); }
            catch (ApiException ex) { throw Refusal(ex); }
            catch (SdkException ex) { throw Transport(ex); }
        }
        finally { gate.Release(); }
    });

    // pause / resume / cancel / restart: read once, answer from state when already done, otherwise write; on a refusal re-read.

    private async Task<SubscriptionDto> StateWrite(string user, int id, CancellationToken ct,
        Func<SubscriptionState?, bool?> gate, Func<SubscriptionState?, bool> alreadyDone, string refusalText,
        Func<CancellationToken, Task<SubscriptionResponse>> write)
    {
        var current = await ReadOwned(user, id, ct);
        if (alreadyDone(current.State)) return ToDto(current);
        if (gate(current.State) != true)
            throw new BillingException(409, $"{refusalText} (the subscription is {current.State?.Value ?? "in an unknown state"}).");
        try
        {
            var r = await write(ct);
            return ToDto(r.Subscription ?? await ReadSub(id, ct));
        }
        catch (Exception ex) when (ex is ApiException { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity or System.Net.HttpStatusCode.NotFound } || IsOutcomeUnknown(ex))
        {
            // Remedy / unknown outcome: re-read; when the subscription is already where the caller wanted it, answer with it.
            var fresh = await ReadOwned(user, id, ct);
            if (alreadyDone(fresh.State)) return ToDto(fresh);
            throw ex switch
            {
                ApiException<PauseSubscriptionError> e => Refusal(e, Typed(e.Error)),
                ApiException<ResumeSubscriptionError> e => Refusal(e, Typed(e.Error)),
                ApiException<ReactivateSubscriptionError> e => Refusal(e, Typed(e.Error)),
                ApiException<CancelSubscriptionError> e => Refusal(e, "The billing system refused the cancellation."),
                ApiException e => Refusal(e),
                SdkException e => Transport(e),
                _ => new BillingException(502, "The billing system failed to process the request.", ex),
            };
        }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    }

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => Bounded(ct, t => StateWrite(user, id, t,
        s => s == SubscriptionState.Active || s == SubscriptionState.Trialing, s => s == SubscriptionState.OnHold, "Only an active subscription can be paused",
        c => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => Bounded(ct, t => StateWrite(user, id, t,
        s => s == SubscriptionState.OnHold, s => s == SubscriptionState.Active || s == SubscriptionState.Trialing, "Only a paused subscription can be resumed",
        c => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => Bounded(ct, t => StateWrite(user, id, t,
        s => s != SubscriptionState.Expired, s => s == SubscriptionState.Canceled, "This subscription cannot be cancelled",
        c => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => Bounded(ct, t => StateWrite(user, id, t,
        s => s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded,
        s => s == SubscriptionState.Active || s == SubscriptionState.Trialing, "Only a cancelled subscription can be restarted",
        c => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        var current = await ReadOwned(user, id, t);
        var plan = await RequireOfferedPlan(planHandle, t);
        if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"The subscription is already on '{plan.Handle}'.");

        try
        {
            var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
            }, cancellationToken: t);
            return ToDto(r.Subscription ?? await ReadSub(id, t));
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422)
        {
            // Remedy: a subscription that is not in a migratable state (e.g. cancelled) is moved with a product update.
            _logger.LogWarning("Migrate refused for subscription {Id} ({State}); switching with a product update", id, current.State?.Value);
            var updated = await Call(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, cancellationToken: t));
            var fresh = await ReadOwned(user, id, t);
            if (!string.Equals(fresh.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw Refusal(ex, Typed(ex.Error));
            return ToDto(fresh);
        }
        catch (Exception ex) when (IsOutcomeUnknown(ex))
        {
            var fresh = await ReadOwned(user, id, t);
            if (string.Equals(fresh.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)) return ToDto(fresh);
            throw ex is SdkException sdk ? Transport(sdk) : new BillingException(502, "The billing system failed to switch the plan.", ex);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Refusal(ex, Typed(ex.Error)); }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    });

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> Usage(string user, int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in yyyy-MM-dd format.");

        var sub = await ReadOwned(user, id, t);
        var offset = (sub.CurrentPeriodStartedAt ?? sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        var result = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var page = 1;
            while (true)
            {
                var items = await Call(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = start,
                    UntilDate = end,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in items.Select(i => i.Usage).Where(u => u?.CreatedAt is not null))
                {
                    var created = u!.CreatedAt!.Value.ToOffset(offset);
                    if (DateOnly.FromDateTime(created.DateTime) != day) continue;
                    string? q = u.Quantity is { } qv ? (qv.TryGetString(out var qs) ? qs : qv.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : null) : null;
                    if (q is not null && decimal.TryParse(q, NumberStyles.Float, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntryDto(u.Id, created, q, u.Memo));
                }
                if (items.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
                page++;
            }
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, total, entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    });

    // ---------------------------------------------------------------- admin: plans

    public Task<PlanDto> AddPlan(string? name, decimal? price, int? brandId, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price can have at most two decimal places.");
        if (brandId is null) throw new BillingException(400, "brandId is required.");
        var brands = await _brands.ListAsync(t);
        var brand = brands.FirstOrDefault(b => b.Id == brandId.Value)
            ?? throw new BillingException(404, $"Brand {brandId} is not in the catalog.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"{brand.Id}-{slug}";
        var cents = (long)(price.Value * 100m);
        var familyHandle = FamilyHandle(brand.Id);

        await EnsureFamily(brand, familyHandle, t);

        try
        {
            var created = await _client.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: t);
            return ToPlan(created.Product, brand);
        }
        catch (Exception ex) when (ex is ApiException<CreateProductError> { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity } || IsOutcomeUnknown(ex))
        {
            // Remedy / unknown outcome: re-read by the handle we sent; answer with it when it is this plan.
            try
            {
                var found = (await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product;
                if (found is not null && found.ProductFamily?.Handle == familyHandle && found.PriceInCents == cents && found.ArchivedAt is null)
                    return ToPlan(found, brand);
            }
            catch (Exception inner) when (inner is SdkException or ApiException) { /* nothing found */ }
            throw ex switch
            {
                ApiException<CreateProductError> e => Refusal(e, Typed(e.Error)),
                ApiException e => Refusal(e),
                SdkException e => Transport(e),
                _ => new BillingException(502, "The billing system failed to create the plan.", ex),
            };
        }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    });

    private static PlanDto ToPlan(Product? p, CatalogBrand brand)
    {
        if (p?.Id is null || p.Handle is null) throw new BillingException(502, "The billing system returned an incomplete plan.");
        return new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, brand.Id, brand.Brand, p.PriceInCents ?? 0, FormatPrice(p.PriceInCents ?? 0), p.Interval, p.IntervalUnit?.Value);
    }

    private async Task EnsureFamily(CatalogBrand brand, string familyHandle, CancellationToken ct)
    {
        async Task<bool> Exists()
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Any(f => string.Equals(f.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));
        }
        if (await Exists()) return;
        try
        {
            await _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } },
            }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is ApiException<CreateProductFamilyError> { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity } || IsOutcomeUnknown(ex))
        {
            // Remedy: another request may have just created the family: re-read and use it.
            if (await Exists()) return;
            throw ex switch
            {
                ApiException<CreateProductFamilyError> e => Refusal(e, Typed(e.Error)),
                ApiException e => Refusal(e),
                SdkException e => Transport(e),
                _ => new BillingException(502, "The billing system failed to create the brand family.", ex),
            };
        }
        catch (ApiException ex) { throw Refusal(ex); }
        catch (SdkException ex) { throw Transport(ex); }
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        var brandIds = (await _brands.ListAsync(t)).Select(b => b.Id).ToHashSet();
        Product? product;
        try { product = (await Call(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product; }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, $"Plan {planId} does not exist."); }
        var fam = product?.ProductFamily?.Handle;
        if (product is null || product.ArchivedAt is not null || fam is null || !fam.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)
            || !int.TryParse(fam[BRAND_FAMILY_PREFIX.Length..], out var fid) || !brandIds.Contains(fid))
            throw new BillingException(404, $"Plan {planId} is not a plan of this shop.");
        if (product.DefaultProductPricePointId is null) throw new BillingException(502, "The plan has no default price point.");
        var pricePointId = product.DefaultProductPricePointId.Value;

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's main currency; set the monthly price instead.");
        if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is not a currency enabled on the billing site.");

        async Task<CurrencyPrice?> Existing()
        {
            var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: t));
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        }

        async Task Update(int currencyPriceId)
        {
            await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price.Value }] },
            }, cancellationToken: t));
        }

        var current = await Existing();
        if (current?.Id is not null)
        {
            await Update(current.Id.Value);
        }
        else
        {
            try
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: t);
            }
            catch (Exception ex) when (ex is ApiException<CreateProductCurrencyPricesError> { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity } || IsOutcomeUnknown(ex))
            {
                // Remedy: the currency may already have a price: re-read it and update it once.
                var again = await Existing();
                if (again?.Id is null)
                    throw ex switch
                    {
                        ApiException e => Refusal(e, "The billing system refused the currency price."),
                        SdkException e => Transport(e),
                        _ => new BillingException(502, "The billing system failed to set the currency price.", ex),
                    };
                await Update(again.Id.Value);
            }
            catch (ApiException ex) { throw Refusal(ex); }
            catch (SdkException ex) { throw Transport(ex); }

            // The create type takes a whole number; set the exact price when it has a fraction.
            if (decimal.Round(price.Value) != price.Value)
            {
                var created = await Existing();
                if (created?.Id is not null) await Update(created.Id.Value);
            }
        }

        var final = await Existing() ?? throw new BillingException(502, "The currency price could not be confirmed.");
        if (final.Price is null || Math.Abs((decimal)final.Price.Value - price.Value) > 0.005m)
            throw new BillingException(502, $"The billing system stored the {code} price as {final.Price}, not {price}.");
        return new CurrencyPriceDto(planId, code, price.Value.ToString("0.00", CultureInfo.InvariantCulture));
    });

    // ---------------------------------------------------------------- admin: next billing date

    public Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in yyyy-MM-dd format.");

        Subscription sub;
        try { sub = await ReadSub(id, t); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A {sub.State?.Value ?? "unknown-state"} subscription will not be billed, so its next billing date cannot be set.");

        var offset = (sub.CurrentPeriodStartedAt ?? sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        await Call(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
        }, cancellationToken: t));

        var fresh = await ReadSub(id, t);
        var confirmed = fresh.NextAssessmentAt ?? fresh.CurrentPeriodEndsAt;
        if (confirmed is null || DateOnly.FromDateTime(confirmed.Value.ToOffset(offset).DateTime) != day)
            throw new BillingException(502, "The billing system did not apply the new billing date.");
        return new NextBillingDto(id, confirmed.Value, fresh.State?.Value);
    });
}
