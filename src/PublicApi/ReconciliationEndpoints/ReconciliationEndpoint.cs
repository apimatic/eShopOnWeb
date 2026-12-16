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

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService paymentService) =>
            {
                return await HandleAsync(from, to, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public Task<IResult> HandleAsync(PaymentService paymentService)
    {
        throw new InvalidOperationException("Use the range-scoped overload.");
    }

    public async Task<IResult> HandleAsync(string? from, string? to, PaymentService paymentService)
    {
        if (!TryParseDate(from, out var fromDate))
        {
            throw new PaymentException(400, "InvalidFromDate", "The 'from' query parameter must be an ISO-8601 date-time.");
        }

        if (!TryParseDate(to, out var toDate))
        {
            throw new PaymentException(400, "InvalidToDate", "The 'to' query parameter must be an ISO-8601 date-time.");
        }

        var response = await paymentService.ReconcileAsync(fromDate, toDate, default);
        return Results.Ok(response);
    }

    private static bool TryParseDate(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
    }
}
