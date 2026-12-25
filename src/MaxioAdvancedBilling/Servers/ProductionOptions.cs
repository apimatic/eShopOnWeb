using System;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Servers;

public class ProductionOptions
{
    public UsOptions Us { get; set; } = new();
    public EuOptions Eu { get; set; } = new();

    internal UrlTemplate Resolve(ServerEnvironment environment, string path) =>
        environment switch
        {
            ServerEnvironment.Us => new UrlTemplate(Us.BaseUrl, path, [new ServerVariable("site", Us.Site)]),
            ServerEnvironment.Eu => new UrlTemplate(Eu.BaseUrl, path, [new ServerVariable("site", Eu.Site)]),
            _ => throw new ArgumentOutOfRangeException(
                nameof(environment),
                environment,
                $"{nameof(ServerEnvironment)} holds no known value.")
        };

    public class UsOptions
    {
        public string BaseUrl { get; set; } = "https://{site}.chargify.com";
        public string Site { get; set; } = "subdomain";
    }

    public class EuOptions
    {
        public string BaseUrl { get; set; } = "https://{site}.ebilling.maxio.com";
        public string Site { get; set; } = "subdomain";
    }
}
