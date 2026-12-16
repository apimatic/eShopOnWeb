using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, IReconciliationService>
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
            (string? from, string? to, [FromServices] IReconciliationService service) =>
            {
                return await HandleAsync(new ReconciliationRequest { From = from, To = to }, service);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, IReconciliationService service)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!TryParseIso8601(request.From, out var from))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'from' value must be a valid ISO-8601 date-time.");
        }
        if (!TryParseIso8601(request.To, out var to))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' value must be a valid ISO-8601 date-time.");
        }
        if (to < from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date-time must be on or after the 'from' date-time.");
        }

        var result = await service.GetReportAsync(from, to, _httpContextAccessor.HttpContext?.RequestAborted ?? default);
        var response = new ReconciliationResponse(request.CorrelationId())
        {
            From = result.From,
            To = result.To,
            PayPalTransactions = result.PayPalTransactions.Select(ReconciliationDtoMapper.ToDto).ToList(),
            Matched = result.Matched.Select(m => new ReconciliationMatchDto
            {
                OrderId = m.OrderId,
                PaymentStatus = m.PaymentStatus,
                PayPalTransaction = ReconciliationDtoMapper.ToDto(m.PayPalTransaction)
            }).ToList(),
            UnmatchedPayPalTransactions = result.UnmatchedPayPalTransactions.Select(ReconciliationDtoMapper.ToDto).ToList(),
            UnmatchedOrders = result.UnmatchedOrders.Select(o => new ReconciliationOrderDto
            {
                OrderId = o.OrderId,
                PaymentStatus = o.PaymentStatus,
                Total = o.Total,
                Currency = o.Currency,
                OrderDate = o.OrderDate,
                PayPalOrderId = o.PayPalOrderId,
                AuthorizationId = o.AuthorizationId,
                CaptureId = o.CaptureId,
                RefundedAmount = o.RefundedAmount
            }).ToList()
        };
        return Results.Ok(response);
    }

    private static bool TryParseIso8601(string? value, out DateTimeOffset result)
    {
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
            out result);
    }
}
