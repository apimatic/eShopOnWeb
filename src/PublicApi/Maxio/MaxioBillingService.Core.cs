using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Subscription billing on top of Maxio (system of record). Shared plumbing lives here.</summary>
public partial class MaxioBillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    // Maxio allows 4 concurrent calls per site.
    private static readonly SemaphoreSlim Gate = new(4, 4);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient maxio, Converge converge,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _maxio = maxio;
        _converge = converge;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- budget

    /// <summary>A read: bounded by the budget and the caller's abort. A write: bounded by the budget alone.</summary>
    private static CancellationTokenSource Bound(CancellationToken ct, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---------------------------------------------------------------- error translation (one ladder)

    private static BillingException Translate(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(detail) ? $"Maxio answered {code}." : detail!;
        if (code is 401 or 403) return new BillingException(502, "Billing provider is unavailable.", inner);
        if (code == 429) return new BillingException(503, "Billing provider is busy, try again later.", inner);
        if (code is >= 400 and < 500) return new BillingException(code, text, inner);
        return new BillingException(502, "Billing provider failed to process the request.", inner);
    }

    /// <summary>Calls a Case B operation (error body is a RawError).</summary>
    private Task<T> CallRaw<T>(Func<Task<T>> call) =>
        Run(call, ex => ex is ApiException<RawError> r ? Translate(r.StatusCode, RawText(r.Error), r) : null);

    /// <summary>Calls a Case A operation whose typed error is <typeparamref name="TErr"/>.</summary>
    private Task<T> Call<T, TErr>(Func<Task<T>> call) where TErr : ApiError =>
        Run(call, ex => ex is ApiException<TErr> t ? Translate(t.StatusCode, TypedText(t.Error), t) : null);

    private async Task<T> Run<T>(Func<Task<T>> call, Func<Exception, BillingException?> apiError)
    {
        await Gate.WaitAsync();
        try
        {
            return await call();
        }
        catch (ApiException ex) when (apiError(ex) is { } translated)
        {
            throw translated;
        }
        catch (ApiException ex)
        {
            // ResponseDeserializationException and any ApiException<T> we did not name
            if (ex is ResponseDeserializationException)
                throw new BillingException(502, "Billing provider returned a response that could not be processed.", ex);
            throw Translate(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "Billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(504, "The billing request took too long.", ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string? RawText(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(s);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("errors", out var e))
                    return e.ToString();
            }
            catch (System.Text.Json.JsonException) { }
            return s.Length > 300 ? s[..300] : s;
        }
        catch (Exception) { return null; }
    }

    private static string? ListErrors(IReadOnlyList<string> l) => l.Count > 0 ? string.Join("; ", l) : null;

    /// <summary>Reads the typed 422 body of any Case A error this service calls (the concrete type is known per call).</summary>
    private static string? TypedText(ApiError e)
    {
        string? text = e switch
        {
            CreateSubscriptionError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            UpdateSubscriptionError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            PauseSubscriptionError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            ResumeSubscriptionError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            ReactivateSubscriptionError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            MigrateSubscriptionProductError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            CreateProductError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            CreateProductFamilyError x when x.TryGetErrorListResponse1(out var b) => ListErrors(b.Errors),
            CancelSubscriptionError x when x.TryGetCancelSubscriptionErrorResponse(out var b) => Json(b),
            CreateProductCurrencyPricesError x when x.TryGetErrorArrayMapResponse1(out var b) => Json(b.Errors),
            UpdateProductCurrencyPricesError x when x.TryGetErrorArrayMapResponse1(out var b) => Json(b.Errors),
            CreateCustomerError x when x.TryGetCustomerErrorResponse1(out var b) => Json(b.Errors),
            _ => null,
        };
        if (text is null && e.TryGetRawError(out var raw)) text = RawText(raw);
        return text;
    }

    private static string? Json(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors)
    {
        if (errors is null) return null;
        // Maxio repeats a message once per price level: keep each once
        var flat = errors.ToDictionary(kv => kv.Key, kv => kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
            ? kv.Value.EnumerateArray().Select(v => v.ToString()).Distinct().ToArray()
            : new[] { kv.Value.ToString() });
        return System.Text.Json.JsonSerializer.Serialize(flat);
    }

    private static string? Json(object? o) => o is null ? null : System.Text.Json.JsonSerializer.Serialize(o);

    private static bool IsStatus(BillingException ex, int code) => ex.StatusCode == code;
    private static bool Unsettled(BillingException ex) => ex.StatusCode is >= 400 and < 500 or 502 or 504;

    // ---------------------------------------------------------------- identity & brands

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        var dash = false;
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) { sb.Append(ch); dash = false; }
            else if (!dash && sb.Length > 0) { sb.Append('-'); dash = true; }
        }
        return sb.ToString().Trim('-');
    }

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return all.ToDictionary(b => b.Id, b => b.Brand);
    }

    private static int? BrandIdOf(MaxioProduct p)
    {
        var h = p.ProductFamily?.Handle;
        if (h is not null && h.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal) &&
            int.TryParse(h.AsSpan(BrandFamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return id;
        return null;
    }

    private static PlanDto ToPlan(MaxioProduct p, string brand) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = brand,
    };

    // ---------------------------------------------------------------- subscription helpers

    private static bool Owns(MaxioSubscription s, string username) =>
        string.Equals(s.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase);

    private async Task<MaxioSubscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            var r = await CallRaw(() => _maxio.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (BillingException ex) when (IsStatus(ex, 404))
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>Another shopper's subscription is indistinguishable from a missing one.</summary>
    private async Task<MaxioSubscription> OwnedSub(int id, string username, CancellationToken ct)
    {
        var s = await ReadSub(id, ct);
        if (!Owns(s, username)) throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static SubscriptionDto ToDto(MaxioSubscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Billing provider did not report the subscription balance.");
        var balance = s.BalanceInCents.Value;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value ?? "",
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = balance <= 0,
            BalanceDue = Math.Max(balance, 0) / 100m,
            NextBillingAt = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private static bool Is(MaxioSubscription s, params SubscriptionState[] states) =>
        s.State is { } st && states.Any(x => x == st);

    private static bool Live(MaxioSubscription s) => Is(s, SubscriptionState.Active, SubscriptionState.Trialing);
}
