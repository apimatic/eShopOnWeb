using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationResponse, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ReconciliationEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(new ReconciliationResponse(), orderPaymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationResponse response, IOrderPaymentService orderPaymentService)
    {
        var query = _httpContextAccessor.HttpContext?.Request.Query;
        var from = query?["from"].ToString();
        var to = query?["to"].ToString();
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fromDate) ||
            !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var toDate))
        {
            throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times (for example 2026-12-01T00:00:00Z).");
        }

        var report = await orderPaymentService.ReconcileAsync(fromDate, toDate, default);
        response.From = report.From;
        response.To = report.To;
        response.PayPalTransactions = report.PayPalTransactions.Select(t => new PayPalTransactionDto
        {
            TransactionId = t.Transaction.TransactionId,
            ReferenceId = t.Transaction.ReferenceId,
            ReferenceIdType = t.Transaction.ReferenceIdType,
            EventCode = t.Transaction.EventCode,
            Status = t.Transaction.Status,
            Amount = t.Transaction.Amount,
            Currency = t.Transaction.Currency,
            FeeAmount = t.Transaction.FeeAmount,
            InitiationDate = t.Transaction.InitiationDate,
            InvoiceId = t.Transaction.InvoiceId,
            CustomField = t.Transaction.CustomField,
            InstrumentType = t.Transaction.InstrumentType,
            InstrumentSubType = t.Transaction.InstrumentSubType,
            MatchedOrderId = t.MatchedOrderId,
            MatchStatus = t.Matched ? "Matched" : "Unmatched"
        }).ToList();
        response.UnmatchedPayPalTransactions = report.PayPalTransactions
            .Where(t => !t.Matched)
            .Select(t => new PayPalTransactionDto
            {
                TransactionId = t.Transaction.TransactionId,
                ReferenceId = t.Transaction.ReferenceId,
                ReferenceIdType = t.Transaction.ReferenceIdType,
                EventCode = t.Transaction.EventCode,
                Status = t.Transaction.Status,
                Amount = t.Transaction.Amount,
                Currency = t.Transaction.Currency,
                FeeAmount = t.Transaction.FeeAmount,
                InitiationDate = t.Transaction.InitiationDate,
                InvoiceId = t.Transaction.InvoiceId,
                CustomField = t.Transaction.CustomField,
                InstrumentType = t.Transaction.InstrumentType,
                InstrumentSubType = t.Transaction.InstrumentSubType,
                MatchedOrderId = null,
                MatchStatus = "Unmatched"
            }).ToList();
        response.MatchedOrders = report.MatchedOrders.Select(ToOrderDto).ToList();
        response.UnmatchedOrders = report.UnmatchedOrders.Select(ToOrderDto).ToList();
        response.Summary = new ReconciliationSummaryDto
        {
            PayPalTransactionCount = report.PayPalTransactions.Count,
            MatchedTransactionCount = report.MatchedTransactionCount,
            UnmatchedTransactionCount = report.UnmatchedTransactionCount,
            MatchedOrderCount = report.MatchedOrders.Count,
            UnmatchedOrderCount = report.UnmatchedOrders.Count
        };

        return Results.Ok(response);
    }

    private static ReconciliationOrderDto ToOrderDto(ReconciliationOrder order)
    {
        return new ReconciliationOrderDto
        {
            OrderId = order.OrderId,
            OrderDate = order.OrderDate,
            Total = order.Total,
            Currency = order.Currency,
            PaymentStatus = order.PaymentStatus,
            FulfilmentStatus = order.FulfilmentStatus,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            CaptureId = order.CaptureId,
            CapturedAmount = order.CapturedAmount,
            RefundedAmount = order.RefundedAmount
        };
    }
}
