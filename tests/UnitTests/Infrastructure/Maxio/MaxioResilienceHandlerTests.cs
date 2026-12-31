using System.Net;
using System.Net.Http.Headers;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioResilienceHandlerTests
{
    private static HttpResponseMessage Failure(HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static async Task<(HttpStatusCode Status, int Attempts)> Send(HttpMethod method,
        params HttpStatusCode[] statuses)
    {
        var queue = new Queue<HttpStatusCode>(statuses);
        var stub = new StubHttpHandler(_ => Failure(queue.Count > 1 ? queue.Dequeue() : queue.Peek()));
        using var invoker = new HttpMessageInvoker(
            new MaxioResilienceHandler(new MaxioConcurrencyLimiter()) { InnerHandler = stub });

        using var response = await invoker.SendAsync(
            new HttpRequestMessage(method, "https://acme.chargify.com/subscriptions.json"), CancellationToken.None);

        return (response.StatusCode, stub.Requests.Count);
    }

    [Fact]
    public async Task RetriesAFailedRead()
    {
        var result = await Send(HttpMethod.Get, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        Assert.Equal((HttpStatusCode.OK, 2), result);
    }

    [Fact]
    public async Task GivesUpAfterTwoRetries()
    {
        var result = await Send(HttpMethod.Get, HttpStatusCode.ServiceUnavailable);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, 3), result);
    }

    [Fact]
    public async Task DoesNotResendAWriteThatMayHaveBeenApplied()
    {
        var result = await Send(HttpMethod.Post, HttpStatusCode.ServiceUnavailable, HttpStatusCode.Created);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, 1), result);
    }

    [Fact]
    public async Task ResendsAWriteThatWasRateLimited()
    {
        var result = await Send(HttpMethod.Post, HttpStatusCode.TooManyRequests, HttpStatusCode.Created);

        Assert.Equal((HttpStatusCode.Created, 2), result);
    }
}
