using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioBillingServiceUnknownOutcomeTests
{
    [Fact]
    public async Task PauseSettlesUnknownOutcomeByReadingSubscription()
    {
        var calls = new List<(HttpMethod Method, string Path)>();

        var handler = new StubHandler(request =>
        {
            calls.Add((request.Method, request.RequestUri!.AbsolutePath));

            if (request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("connection reset");
            }

            var state = calls.Count(call => call.Method == HttpMethod.Get) == 1
                ? "active"
                : "on_hold";

            var json = "{\"subscription\":{\"id\":123,\"state\":\"" + state +
                "\",\"balance_in_cents\":0,\"customer\":{\"id\":55},\"product\":{\"handle\":\"basic\"}}}";

            return Json(json);
        });

        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Retry = RetryOptions.Disabled()
            });

        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new CatalogContext(dbOptions);
        db.MaxioCustomerLinks.Add(new MaxioCustomerLink
        {
            Username = "shopper@example.com",
            CustomerId = 55,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = new MaxioBillingService(
            client,
            db,
            new EfRepository<CatalogBrand>(db),
            null!,
            NullLogger<MaxioBillingService>.Instance);

        var result = await service.PauseAsync("shopper@example.com", 123, CancellationToken.None);

        Assert.Equal("on_hold", result.State);
        Assert.Equal(1, calls.Count(call => call.Method == HttpMethod.Post));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
