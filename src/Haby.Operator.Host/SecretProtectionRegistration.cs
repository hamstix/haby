using Haby.Application;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Haby.Operator.Host;

internal static class SecretProtectionRegistration
{
    internal static void AddInstallationSecretProtection(this IServiceCollection services, IConfiguration config)
    {
        var mode = config["Haby:SecretProtection:Mode"] ?? "Plaintext";
        var keyFile = config["Haby:SecretProtection:MasterKeyFile"];
        var composed = services.Count(x => x.ServiceType == typeof(ISecretProtector));
        if (mode == "Plaintext" && keyFile is null && composed == 0)
        {
            services.AddSingleton(_ => new PostgreSqlSecretProtection(null));
            return;
        }
        if (mode != "MasterKey" || composed > 1 || composed == 1 && keyFile is not null)
            throw new InvalidOperationException("Invalid installation secret protection configuration.");
        if (composed == 0)
        {
            if (string.IsNullOrWhiteSpace(keyFile)) throw new InvalidOperationException("MasterKey protection requires a mounted key file.");
            services.AddSingleton<ISecretProtector>(_ => new MasterKeySecretProtector(keyFile));
        }
        services.AddSingleton(p => new PostgreSqlSecretProtection(p.GetRequiredService<ISecretProtector>()));
    }
}

/// <summary>Validate the catalog before any listener or background writer starts.</summary>
internal sealed class SecretProtectionStartup(IDbContextFactory<ManifestCatalogDbContext> contexts) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var catalog = await contexts.CreateDbContextAsync(cancellationToken);
        await catalog.SecretProtection.BindAsync(catalog, initialize: false, fresh: false, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
