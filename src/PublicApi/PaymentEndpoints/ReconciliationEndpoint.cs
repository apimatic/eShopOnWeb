using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ReconciliationEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService paymentService) =>
            {
                return await HandleAsync(new ReconciliationRequest { From = from, To = to }, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE",
                "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!TryParseDate(request.From, out var from) || !TryParseDate(request.To, out var to))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE",
                "'from' and 'to' must be valid ISO-8601 date-times.");
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        var report = await paymentService.ReconcileAsync(from, to, cancellationToken);

        var response = new ReconciliationResponse(request.CorrelationId())
        {
            From = report.From,
            To = report.To,
            PayPalTransactions = report.PayPalTransactions.Select(PaymentDtoMapper.ToDto).ToList(),
            Matched = report.Matched.Select(m => new ReconciliationMatchDto
            {
                PayPalTransaction = PaymentDtoMapper.ToDto(m.PayPalTransaction),
                OrderId = m.Order.Id,
                Order = PaymentDtoMapper.ToDto(m.Order)
            }).ToList(),
            UnmatchedPayPalTransactions = report.UnmatchedPayPalTransactions.Select(PaymentDtoMapper.ToDto).ToList(),
            UnmatchedOrders = report.UnmatchedOrders.Select(PaymentDtoMapper.ToDto).ToList()
        };
        response.PayPalTransactionCount = response.PayPalTransactions.Count;
        response.MatchedCount = response.Matched.Count;
        response.UnmatchedPayPalCount = response.UnmatchedPayPalTransactions.Count;
        response.UnmatchedOrderCount = response.UnmatchedOrders.Count;
        return Results.Ok(response);
    }

    private static bool TryParseDate(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result))
        {
            return true;
        }

        // An unescaped '+' in a query string is decoded as a space.
        var repaired = value.Trim().Replace(' ', '+');
        return DateTimeOffset.TryParse(repaired, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result);
    }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}
