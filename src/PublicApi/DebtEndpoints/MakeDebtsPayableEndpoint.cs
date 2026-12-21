using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the details for a list of debts, then reports which can now be paid (feature 3). One debt's
/// rejected details do not stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MakeDebtsPayableRequest request, ClaimsPrincipal user,
                   ISpinwheelDebtService service, CancellationToken ct) =>
            {
                var callerId = DebtEndpointHelpers.GetCallerId(user);
                if (string.IsNullOrWhiteSpace(callerId))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "The caller could not be identified." },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                if (request?.Debts is null || request.Debts.Count == 0)
                {
                    return Results.Json(new DebtErrorResponse { Reason = "Provide at least one debt." },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (request.Debts.Any(d => string.IsNullOrWhiteSpace(d.DebtId)))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "Every debt needs a debtId." },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var debts = request.Debts
                    .Select(d => (d.DebtId!, new DebtDetailsInput
                    {
                        AccountNumber = d.AccountNumber,
                        BillingAddress = d.BillingAddress.ToInput(),
                        CardExpiry = d.CardExpiry,
                    }))
                    .ToList();

                try
                {
                    var results = await service.MakePayableAsync(callerId, debts, ct);
                    return Results.Ok(new MakeDebtsPayableResponse { Debts = results.ToList() });
                }
                catch (SpinwheelException ex)
                {
                    return ex.ToResult();
                }
            })
            .Produces<MakeDebtsPayableResponse>()
            .WithTags("DebtEndpoints");
    }
}
