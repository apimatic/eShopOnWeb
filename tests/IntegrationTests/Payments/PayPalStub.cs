#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>
/// An HttpMessageHandler standing in for PayPal. Answers the OAuth token request itself and routes every other
/// request to the test's responder. Bodies and headers are captured while still readable.
/// </summary>
public sealed class PayPalStub : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

    public PayPalStub(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

    public List<(HttpMethod Method, string Path, string? Body, string? RequestId, string? Prefer)> Calls { get; } = new();

    public int Count(HttpMethod method, string pathSuffix) => Calls.Count(c => c.Method == method && c.Path.EndsWith(pathSuffix));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/oauth2/token"))
        {
            return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer","expires_in":32400}""");
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((request.Method, path, body, Header(request, "PayPal-Request-Id"), Header(request, "Prefer")));
        var response = _responder(request, body);
        response.RequestMessage = request;
        return response;
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage ConnectionReset() => throw new HttpRequestException("connection reset by peer (test)");

    public static PayPalPaymentGateway Gateway(PayPalStub stub, Action<PayPalSettings>? configure = null)
    {
        var settings = new PayPalSettings
        {
            ClientId = "test-client",
            ClientSecret = "test-secret",
            Environment = "sandbox",
            Currency = "USD",
            CallBudget = TimeSpan.FromSeconds(20),
            ReportBudget = TimeSpan.FromSeconds(20),
        };
        configure?.Invoke(settings);
        var client = new PayPalServerSdkClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-client", ClientSecret = "test-secret" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(10),
        });
        return new PayPalPaymentGateway(client, Options.Create(settings), NullLogger<PayPalPaymentGateway>.Instance);
    }
}
