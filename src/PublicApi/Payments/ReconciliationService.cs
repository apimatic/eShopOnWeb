using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalTransactionView(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, DateTimeOffset? Date,
    string? Currency, string? Amount, string? InvoiceId, string? CustomField, int? MatchedOrderId, string? MatchedBy);

public sealed record EShopRecordView(int OrderId, string Kind, string PayPalId, DateTimeOffset At, decimal Amount);

public sealed record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    bool Complete, string? TruncatedReason, int WindowsCovered, int CallsMade, DateTimeOffset? LastRefreshed,
    IReadOnlyList<PayPalTransactionView> Matched,
    IReadOnlyList<PayPalTransactionView> InPayPalNotInEShop,
    IReadOnlyList<EShopRecordView> InEShopNotInPayPal);

public sealed class ReconciliationService
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31) - TimeSpan.FromSeconds(1);
    private const int PageSize = 500;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly ILogger<ReconciliationService> _log;

    public ReconciliationService(CatalogContext db, PayPalGateway gateway, IOptions<PayPalSettings> settings, ILogger<ReconciliationService> log)
    {
        _db = db; _gateway = gateway; _settings = settings.Value; _log = log;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");
        if (from < DateTimeOffset.UtcNow.AddYears(-3)) throw PaymentException.Invalid("PayPal only reports on the previous three years.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(_settings.ReconciliationBudgetSeconds));

        var transactions = new List<PayPalServerSdk.Models.TransactionInformation>();
        DateTimeOffset? lastRefreshed = null;
        string? truncated = null;
        int calls = 0, windows = 0;

        // PayPal answers at most 31 days per call and 500 rows per page: walk every window, and every page of it.
        for (var start = from.ToUniversalTime(); start < to && truncated is null;)
        {
            var end = start + MaxWindow < to ? start + MaxWindow : to.ToUniversalTime();
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (calls >= _settings.ReconciliationMaxCalls) { truncated = $"call ceiling of {_settings.ReconciliationMaxCalls} reached"; break; }
                try
                {
                    calls++;
                    var res = await _gateway.SearchTransactions(Fmt(start), Fmt(end), page, PageSize, budget.Token);
                    foreach (var d in res.TransactionDetails ?? []) if (d.TransactionInfo is not null) transactions.Add(d.TransactionInfo);
                    totalPages = res.TotalPages ?? 1;
                    if (DateTimeOffset.TryParse(res.LastRefreshedDatetime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lr)) lastRefreshed = lr;
                    page++;
                }
                catch (PaymentException ex)
                {
                    truncated = $"PayPal failed window {Fmt(start)}..{Fmt(end)} page {page}: {ex.Message}";
                    _log.LogWarning("Reconciliation stopped: {Reason}", truncated);
                    break;
                }
            }
            if (truncated is null) windows++;
            start = end.AddSeconds(1);
        }

        // eShop's side of the range: what we stored from PayPal's answers
        var fromU = from.ToUniversalTime(); var toU = to.ToUniversalTime();
        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var known = new Dictionary<string, (int OrderId, string Kind)>(StringComparer.Ordinal);
        void Know(string? id, int orderId, string kind) { if (!string.IsNullOrEmpty(id)) known[id] = (orderId, kind); }
        foreach (var p in payments)
        {
            Know(p.PayPalOrderId, p.OrderId, "paypal-order");
            Know(p.AuthorizationId, p.OrderId, "authorization");
            Know(p.CaptureId, p.OrderId, "capture");
            foreach (var r in p.Refunds) Know(r.RefundId, p.OrderId, "refund");
        }

        var refToOrder = payments.ToDictionary(p => p.Reference, p => p.OrderId, StringComparer.Ordinal);
        var matched = new List<PayPalTransactionView>();
        var paypalOnly = new List<PayPalTransactionView>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in transactions.GroupBy(t => t.TransactionId).Select(g => g.First()))
        {
            int? orderId = null; string? by = null;
            if (t.TransactionId is not null && known.TryGetValue(t.TransactionId, out var k1)) { orderId = k1.OrderId; by = "transactionId:" + k1.Kind; }
            else if (t.PaypalReferenceId is not null && known.TryGetValue(t.PaypalReferenceId, out var k2)) { orderId = k2.OrderId; by = "referenceId:" + k2.Kind; }
            else if (TryOrderRef(t.InvoiceId, refToOrder, out var o1)) { orderId = o1; by = "invoiceId"; }
            else if (TryOrderRef(t.CustomField, refToOrder, out var o2)) { orderId = o2; by = "customField"; }
            var view = new PayPalTransactionView(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode?.ToString(), t.TransactionStatus?.ToString(),
                ParseDate(t.TransactionInitiationDate), t.TransactionAmount?.CurrencyCode, t.TransactionAmount?.Value, t.InvoiceId, t.CustomField, orderId, by);
            if (t.TransactionId is not null) seenIds.Add(t.TransactionId);
            if (t.PaypalReferenceId is not null) seenIds.Add(t.PaypalReferenceId);
            (orderId is null ? paypalOnly : matched).Add(view);
        }

        // eShop captures/refunds inside the range that PayPal's list does not contain (only meaningful when the walk was complete)
        var eshopOnly = new List<EShopRecordView>();
        if (truncated is null)
        {
            foreach (var p in payments)
            {
                if (p.CaptureId is not null && p.CapturedAt is { } ca && ca >= fromU && ca <= toU && !seenIds.Contains(p.CaptureId))
                    eshopOnly.Add(new EShopRecordView(p.OrderId, "capture", p.CaptureId, ca, p.CapturedAmount ?? p.Amount));
                foreach (var r in p.Refunds)
                    if (r.RefundId is not null && r.CreatedAt >= fromU && r.CreatedAt <= toU && !seenIds.Contains(r.RefundId))
                        eshopOnly.Add(new EShopRecordView(p.OrderId, "refund", r.RefundId, r.CreatedAt, r.Amount));
            }
        }

        return new ReconciliationReport(from, to, truncated is null, truncated, windows, calls, lastRefreshed, matched, paypalOnly, eshopOnly);
    }

    private static string Fmt(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    /// <summary>Invoice id / custom field we sent are "eshop-{reference}" (refunds: "eshop-{reference}-{hash}").</summary>
    private static bool TryOrderRef(string? s, Dictionary<string, int> refToOrder, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrEmpty(s) || !s.StartsWith("eshop-", StringComparison.Ordinal)) return false;
        return refToOrder.TryGetValue(s["eshop-".Length..].Split('-')[0], out orderId);
    }
}
