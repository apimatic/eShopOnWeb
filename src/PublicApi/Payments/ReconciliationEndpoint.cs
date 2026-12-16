using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, HttpContext>
{
    private readonly IReconciliationService _reconciliationService;

    public ReconciliationEndpoint(IReconciliationService reconciliationService)
    {
        _reconciliationService = reconciliationService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, HttpContext httpContext) =>
            {
                return await HandleAsync(new ReconciliationRequest { From = from, To = to }, httpContext);
            })
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, HttpContext httpContext)
    {
        var from = ParseDate(request.From, "from");
        var to = ParseDate(request.To, "to");
        if (from > to)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE",
                "The 'from' date must be on or before the 'to' date.");
        }

        var report = await _reconciliationService.ReconcileAsync(from, to, httpContext.RequestAborted);
        return Results.Ok(report);
    }

    private static DateTimeOffset ParseDate(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(400, "INVALID_DATE",
                $"The '{parameterName}' query parameter is required and must be an ISO-8601 date-time.");
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            throw new PaymentOperationException(400, "INVALID_DATE",
                $"The '{parameterName}' query parameter must be an ISO-8601 date-time.");
        }

        return parsed;
    }
}
