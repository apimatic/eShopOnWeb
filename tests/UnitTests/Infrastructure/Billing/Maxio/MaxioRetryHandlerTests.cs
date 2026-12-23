using System.Net;
using System.Net.Http.Headers;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioRetryHandlerTests
{
    private readonly StubHttpMessageHandler _inner = new();
    private readonly MaxioOptions _options = TestOptionsMonitor.ValidOptions();

    public MaxioRetryHandlerTests()
    {
        _options.MaxRetries = 2;
    }

    private HttpMessageInvoker CreateInvoker()
    {
        return new HttpMessageInvoker(new MaxioRetryHandler(new TestOptionsMonitor(_options), NullLogger<MaxioRetryHandler>.Instance)
        {
            BaseDelay = TimeSpan.FromMilliseconds(1),
            InnerHandler = _inner
        });
    }

    private static HttpRequestMessage Get() => new(HttpMethod.Get, "https://acme.chargify.com/site.json");

    private static HttpRequestMessage Post() => new(HttpMethod.Post, "https://acme.chargify.com/subscriptions.json")
    {
        Content = new StringContent("""{"subscription":{}}""")
    };

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RetriesReadsAfterTransientStatus(HttpStatusCode transient)
    {
        _inner.Respond(transient).Respond(transient).Respond(HttpStatusCode.OK, "{}");

        using var response = await CreateInvoker().SendAsync(Get(), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, _inner.Requests.Count);
    }

    [Fact]
    public async Task RetriesReadsAfterNetworkFailure()
    {
        _inner.Throw(new HttpRequestException("reset")).Respond(HttpStatusCode.OK, "{}");

        using var response = await CreateInvoker().SendAsync(Get(), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _inner.Requests.Count);
    }

    [Fact]
    public async Task GivesUpAfterTheConfiguredNumberOfRetriesAndReturnsTheLastAnswer()
    {
        _inner.Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.ServiceUnavailable);

        using var response = await CreateInvoker().SendAsync(Get(), CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(3, _inner.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task DoesNotRetryDefinitiveAnswers(HttpStatusCode statusCode)
    {
        _inner.Respond(statusCode);

        using var response = await CreateInvoker().SendAsync(Get(), CancellationToken.None);

        Assert.Equal(statusCode, response.StatusCode);
        Assert.Single(_inner.Requests);
    }

    [Fact]
    public async Task NeverRepeatsAWriteThatMayHaveBeenApplied()
    {
        _inner.Respond(HttpStatusCode.BadGateway);
        using (var response = await CreateInvoker().SendAsync(Post(), CancellationToken.None))
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }

        _inner.Throw(new HttpRequestException("reset"));
        await Assert.ThrowsAsync<HttpRequestException>(() => CreateInvoker().SendAsync(Post(), CancellationToken.None));

        Assert.Equal(2, _inner.Requests.Count);
    }

    [Fact]
    public async Task RepeatsAWriteThatWasRateLimitedHonouringRetryAfter()
    {
        _inner.Respond(HttpStatusCode.TooManyRequests, configure: r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(20)))
            .Respond(HttpStatusCode.Created, "{}");

        using var response = await CreateInvoker().SendAsync(Post(), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, _inner.Requests.Count);
        Assert.Equal(_inner.Requests[0].Body, _inner.Requests[1].Body);
    }

    [Fact]
    public async Task TimesOutAnAttemptThatNeverAnswers()
    {
        _options.TimeoutSeconds = 1;
        _options.MaxRetries = 0;
        var invoker = new HttpMessageInvoker(new MaxioRetryHandler(new TestOptionsMonitor(_options), NullLogger<MaxioRetryHandler>.Instance)
        {
            InnerHandler = new HangingHandler()
        });

        await Assert.ThrowsAsync<TimeoutException>(() => invoker.SendAsync(Get(), CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationStopsTheAttemptWithoutRetrying()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var hanging = new HangingHandler();
        var invoker = new HttpMessageInvoker(new MaxioRetryHandler(new TestOptionsMonitor(_options), NullLogger<MaxioRetryHandler>.Instance)
        {
            InnerHandler = hanging
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(Get(), cancellation.Token));

        Assert.Equal(1, hanging.Attempts);
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
