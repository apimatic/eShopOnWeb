using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Reconciliation;

public interface IReconciliationService
{
    Task<ReconciliationResponse> GetReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public sealed class ReconciliationService : IReconciliationService
{
    private const int PageSize = 500;
    private const int MaxPagesPerChunk = 1000;
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(CatalogContext db, PayPalServerSdkClient client, Microsoft.Extensions.Options.IOptions<PayPalSettings> settings, ILogger<ReconciliationService> logger)
    {
        _db = db;
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<ReconciliationResponse> GetReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (start > end)
        {
            throw new AppValidationException("Query parameter 'from' must be earlier than or equal to 'to'.");
        }

        var isComplete = true;
        var transactions = new List<TransactionInformation>();
        var cursor = start;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));

        while (cursor <= end)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > end) chunkEnd = end;
            if (chunkEnd <= cursor) chunkEnd = cursor.AddSeconds(1);

            var chunkResult = await FetchChunkAsync(cursor, chunkEnd, budget.Token);
            transactions.AddRange(chunkResult.Transactions);
            if (!chunkResult.IsComplete) isComplete = false;
            cursor = chunkEnd.AddSeconds(1);
        }

        var orders = await _db.Orders.AsNoTracking().ToListAsync(cancellationToken);
        var payments = await _db.Payments.AsNoTracking().ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.AsNoTracking().ToListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var paymentsByOrder = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());
        var paymentsById = payments.ToDictionary(p => p.Id);
        var identifierToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var payment in payments)
        {
            AddIdentifier(identifierToOrder, payment.PayPalOrderId, payment.OrderId);
            AddIdentifier(identifierToOrder, payment.AuthorizationId, payment.OrderId);
            AddIdentifier(identifierToOrder, payment.CaptureId, payment.OrderId);
            AddIdentifier(identifierToOrder, payment.InvoiceId, payment.OrderId);
            AddIdentifier(identifierToOrder, $"ESW-{payment.OrderId}", payment.OrderId);
            AddIdentifier(identifierToOrder, payment.OrderId.ToString(CultureInfo.InvariantCulture), payment.OrderId);
        }

        foreach (var refund in refunds)
        {
            AddIdentifier(identifierToOrder, refund.PayPalRefundId, refund.OrderId);
            if (paymentsById.TryGetValue(refund.PaymentRecordId, out var payment))
            {
                AddIdentifier(identifierToOrder, payment.PayPalOrderId, payment.OrderId);
            }
        }

        var matchedOrderIds = new HashSet<int>();
        var transactionRows = new List<ReconciliationTransactionRow>();
        foreach (var info in transactions)
        {
            var matchedOrderId = MatchOrder(info, identifierToOrder);
            if (matchedOrderId.HasValue)
            {
                matchedOrderIds.Add(matchedOrderId.Value);
            }

            transactionRows.Add(new ReconciliationTransactionRow
            {
                TransactionId = info.TransactionId,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                InitiationDate = info.TransactionInitiationDate,
                GrossAmount = MoneyFormatting.Parse(info.TransactionAmount?.Value),
                FeeAmount = MoneyFormatting.Parse(info.FeeAmount?.Value),
                Currency = info.TransactionAmount?.CurrencyCode ?? string.Empty,
                InvoiceId = info.InvoiceId,
                CustomId = info.CustomField,
                PayPalReferenceId = info.PaypalReferenceId,
                PayPalReferenceIdType = info.PaypalReferenceIdType?.Value,
                MatchedOrderId = matchedOrderId,
                MatchStatus = matchedOrderId.HasValue ? "matched" : "paypal_only"
            });
        }

        var orderRows = new List<ReconciliationOrderRow>();
        foreach (var order in orders.Where(o => o.OrderDate >= start && o.OrderDate <= end).OrderBy(o => o.Id))
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            var hasPaymentActivity = payment is not null && (!string.IsNullOrWhiteSpace(payment.PayPalOrderId)
                || !string.IsNullOrWhiteSpace(payment.AuthorizationId)
                || !string.IsNullOrWhiteSpace(payment.CaptureId)
                || order.PaymentState != ApplicationCore.Entities.OrderAggregate.PaymentState.AwaitingPayment);
            if (!hasPaymentActivity) continue;

            var isMatched = matchedOrderIds.Contains(order.Id);
            orderRows.Add(new ReconciliationOrderRow
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = payment?.Currency ?? _settings.Currency.ToUpperInvariant(),
                PaymentState = order.PaymentState.ToString(),
                FulfilmentState = order.FulfilmentState.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                MatchStatus = isMatched ? "matched" : "eshop_only"
            });
        }

        var payPalOnly = transactionRows.Where(t => t.MatchStatus == "paypal_only").ToList();
        var eShopOnly = orderRows.Where(o => o.MatchStatus == "eshop_only").ToList();
        var gaps = new List<ReconciliationGap>();
        gaps.AddRange(payPalOnly.Select(t => new ReconciliationGap
        {
            Kind = "paypal_only",
            TransactionId = t.TransactionId,
            Message = $"PayPal transaction {t.TransactionId} ({t.EventCode}, {t.Status}) is not matched to any eShop order."
        }));
        gaps.AddRange(eShopOnly.Select(o => new ReconciliationGap
        {
            Kind = "eshop_only",
            OrderId = o.OrderId,
            Message = $"eShop order {o.OrderId} ({o.PaymentState}) has no matching PayPal transaction in the requested range."
        }));

        if (!isComplete)
        {
            _logger.LogWarning("Reconciliation report for {From}..{To} was truncated by the page safety cap", start, end);
        }

        return new ReconciliationResponse
        {
            From = start,
            To = end,
            Currency = _settings.Currency.ToUpperInvariant(),
            IsComplete = isComplete,
            Truncated = !isComplete,
            TransactionCount = transactionRows.Count,
            OrderCount = orderRows.Count,
            Transactions = transactionRows,
            Orders = orderRows,
            PayPalOnly = payPalOnly,
            EShopOnly = eShopOnly,
            Gaps = gaps
        };
    }

    private async Task<(List<TransactionInformation> Transactions, bool IsComplete)> FetchChunkAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var all = new List<TransactionInformation>();
        var page = 1;
        while (page <= MaxPagesPerChunk)
        {
            var request = new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                Page = page,
                PageSize = PageSize
            };

            SearchResponse response;
            try
            {
                response = await _client.TransactionSearch.SearchTransactions(request, null, ct);
            }
            catch (ApiException<RawError> ex)
            {
                throw PayPalErrorMapper.FromRaw("SearchTransactions", ex.Error);
            }
            catch (SdkException ex)
            {
                throw PayPalErrorMapper.FromTransport("SearchTransactions", ex);
            }

            var items = response.TransactionDetails?
                .Where(d => d.TransactionInfo is not null)
                .Select(d => d.TransactionInfo!)
                .ToList() ?? new List<TransactionInformation>();
            all.AddRange(items);

            var totalPages = response.TotalPages ?? 0;
            if (items.Count == 0) return (all, true);
            if (totalPages > 0 && page >= totalPages) return (all, true);
            if (items.Count < PageSize) return (all, true);
            page++;
        }

        return (all, false);
    }

    private static void AddIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return;
        map.TryAdd(identifier, orderId);
    }

    private static int? MatchOrder(TransactionInformation info, Dictionary<string, int> identifierToOrder)
    {
        var candidates = new List<string?>
        {
            info.InvoiceId,
            info.CustomField,
            info.TransactionId,
            info.PaypalReferenceId
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (identifierToOrder.TryGetValue(candidate, out var orderId)) return orderId;
            if (candidate.StartsWith("ESW-", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(candidate[4..], out var parsed)
                && identifierToOrder.TryGetValue(parsed.ToString(CultureInfo.InvariantCulture), out var parsedOrderId))
            {
                return parsedOrderId;
            }
            if (int.TryParse(candidate, out var numericOrderId) && identifierToOrder.TryGetValue(numericOrderId.ToString(CultureInfo.InvariantCulture), out var numericMatch))
            {
                return numericMatch;
            }
        }

        return null;
    }
}

public class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool IsComplete { get; set; }
    public bool Truncated { get; set; }
    public int TransactionCount { get; set; }
    public int OrderCount { get; set; }
    public List<ReconciliationTransactionRow> Transactions { get; set; } = new();
    public List<ReconciliationOrderRow> Orders { get; set; } = new();
    public List<ReconciliationTransactionRow> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrderRow> EShopOnly { get; set; } = new();
    public List<ReconciliationGap> Gaps { get; set; } = new();
}

public class ReconciliationTransactionRow
{
    public string? TransactionId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? InitiationDate { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal FeeAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = string.Empty;
}

public class ReconciliationOrderRow
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfilmentState { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public string MatchStatus { get; set; } = string.Empty;
}

public class ReconciliationGap
{
    public string Kind { get; set; } = string.Empty;
    public int? OrderId { get; set; }
    public string? TransactionId { get; set; }
    public string Message { get; set; } = string.Empty;
}
