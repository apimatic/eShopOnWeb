using System.Net;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioResilienceHandlerTests
{
    private readonly List<TimeSpan> _delays = new();

    [Fact]
    public async Task RetriesAReadThatFailsTransiently()
    {
        var (invoker, inner) = Create(_ => Status(HttpStatusCode.ServiceUnavailable), _ => Status(HttpStatusCode.BadGateway), _ => Status(HttpStatusCode.OK));

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
        Assert.Equal(2, _delays.Count);
    }

    [Fact]
    public async Task GivesUpOnAReadAfterThreeAttemptsAndReturnsTheLastResponse()
    {
        var (invoker, inner) = Create(_ => Status(HttpStatusCode.InternalServerError));

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task DoesNotRetryAnAnswerThatWillNotChange(HttpStatusCode statusCode)
    {
        var (invoker, inner) = Create(_ => Status(statusCode));

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None);

        Assert.Equal(statusCode, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task NeverReplaysAWriteWhoseOutcomeIsUnknown()
    {
        var (invoker, inner) = Create(_ => Status(HttpStatusCode.InternalServerError));
        using var response = await invoker.SendAsync(Post(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, inner.Calls);

        var (failingInvoker, failingInner) = Create(_ => ConnectionFailure());
        await Assert.ThrowsAsync<HttpRequestException>(() => failingInvoker.SendAsync(Post(), CancellationToken.None));
        Assert.Equal(1, failingInner.Calls);
    }

    [Fact]
    public async Task RetriesAWriteThatWasRateLimitedHonouringRetryAfter()
    {
        var (invoker, inner) = Create(
            _ =>
            {
                var limited = Status(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return limited;
            },
            _ => Status(HttpStatusCode.Created));

        using var response = await invoker.SendAsync(Post(), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(_delays));
    }

    [Fact]
    public async Task CapsAnExcessiveRetryAfter()
    {
        var (invoker, _) = Create(
            _ =>
            {
                var limited = Status(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
                return limited;
            },
            _ => Status(HttpStatusCode.OK));

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(_delays));
    }

    [Fact]
    public async Task RetriesAReadAfterAConnectionFailure()
    {
        var (invoker, inner) = Create(_ => ConnectionFailure(), _ => Status(HttpStatusCode.OK));

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task TimesOutEachAttemptAndReportsATimeout()
    {
        var (invoker, inner) = Create(TimeSpan.FromMilliseconds(30), async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Status(HttpStatusCode.OK);
        });

        await Assert.ThrowsAsync<TimeoutException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), CancellationToken.None));
        Assert.Equal(3, inner.Calls);

        var (writeInvoker, writeInner) = Create(TimeSpan.FromMilliseconds(30), async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Status(HttpStatusCode.OK);
        });

        await Assert.ThrowsAsync<TimeoutException>(() => writeInvoker.SendAsync(Post(), CancellationToken.None));
        Assert.Equal(1, writeInner.Calls);
    }

    [Fact]
    public async Task StopsImmediatelyWhenTheCallerCancels()
    {
        using var cancellation = new CancellationTokenSource();
        var (invoker, inner) = Create(async token =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return Status(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://maxio.test/site.json"), cancellation.Token));
        Assert.Equal(1, inner.Calls);
    }

    private static HttpRequestMessage Post() => new(HttpMethod.Post, "https://maxio.test/subscriptions.json") { Content = new StringContent("{}") };

    private static HttpResponseMessage Status(HttpStatusCode statusCode) => new(statusCode);

    private static HttpResponseMessage ConnectionFailure() => throw new HttpRequestException("connection reset");

    private (HttpMessageInvoker Invoker, ScriptedHandler Inner) Create(params Func<CancellationToken, HttpResponseMessage>[] script) =>
        Create(TimeSpan.FromSeconds(30), script.Select(step => (Func<CancellationToken, Task<HttpResponseMessage>>)(token => Task.FromResult(step(token)))).ToArray());

    private (HttpMessageInvoker Invoker, ScriptedHandler Inner) Create(params Func<CancellationToken, Task<HttpResponseMessage>>[] script) =>
        Create(TimeSpan.FromSeconds(30), script);

    private (HttpMessageInvoker Invoker, ScriptedHandler Inner) Create(TimeSpan attemptTimeout, params Func<CancellationToken, Task<HttpResponseMessage>>[] script)
    {
        var inner = new ScriptedHandler(script);
        var handler = new MaxioResilienceHandler(
            NullLogger<MaxioResilienceHandler>.Instance,
            (delay, _) =>
            {
                _delays.Add(delay);
                return Task.CompletedTask;
            },
            attemptTimeout)
        {
            InnerHandler = inner
        };
        return (new HttpMessageInvoker(handler), inner);
    }

    /// <summary>Plays the scripted outcomes in order; the last one repeats.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<CancellationToken, Task<HttpResponseMessage>>[] _script;
        private int _calls;

        public ScriptedHandler(Func<CancellationToken, Task<HttpResponseMessage>>[] script) => _script = script;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            return _script[Math.Min(index, _script.Length - 1)](cancellationToken);
        }
    }
}
