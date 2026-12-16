using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, HttpContext>
{
    private readonly PaymentService _paymentService;

    public ReconciliationEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                var from = httpContext.Request.Query["from"].ToString();
                var to = httpContext.Request.Query["to"].ToString();
                return await HandleAsync(new ReconciliationRequest { From = from, To = to }, httpContext);
            })
            .Produces<ReconciliationReport>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(ReconciliationRequest request, HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            if (!TryParseDate(request.From, out var from) || !TryParseDate(request.To, out var to))
            {
                throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "Query parameters 'from' and 'to' must be valid ISO-8601 date-times.");
            }
            var report = await _paymentService.ReconcileAsync(from, to, httpContext.RequestAborted);
            return Results.Ok(report);
        });
    }

    private static bool TryParseDate(string? value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed);
    }
}
