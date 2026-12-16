using System.Diagnostics;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public class PostgreSqlFixture : IAsyncLifetime
{
    private readonly Func<Task>? _afterStart;
    private readonly bool _control;
    private readonly bool _heavyHost;
    private bool _reserved;
    private bool _ready;
    public PostgreSqlFixture() { }
    internal PostgreSqlFixture(bool control, Func<Task>? afterStart = null, bool heavyHost = false) { _control = control; _afterStart = afterStart; _heavyHost = heavyHost; }
    private PostgreSqlContainer? _container;
    private string? _externalContainer;
    public string ConnectionString { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        using var timing = TestTiming.ClusterReady();
        var external = Environment.GetEnvironmentVariable("HABY_POSTGRESQL_EPHEMERAL_EXTERNAL") == "1";
        var supplied = Environment.GetEnvironmentVariable("HABY_POSTGRESQL_EPHEMERAL_CONNECTION");
        if (supplied is not null && !external)
            throw new InvalidOperationException("An external connection requires explicit ephemeral opt-in.");
        if (external)
        {
            if (string.IsNullOrWhiteSpace(supplied))
                throw new InvalidOperationException("The ephemeral external connection is missing.");
            _externalContainer = Environment.GetEnvironmentVariable("HABY_POSTGRESQL_EPHEMERAL_CONTAINER");
            if (string.IsNullOrWhiteSpace(_externalContainer))
                throw new InvalidOperationException("The ephemeral external container name is missing.");
            // Every test creates unique catalog databases; pooled idle sessions otherwise
            // accumulate across the suite and can exhaust the disposable server's client limit.
            ConnectionString = new NpgsqlConnectionStringBuilder(supplied) { Pooling = false }.ConnectionString;
            // The WSLc helper starts the container; Npgsql readiness is checked here.
            for (var attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    await using var connection = new NpgsqlConnection(ConnectionString);
                    await connection.OpenAsync();
                    return;
                }
                catch (NpgsqlException)
                {
                    if (attempt == 29) throw new InvalidOperationException("The ephemeral PostgreSQL container did not become ready.");
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
            return;
        }
        // A unique confidential sentinel cannot collide with ordinary metadata such as
        // "postgresql" in captured CLI output, unlike the fixture's default password.
        PostgreSqlResources.Reserve(_control, _heavyHost);
        _reserved = true;
        try
        {
            _container = new PostgreSqlBuilder("postgres:17.6-alpine")
                .WithPassword(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))
                .Build();
            await _container.StartAsync();
            ConnectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
            { Pooling = false }.ConnectionString;
            _ready = true;
            PostgreSqlResources.Ready(_control);
            if (_afterStart is not null) await _afterStart();
        }
        catch
        {
            PostgreSqlResources.StartupFailed();
            try { await DisposeAsync(); }
            catch { Console.Error.WriteLine("Owned startup cleanup failed; primary retained. See resource cleanup counts."); }
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        using var timing = TestTiming.ClusterCleanup();
        if (!_reserved) return;
        try
        {
            if (_container is not null) await _container.DisposeAsync();
            _reserved = false;
            PostgreSqlResources.Cleaned(_control, _ready, _heavyHost);
        }
        catch { PostgreSqlResources.CleanupFailed(); throw; }
    }

    public async Task RunClientUtilityAsync(params string[] command)
    {
        if (_container is not null)
        {
            var result = await _container.ExecAsync(command);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"PostgreSQL client utility {command[0]} failed (exit {result.ExitCode}). Output withheld because catalog utilities may expose protected data.");
            return;
        }

        var start = new ProcessStartInfo("wslc") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(_externalContainer!);
        foreach (var argument in command) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("WSLc did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output;
        await error;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"PostgreSQL client utility {command[0]} failed (exit {process.ExitCode}). Output withheld because catalog utilities may expose protected data.");
    }

    internal async Task<string> ReadServerLogsAsync()
    {
        if (_container is not null)
        {
            var logs = await _container.GetLogsAsync(timestampsEnabled: false);
            return logs.Stdout + logs.Stderr;
        }
        var start = new ProcessStartInfo("wslc") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("logs"); start.ArgumentList.Add(_externalContainer!);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Log reader unavailable.");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var result = await stdout + await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException("Server log capture failed; output withheld.");
        return result;
    }
}
