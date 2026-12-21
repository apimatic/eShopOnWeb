using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class UpdateDebtDetailsRequest : DebtRequestBase
{
    public UpdateDebtDetailsRequest(string buyerId, string debtId, DebtDetailsRequest details, CancellationToken cancellationToken)
        : base(buyerId, cancellationToken)
    {
        DebtId = debtId;
        Details = details;
    }

    public string DebtId { get; }
    public DebtDetailsRequest Details { get; }
}

public class UpdateDebtDetailsResponse : BaseResponse
{
    public UpdateDebtDetailsResponse(Guid correlationId) : base(correlationId) { }

    public DebtDto Debt { get; set; } = new();
}

/// <summary>
/// Saves the account number, billing address and/or card expiry of one of the shopper's debts with Spinwheel.
/// </summary>
public class UpdateDebtDetailsEndpoint : IEndpoint<IResult, UpdateDebtDetailsRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, HttpRequest httpRequest, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointSupport.BuyerId(user);
                if (buyerId is null)
                {
                    return DebtEndpointSupport.Unauthorized();
                }

                return await DebtEndpointSupport.RunAsync(async () =>
                {
                    var details = await DebtEndpointSupport.ReadBodyAsync<DebtDetailsRequest>(httpRequest, cancellationToken);
                    return await HandleAsync(new UpdateDebtDetailsRequest(buyerId, debtId, details, cancellationToken), debtService);
                });
            })
            .Accepts<DebtDetailsRequest>("application/json")
            .Produces<UpdateDebtDetailsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(UpdateDebtDetailsRequest request, DebtService debtService)
    {
        var debt = await debtService.SaveDetailsAsync(request.BuyerId, request.DebtId, request.Details, request.CancellationToken);
        return Results.Ok(new UpdateDebtDetailsResponse(request.CorrelationId()) { Debt = debt });
    }
}
