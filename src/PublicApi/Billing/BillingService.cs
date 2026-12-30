using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio. Maxio is the system of record: nothing about plans, customers or subscriptions is kept here.
/// A shopper's identity is the JWT name, stored as the Maxio customer reference.
/// </summary>
public sealed class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int MaxProductPages = 50;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 10;
    private const int PageSize = 200;

    /// <summary>Every write passes this, so the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Turns _turns;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Turns turns, ILogger<BillingService> logger)
    {
        _client = client;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResponse> ListPlansAsync(CancellationToken aborted) =>
        Bounded(aborted, write: false, async ct =>
        {
            var (products, truncated) = await OfferedAsync(ct);
            return new PlanListResponse { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
        });

    public Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken aborted)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most 2 decimals.");

        return Bounded(aborted, write: true, async ct =>
        {
            // The family named after the brand; two requests for a new brand take turns so only one family is made.
            var familyId = await _turns.Take("family|" + brand.ToLowerInvariant(), async () =>
            {
                var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
                var existing = families.Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null
                        && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
                if (existing?.Id != null) return existing.Id.Value;

                var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
                    }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
                return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system did not return the new brand family.");
            }, ct);

            var product = await Call<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = NewHandle(name),
                            Description = name.Trim(),
                            PriceInCents = (long)(monthlyPrice * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
            var made = product.Product ?? throw new BillingException(502, "The billing system did not return the new plan.");
            return ToPlan(made);
        });
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken aborted)
    {
        currency = (currency ?? "").Trim().ToUpperInvariant();
        if (currency.Length != 3 || !currency.All(char.IsLetter)) throw new BillingException(400, "currency must be a 3-letter currency code.");
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");

        return Bounded(aborted, write: true, ct => _turns.Take($"currency|{planId}|{currency}", async () =>
        {
            var product = (await CallRaw(() => _client.Products.ReadProduct(
                new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct),
                notFound: "Plan not found.")).Product;
            if (product == null) throw new BillingException(404, "Plan not found.");
            if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point to carry a currency price.");

            async Task<CurrencyPrice?> Existing()
            {
                var pp = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true
                    }, cancellationToken: ct));
                return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }

            CurrencyPrice? Matching(CurrencyPrice? c) => c != null && c.Price != null && (decimal)c.Price.Value == price ? c : null;

            CurrencyPriceDto ToDto(CurrencyPrice c) => new()
            {
                PlanId = planId,
                Currency = currency,
                Price = (decimal)(c.Price ?? 0),
                FormattedPrice = c.FormattedPrice
            };

            var current = await Existing();
            if (Matching(current) is { } same) return ToDto(same);

            try
            {
                if (current?.Id == null)
                {
                    // The create call takes whole units; a fractional price is set exactly by the update that follows.
                    var created = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = currency,
                                        Price = (int)Math.Round(price, MidpointRounding.AwayFromZero),
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                }
                            }
                        }, SendOnce, ct), e => ErrorsMessage(e.TryGetErrorArrayMapResponseModel(out var m) ? m : null));
                    current = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    if (Matching(current) is { } ok) return ToDto(ok);
                }
                if (current?.Id == null) throw new BillingException(502, "The billing system did not return the new currency price.");
                var priceId = current.Id.Value;
                var updated = await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = priceId, Price = (double)price } }
                        }
                    }, SendOnce, ct), e => ErrorsMessage(e.TryGetErrorArrayMapResponseModel(out var m) ? m : null));
                var after = updated.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                return ToDto(after ?? throw new BillingException(502, "The billing system did not return the currency price."));
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                var again = Matching(await Existing());
                if (again != null) return ToDto(again);
                throw;
            }
        }, ct));
    }

    /// <summary>A readable, unique handle: plans are subscribed to by handle, and two plans may share a name.</summary>
    private static string NewHandle(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray());
        slug = string.Join("-", slug.Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        return (slug.Length == 0 ? "plan" : slug) + "-" + Guid.NewGuid().ToString("N")[..8];
    }

    // -------------------------------------------------------- subscriptions

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string user, string planHandle, CancellationToken aborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        return Bounded(aborted, write: true, ct => _turns.Take($"subscribe|{user}|{planHandle}", async () =>
        {
            var (products, truncated) = await OfferedAsync(ct);
            var plan = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan == null)
            {
                if (truncated) throw new BillingException(502, "The plan list is incomplete, so the plan cannot be confirmed. Try again later.");
                throw new BillingException(400, $"'{planHandle}' is not a plan that can be subscribed to.");
            }

            var customerId = await EnsureCustomerAsync(user, ct);

            async Task<Subscription?> Live()
            {
                var subs = await CallRaw(() => _client.Customers.ListCustomerSubscriptions(
                    new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
                return subs.Select(s => s.Subscription).FirstOrDefault(s => s != null
                    && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                    && IsLive(s));
            }

            if (await Live() is { } already) return (ToSub(already), false);

            var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            try
            {
                var created = await Call<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
                return (ToSub(created.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.")), true);
            }
            catch (BillingException b) when (b.OutcomeUnknown || b.Status == 409)
            {
                if (await Live() is { } landed) return (ToSub(landed), false);
                throw;
            }
        }, ct));
    }

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken aborted) =>
        Bounded(aborted, write: false, async ct =>
        {
            var sub = await OwnedAsync(user, id, ct);
            var dto = ToSub(sub);

            decimal due = 0;
            var complete = true;
            var page = 1;
            while (true)
            {
                var p = page;
                var resp = await CallRaw(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = id,
                    Status = InvoiceStatus.Open,
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: ct));
                var invoices = resp.Invoices ?? Array.Empty<Invoice>();
                foreach (var inv in invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0) due += d;
                }
                if (invoices.Count < PageSize) break;
                if (++page > MaxInvoicePages) { complete = false; break; }
            }

            dto.Paid = complete && (sub.BalanceInCents ?? 0) <= 0 && due <= 0;
            dto.PaidCheckComplete = complete;
            return dto;
        });

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken aborted) =>
        Transition(user, id, aborted, new[] { "on_hold" }, new[] { "active", "trialing" },
            ct => Call<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, SendOnce, ct),
                e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)), "paused");

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken aborted) =>
        Transition(user, id, aborted, new[] { "active", "trialing" }, new[] { "on_hold" },
            ct => Call<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce, ct),
                e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)), "resumed (only a paused subscription can be resumed)");

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken aborted) =>
        Transition(user, id, aborted, new[] { "canceled" }, new[] { "active", "trialing", "on_hold", "past_due", "unpaid", "trial_ended", "awaiting_signup" },
            ct => Call<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, SendOnce, ct),
                null), "canceled");

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken aborted) =>
        Transition(user, id, aborted, new[] { "active", "trialing" }, new[] { "canceled" }, ct => ReactivateAsync(id, ct),
            "restarted (only a canceled subscription can be restarted)");

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string planHandle, CancellationToken aborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        return Bounded(aborted, write: true, ct => _turns.Take($"sub|{id}", async () =>
        {
            var sub = await OwnedAsync(user, id, ct);
            var (products, truncated) = await OfferedAsync(ct);
            var plan = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan == null)
            {
                if (truncated) throw new BillingException(502, "The plan list is incomplete, so the plan cannot be confirmed. Try again later.");
                throw new BillingException(400, $"'{planHandle}' is not a plan that can be switched to.");
            }

            var state = StateOf(sub);
            var onPlan = string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
            if (onPlan && state is "active" or "trialing") return ToSub(sub);
            if (state is not ("active" or "trialing" or "canceled"))
                throw new BillingException(409, $"A subscription that is {state} cannot be switched to another plan.");

            async Task<bool> Done()
            {
                var now = await ReadAsync(id, ct);
                return string.Equals(now.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) && StateOf(now) is "active" or "trialing";
            }

            try
            {
                if (state == "canceled")
                {
                    if (!onPlan)
                    {
                        await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                            }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
                    }
                    var restarted = await ReactivateAsync(id, ct);
                    return ToSub(restarted.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
                }
                var migrated = await Call<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
                return ToSub(migrated.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                if (await Done()) return ToSub(await ReadAsync(id, ct));
                throw;
            }
        }, ct));
    }

    public Task<UsageResponse> UsageAsync(string user, int id, string? date, CancellationToken aborted)
    {
        if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");

        return Bounded(aborted, write: false, async ct =>
        {
            await OwnedAsync(user, id, ct);
            var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id, InUse = true },
                cancellationToken: ct));

            var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();
            foreach (var comp in metered)
            {
                var componentId = comp!.ComponentId!.Value;
                var dto = new UsageComponentDto { ComponentId = componentId, Name = comp.Name };
                var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var page = 1;
                while (true)
                {
                    var p = page;
                    var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(
                        new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = componentId,
                            SinceDate = since,
                            UntilDate = until,
                            Page = p,
                            PerPage = PageSize
                        }, cancellationToken: ct));
                    if (usages.Count == 0) break;
                    foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null))
                    {
                        // The day is the site-local calendar date, i.e. the date in the offset Maxio returns.
                        if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue;
                        var qty = QuantityOf(u);
                        dto.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = qty, Memo = u.Memo, CreatedAt = u.CreatedAt });
                        dto.TotalQuantity += qty;
                    }
                    if (++page > MaxUsagePages) { dto.Truncated = true; break; }
                }
                result.Truncated |= dto.Truncated;
                result.Components.Add(dto);
            }
            return result;
        });
    }

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken aborted)
    {
        if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "The next billing date must be in the future.");

        return Bounded(aborted, write: true, ct => _turns.Take($"sub|{id}", async () =>
        {
            var sub = await ReadAsync(id, ct);
            var state = StateOf(sub);
            if (state is not ("active" or "trialing"))
                throw new BillingException(409, $"A subscription that is {state} is not billed, so it has no next billing date to set.");

            bool Matches(Subscription s) => s.NextAssessmentAt != null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.UtcDateTime) == day;
            if (Matches(sub)) return ToSub(sub);

            // Date-only means noon, as Maxio treats a date given without a time.
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            try
            {
                var updated = await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));
                return ToSub(updated.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                var again = await ReadAsync(id, ct);
                if (Matches(again)) return ToSub(again);
                throw;
            }
        }, ct));
    }

    // -------------------------------------------------------------- helpers

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken ct) =>
        // Keep what the shopper still owes, rather than letting a restart wipe it.
        Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, SendOnce, ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null));

    /// <summary>
    /// Moves a subscription to a state. A record already in a wanted state is the answer; otherwise the write is sent once.
    /// </summary>
    private Task<SubscriptionDto> Transition(string user, int id, CancellationToken aborted, string[] wanted, string[] allowedFrom,
        Func<CancellationToken, Task<SubscriptionResponse>> act, string verb) =>
        Bounded(aborted, write: true, ct => _turns.Take($"sub|{id}", async () =>
        {
            var sub = await OwnedAsync(user, id, ct);
            var state = StateOf(sub);
            if (wanted.Contains(state)) return ToSub(sub);
            if (!allowedFrom.Contains(state))
                throw new BillingException(409, $"A subscription that is {state} cannot be {verb}.");
            try
            {
                var resp = await act(ct);
                return ToSub(resp.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
            }
            catch (BillingException b) when (b.OutcomeUnknown)
            {
                var again = await ReadAsync(id, ct);
                if (wanted.Contains(StateOf(again))) return ToSub(again);
                throw;
            }
        }, ct));

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var resp = await CallRaw(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            notFound: "Subscription not found.");
        return resp.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>The subscription, if it belongs to the caller; otherwise 404 (never reveal another shopper's id).</summary>
    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var c = await CallRaw(() => _client.Customers.ReadCustomerByReference(
                    new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
                return c.Customer?.Id;
            }
            catch (BillingException b) when (b.Status == 404) { return null; }
        }

        if (await Find() is { } id) return id;
        if (!user.Contains('@'))
            throw new BillingException(422, "A billing account needs an email address, and this sign-in name is not one.");

        var local = user[..user.IndexOf('@')];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(parts[^1]) : "Shopper";
        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = user, Reference = user }
                    }
                }, SendOnce, ct), e => e.TryGetCustomerErrorResponseModel(out var m) && m?.Errors != null
                    ? "Could not create the billing account: " + m.Errors
                    : null);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing system did not return the customer.");
        }
        catch (BillingException b) when (b.OutcomeUnknown || b.Status == 422)
        {
            if (await Find() is { } landed) return landed;
            throw;
        }
    }

    private async Task<(List<Product> Products, bool Truncated)> OfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var p = page;
            var resp = await CallRaw(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            if (resp.Count == 0) return (all, false);
            all.AddRange(resp.Select(r => r.Product).Where(x => x != null && x.ArchivedAt == null)!);
        }
        return (all, true);
    }

    private static bool IsLive(Subscription s) => StateOf(s) is not ("canceled" or "expired" or "failed_to_create");

    private static string StateOf(Subscription s) => s.State?.Value ?? "unknown";

    private static decimal QuantityOf(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = p.ProductFamily?.Name
    };

    private static SubscriptionDto ToSub(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt
    };

    // ----------------------------------------------------- error boundary

    private async Task<T> Bounded<T>(CancellationToken aborted, bool write, Func<CancellationToken, Task<T>> work)
    {
        // A read stops when the caller hangs up; a write runs to the budget, so a hang-up never cuts it after Maxio may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && (write || !aborted.IsCancellationRequested))
        {
            throw new BillingException(504, write
                ? "The billing system did not answer in time; whether the change took effect is unknown."
                : "The billing system did not answer in time.", outcomeUnknown: write);
        }
        catch (BillingException b)
        {
            if (b.Status >= 500) _logger.LogError(b, "Billing call failed with {Status}", b.Status);
            else _logger.LogWarning("Billing call refused with {Status}: {Message}", b.Status, b.Message);
            throw;
        }
    }

    private static Task<T> CallRaw<T>(Func<Task<T>> call, string? notFound = null) => Guard(call, ex =>
        ex is ApiException<RawError> a ? FromStatus((int)a.StatusCode, a.StatusCode == HttpStatusCode.NotFound ? notFound ?? "Not found." : null, ex) : null);

    private static Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? describe) where TErr : ApiError => Guard(call, ex =>
        ex is ApiException<TErr> a ? FromStatus((int)a.StatusCode, describe?.Invoke(a.Error), ex) : null);

    private static async Task<T> Guard<T>(Func<Task<T>> call, Func<Exception, BillingException?> typed)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw typed(ex) ?? Transport(ex) ?? new BillingException(502, "The billing system failed unexpectedly.", false, ex);
        }
    }

    private static BillingException? Transport(Exception ex) => ex switch
    {
        ResponseDeserializationException r when (int)r.StatusCode is >= 200 and < 300 =>
            new BillingException(502, "The billing system answered with something unreadable; whether the change took effect is unknown.", true, ex),
        ApiException a => FromStatus((int)a.StatusCode, null, ex),
        SdkTimeoutException => new BillingException(504, "The billing system did not answer in time; whether the change took effect is unknown.", true, ex),
        SdkConnectionException => new BillingException(502, "The billing system could not be reached; whether the change took effect is unknown.", true, ex),
        AuthSchemeException => new BillingException(502, "The billing system is not available.", false, ex),
        _ => null
    };

    private static BillingException FromStatus(int status, string? message, Exception inner)
    {
        // Our credentials or our quota are not the caller's fault; an unmapped 5xx is an unknown.
        var outStatus = status switch { 401 or 403 => 502, 429 => 503, >= 500 => 502, _ => status };
        var text = outStatus >= 500
            ? "The billing system is unavailable."
            : message ?? status switch
            {
                404 => "Not found.",
                409 => "The billing system refused this because of the current state.",
                422 => "The billing system refused the request.",
                _ => $"The billing system refused the request ({status})."
            };
        return new BillingException(outStatus, text, false, inner);
    }

    private static string? ListMessage(ErrorListResponseModel? m) =>
        m?.Errors is { Count: > 0 } e ? string.Join("; ", e) : null;

    private static string? ErrorsMessage(ErrorArrayMapResponseModel? m)
    {
        if (m?.Errors is not { Count: > 0 } e) return null;
        static IEnumerable<string> Texts(System.Text.Json.JsonElement v) =>
            v.ValueKind == System.Text.Json.JsonValueKind.Array ? v.EnumerateArray().Select(x => x.ToString()) : new[] { v.ToString() };
        return string.Join("; ", e.Select(kv => $"{kv.Key}: {string.Join(", ", Texts(kv.Value).Distinct())}"));
    }
}
