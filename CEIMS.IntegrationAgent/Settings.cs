namespace CEIMS.IntegrationAgent;

internal sealed class BioTimeOptions
{
    public string BaseUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 60;
    public bool AllowHttp { get; set; }

    public bool ValidUrl() => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (AllowHttp && uri.Scheme == "http"))
        && string.IsNullOrEmpty(uri.UserInfo + uri.Query + uri.Fragment);
}

internal sealed class AgentOptions
{
    public string DataRoot { get; set; } = @"G:\CEIMS\AgentData";
    public int IntervalSeconds { get; set; } = 300;
}
