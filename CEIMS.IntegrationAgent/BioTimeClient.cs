using System.Net;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace CEIMS.IntegrationAgent;

internal sealed class BioTimeClient(HttpClient http, IOptions<BioTimeOptions> options)
{
    private string? token;

    private async Task AuthenticateAsync(CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api-token-auth/", new
        {
            username = options.Value.Username,
            password = options.Value.Password
        }, ct);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        token = body.RootElement.GetProperty("token").GetString();
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Missing authentication token.");
    }

    internal async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (token is null)
                await AuthenticateAsync(ct);

            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", token);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                token = null;
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            return document.RootElement.Clone();
        }
        throw new InvalidOperationException("Authentication retry exhausted.");
    }

    internal Uri ResolveAttendancePage(string link, Uri? current = null)
    {
        var origin = http.BaseAddress ?? throw new InvalidOperationException("Missing BioTime base address.");
        var endpoint = new Uri(origin, "iclock/api/transactions/");
        if (!Uri.TryCreate(current ?? origin, link, out var target) ||
            target.Scheme != origin.Scheme ||
            !string.Equals(target.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            target.Port != origin.Port || target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            !string.Equals(target.AbsolutePath.TrimEnd('/'), endpoint.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Unsafe or unexpected BioTime attendance pagination URL.");
        }
        return target;
    }

    public async Task<List<Dictionary<string, JsonElement>>> FetchAsync(string directory, CancellationToken ct)
    {
        string[] fields = directory switch
        {
            "employees" => ["id", "emp_code", "first_name", "last_name", "department", "area"],
            "departments" => ["id", "dept_code", "dept_name", "code", "name", "parent_dept"],
            "areas" => ["id", "area_code", "area_name", "code", "name"],
            _ => throw new ArgumentException("Unknown directory.")
        };
        var rows = new List<Dictionary<string, JsonElement>>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int? expected = null;
        for (var page = 1; page <= 10000; page++)
        {
            var root = await GetAsync($"personnel/api/{directory}/?page={page}&page_size=100", ct);
            var array = root;
            var envelope = root.ValueKind == JsonValueKind.Object;
            if (envelope && !root.TryGetProperty("data", out array) && !root.TryGetProperty("results", out array))
                throw new InvalidOperationException($"{directory}: unknown response envelope.");
            if (array.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"{directory}: expected array.");
            foreach (var row in array.EnumerateArray())
            {
                if (!row.TryGetProperty("id", out var id) || id.ValueKind == JsonValueKind.Null || !ids.Add(id.ToString()))
                    throw new InvalidOperationException($"{directory}: missing or repeated ID.");
                var projected = new Dictionary<string, JsonElement>();
                foreach (var field in fields)
                {
                    if (row.TryGetProperty(field, out var value))
                        projected[field] = value.Clone();
                }
                rows.Add(projected);
            }
            if (!envelope)
                return rows;
            if (root.TryGetProperty("count", out var count))
            {
                if (!int.TryParse(count.ToString(), out var total) || total < rows.Count || (expected.HasValue && expected != total))
                    throw new InvalidOperationException($"{directory}: invalid or changing count.");
                expected = total;
            }
            var hasNext = root.TryGetProperty("next", out var next);
            var finished = hasNext && (next.ValueKind is JsonValueKind.Null or JsonValueKind.False || next.ToString() == "");
            if (expected == rows.Count && (!hasNext || finished))
                return rows;
            if (finished || array.GetArrayLength() == 0)
            {
                if (expected.HasValue && expected != rows.Count)
                    throw new InvalidOperationException($"{directory}: incomplete pagination.");
                return rows;
            }
            if (!hasNext && !expected.HasValue && array.GetArrayLength() < 100)
                return rows;
        }
        throw new InvalidOperationException($"{directory}: page limit exceeded.");
    }
}
