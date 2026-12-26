using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Haby.Configuration.Client;
using Haby.Configuration.Contracts;

try
{
    if (args is not ["v1" or "v2"]) throw new InvalidOperationException();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var id = await StartAsync(args[0], deadline.Token);

    // Only accept the Kubernetes TCP readiness probe after the transaction commits.
    using var ready = new TcpListener(IPAddress.Any, 8080);
    ready.Start();
    Console.WriteLine($"orders {args[0]} database=orders dedicated-login=verified demo={id:D}");
    while (true)
    {
        using var probe = await ready.AcceptTcpClientAsync();
    }
}
catch
{
    // Never log delivery errors, connection strings or driver diagnostics.
    Console.Error.WriteLine("Orders unavailable.");
    return 1;
}

static async Task<Guid> StartAsync(string version, CancellationToken token)
{
    var bootstrap = RuntimeBootstrapCodec.Decode(Environment.GetEnvironmentVariable(RuntimeBootstrap.Variable)!);
    using var channel = RuntimeBootstrapChannel.Create(bootstrap.Delivery);
    var client = new RuntimeStartupClient(new ConfigurationDelivery.ConfigurationDeliveryClient(channel));
    using var documents = await client.FetchAsync(bootstrap.BindingId, bootstrap.Documents.Values.ToArray(),
        bootstrap.ProjectedTokenPath, RuntimeBootstrapChannel.Options(bootstrap.Delivery.Client), token);
    var named = RuntimeBootstrapChannel.Map(bootstrap, documents);
    if (named.Count != 1 || !named.TryGetValue("settings", out var settings)) throw new InvalidOperationException();
    using var json = JsonDocument.Parse(settings.Json);
    var connection = json.RootElement.GetProperty("Connection").GetString() ?? throw new InvalidOperationException();
    return await OrderStore.CheckAsync(connection, version, token);
}
