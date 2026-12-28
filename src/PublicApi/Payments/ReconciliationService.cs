using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record ReconMatched(string? TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency, string? InitiatedAt, int OrderId, string Via);
public record ReconPayPalOnly(string? TransactionId, string? ReferenceId, string? InvoiceId, string? EventCode, string? Status, decimal? Amount, string? Currency, string? InitiatedAt);
public record ReconEshopOnly(int OrderId, string Kind, string PayPalId, string OrderStatus, decimal? Amount, DateTimeOffset At);
public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool IsComplete, int PagesRead, int Windows, string? TruncationReason,
    IReadOnlyList<ReconMatched> Matched, IReadOnlyList<ReconPayPalOnly> PayPalNotInEshop, IReadOnlyList<ReconEshopOnly> EshopNotInPayPal, string Note);

/// <summary>Lines PayPal's own transaction record for a range up against eShop's orders. Reads every page of every window.</summary>
public class ReconciliationService
{
    private const int MaxPages = 200;                              // backstop against a provider that never ends a listing
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);   // PayPal's range limit per search
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalGateway paypal, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");

        // PayPal answers at most 31 days per search: walk the range in windows.
        var transactions = new List<PayPalTransaction>();
        int pages = 0, windows = 0;
        string? truncated = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);

        try
        {
            for (var start = from; start < to && truncated is null; start += MaxWindow)
            {
                var end = start + MaxWindow < to ? start + MaxWindow : to;
                windows++;
                var page = 1;
                while (true)
                {
                    if (pages >= MaxPages) { truncated = $"stopped after {MaxPages} pages"; break; }
                    var result = await _paypal.SearchTransactionsAsync(start, end, page, budget.Token);
                    pages++;
                    transactions.AddRange(result.Items);
                    if (result.Items.Count == 0 || result.TotalPages is null || page >= result.TotalPages) break;
                    page++;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            truncated = "time budget exhausted";
        }
        catch (PayPalException ex) when (transactions.Count > 0)
        {
            truncated = $"PayPal failed mid-way ({ex.Message})";
            _logger.LogError("Reconciliation cut short: {Reason}", truncated);
        }

        // eShop side: every PayPal id the app holds for an order created on or before the end of the range.
        var orders = await _db.Orders.AsNoTracking().Include(o => o.Payment).Where(o => o.Payment != null && o.OrderDate <= to).ToListAsync();
        var refunds = await _db.PaymentRefunds.AsNoTracking().ToListAsync();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        var known = new List<ReconEshopOnly>();
        foreach (var o in orders)
        {
            var p = o.Payment!;
            void Add(string? id, string kind, decimal? amount, DateTimeOffset at)
            {
                if (string.IsNullOrEmpty(id)) return;
                byId[id] = o.Id;
                if (at >= from && at <= to) known.Add(new ReconEshopOnly(o.Id, kind, id, o.Status.ToString(), amount, at));
            }
            Add(p.AuthorizationId, "authorization", p.AuthorizedAmount, o.OrderDate);
            Add(p.CaptureId, "capture", p.CapturedAmount, p.CapturedAt ?? o.OrderDate);
            foreach (var r in refunds.Where(r => r.OrderId == o.Id)) Add(r.PayPalRefundId, "refund", r.Amount, r.CreatedAt);
        }

        var matched = new List<ReconMatched>();
        var paypalOnly = new List<ReconPayPalOnly>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in transactions.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()))
        {
            int orderId; string via;
            if (t.TransactionId is not null && byId.TryGetValue(t.TransactionId, out orderId)) via = "transaction_id";
            else if (t.ReferenceId is not null && byId.TryGetValue(t.ReferenceId, out orderId)) via = "paypal_reference_id";
            else if (TryOrderFrom(t.InvoiceId, out orderId)) via = "invoice_id";
            else if (int.TryParse(t.CustomField, NumberStyles.None, CultureInfo.InvariantCulture, out orderId) && orders.Any(o => o.Id == orderId)) via = "custom_field";
            else
            {
                paypalOnly.Add(new ReconPayPalOnly(t.TransactionId, t.ReferenceId, t.InvoiceId, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt));
                continue;
            }
            if (t.TransactionId is not null) seen.Add(t.TransactionId);
            if (t.ReferenceId is not null) seen.Add(t.ReferenceId);
            matched.Add(new ReconMatched(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, orderId, via));
        }

        var eshopOnly = known.Where(k => !seen.Contains(k.PayPalId)).ToList();
        return new ReconciliationReport(from, to, truncated is null, pages, windows, truncated, matched, paypalOnly, eshopOnly,
            "PayPal's reporting lags live activity by up to ~3 hours, so very recent payments can appear under eshopNotInPayPal until it catches up. " +
            "Authorization-only holds are not settled transactions and may legitimately be absent from PayPal's report.");
    }

    private static bool TryOrderFrom(string? invoiceId, out int orderId)
    {
        orderId = 0;
        return invoiceId is not null && invoiceId.StartsWith("eshop-", StringComparison.Ordinal)
            && int.TryParse(invoiceId.AsSpan(6, (invoiceId.IndexOf('-', 6) is var d and > 0 ? d : invoiceId.Length) - 6), NumberStyles.None, CultureInfo.InvariantCulture, out orderId);
    }
}
