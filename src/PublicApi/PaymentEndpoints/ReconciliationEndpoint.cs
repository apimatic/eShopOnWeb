using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record ReconciliationCall(DateTimeOffset From, DateTimeOffset To);

/// <summary>GET /api/reconciliation?from=&amp;to= - operator: PayPal's transactions for the range against eShop's records.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationCall, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateTimeOffset from, DateTimeOffset to, ReconciliationService service, CancellationToken ct) =>
                Results.Ok(await service.RunAsync(from, to, ct)))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationCall call, ReconciliationService service) =>
        Results.Ok(await service.RunAsync(call.From, call.To, CancellationToken.None));
}
