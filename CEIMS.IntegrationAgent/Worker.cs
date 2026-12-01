using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CEIMS.IntegrationAgent;

internal sealed class Worker(BioTimeClient client, CloudClient cloud, IOptions<AgentOptions> options, RunMode mode,
    IHostApplicationLifetime lifetime, ILogger<Worker> logger, AttendanceSync attendance) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        do
        {
            if (cloud.Enabled)
            {
                try { await cloud.SendAsync("api/integration-agents/heartbeat", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning("Cloud heartbeat failed: {Type}", ex.GetType().Name); }
            }
            try
            {
                Directory.CreateDirectory(settings.DataRoot);
                var departments = await client.FetchAsync("departments", stoppingToken);
                var areas = await client.FetchAsync("areas", stoppingToken);
                var employees = await client.FetchAsync("employees", stoppingToken);
                var target = Path.Combine(settings.DataRoot, "directory.json");
                var temp = Path.Combine(settings.DataRoot, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    await using (var stream = File.Create(temp))
                    {
                        await JsonSerializer.SerializeAsync(stream, new
                        {
                            fetchedAtUtc = DateTimeOffset.UtcNow,
                            departments,
                            areas,
                            employees
                        }, new JsonSerializerOptions { WriteIndented = true }, stoppingToken);
                    }
                    stoppingToken.ThrowIfCancellationRequested();
                    File.Move(temp, target, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                logger.LogInformation("Retrieved {Employees} employees, {Departments} departments, {Areas} areas.", employees.Count, departments.Count, areas.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Do not log response bodies, employee records or credentials.
                logger.LogError("Directory retrieval failed: {Type}; HTTP status: {Status}", ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                if (mode.Once)
                    Environment.ExitCode = 1;
            }
            if (cloud.Enabled && !stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var file = Path.Combine(settings.DataRoot, "directory.json");
                    await using var stream = File.OpenRead(file);
                    using var content = new StreamContent(stream);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    await cloud.SendAsync("api/integration-agents/biotime/directory", content, stoppingToken);
                    logger.LogInformation("Cloud directory upload accepted.");
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Cloud upload failed: {Type}; HTTP status: {Status}", ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                    if (mode.Once) Environment.ExitCode = 1;
                }
            }
            if (mode.Once)
            {
                try { await attendance.RunAsync(stoppingToken); }
                
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
{
    logger.LogError(
        ex,
        "Attendance synchronization failed: {Message}",
        ex.Message);

    Environment.ExitCode = 1;
}

                lifetime.StopApplication();
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(settings.IntervalSeconds), stoppingToken);
        } while (!stoppingToken.IsCancellationRequested);
    }
}
