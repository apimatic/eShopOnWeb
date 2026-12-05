using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The API wired to the Mindbody sandbox. The credentials come from the environment variables the
/// sandbox account is published in; nothing is stored in the repository. Without them the sandbox
/// tests report themselves as inconclusive.
/// </summary>
public static class StudioSandboxApp
{
    private static readonly Lazy<WebApplicationFactory<Program>?> _app = new(Create);

    public static bool Available => _app.Value is not null;

    public static HttpClient NewClient(string? token = null)
    {
        var client = _app.Value!.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static WebApplicationFactory<Program>? Create()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
            ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
            ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
            ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
        };
        foreach (var value in settings.Values)
            if (string.IsNullOrWhiteSpace(value)) return null;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings)));
    }
}
