using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Records every request the Maxio SDK sends and answers from a per-test responder. No network.</summary>
public sealed class MaxioStub : HttpMessageHandler
{
    private readonly object _gate = new();

    public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder { get; set; } =
        (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public int Count(HttpMethod method, string pathSuffix)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));
        }
    }

    public string? LastBody(HttpMethod method, string pathSuffix)
    {
        lock (_gate)
        {
            return Requests.LastOrDefault(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal)).Body;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Buffer the body now: the SDK disposes request content after each attempt.
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, Uri.UnescapeDataString(request.RequestUri!.AbsolutePath), body));
        }
        var response = Responder(request, body);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>PublicApi host whose Maxio client talks to <see cref="MaxioStub"/> with placeholder (non-secret) settings.</summary>
public sealed class StubbedMaxioApplication : WebApplicationFactory<Program>
{
    public MaxioStub Stub { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Applied after the app's own sources, so machine-level Maxio secrets / MAXIO_* variables never reach the stubbed host.
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-api-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = "test-family",
            ["Maxio:BaseUrl"] = "https://maxio.test",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Stub);
        });
    }
}
