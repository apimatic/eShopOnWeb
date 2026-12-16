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

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, HttpContext>
{
    private readonly IPaymentMethodService _paymentMethodService;

    public SavePaymentMethodEndpoint(IPaymentMethodService paymentMethodService)
    {
        _paymentMethodService = paymentMethodService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(request, httpContext);
            })
            .Produces<SavedCardView>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, HttpContext httpContext)
    {
        var ownerId = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        var cardRequest = request.ResolveCard();
        var savedCard = await _paymentMethodService.SaveCardAsync(ownerId!, new SaveCardCommand
        {
            Card = cardRequest.ToModel(),
            Alias = request.Alias ?? request.Card?.Alias
        }, httpContext.RequestAborted);

        return Results.Created($"api/payment-methods/{savedCard.PaymentMethodId}", savedCard);
    }
}
