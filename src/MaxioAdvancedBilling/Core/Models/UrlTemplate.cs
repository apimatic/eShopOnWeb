namespace MaxioAdvancedBilling.Core.Models;

internal readonly record struct UrlTemplate(string BaseUrl, string Path, ServerVariable[] Variables);

internal static class UrlTemplateExtensions
{
    extension(UrlTemplate urlTemplate)
    {
        public string ResolveBaseUrl()
        {
            var baseUrl = urlTemplate.BaseUrl;
            foreach (var (key, value) in urlTemplate.Variables)
                baseUrl = baseUrl.Replace($"{{{key}}}", value);

            return baseUrl.TrimEnd('/');
        }
    }
}
