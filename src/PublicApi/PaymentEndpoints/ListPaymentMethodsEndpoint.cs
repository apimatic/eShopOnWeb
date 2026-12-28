using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsRequest : BaseRequest
{
    public string Shopper { get; init; } = string.Empty;
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISavedCardService service) =>
            {
                return await HandleAsync(new ListPaymentMethodsRequest { Shopper = PaymentResults.Shopper(user) }, service);
            })
            .Produces<System.Collections.Generic.List<SavedCardView>>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(ListPaymentMethodsRequest request, ISavedCardService service) =>
        PaymentResults.RunAsync(async () =>
        {
            return Results.Ok(new { paymentMethods = await service.ListAsync(request.Shopper) });
        });
}
