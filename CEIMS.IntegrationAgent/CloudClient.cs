using Microsoft.Extensions.Options;

namespace CEIMS.IntegrationAgent;

internal sealed class CloudOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 120;
    public bool Valid() => !Enabled || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && string.IsNullOrEmpty(uri.UserInfo + uri.Query + uri.Fragment)
        && AgentId.Length is > 0 and <= 100 && ApiKey.Length == 64 && TimeoutSeconds is >= 5 and <= 300);
}

internal sealed class CloudClient(HttpClient http, IOptions<CloudOptions> options)
{
    public bool Enabled => options.Value.Enabled;
    public async Task SendAsync(string path, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Add("X-CEIMS-Agent", options.Value.AgentId);
        request.Headers.Add("X-CEIMS-Key", options.Value.ApiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
}
