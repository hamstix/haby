using System.Text.Json;
using Grpc.Net.Client;
using Haby.Configuration.Client;
using Haby.Configuration.Contracts;
using Haby.RuntimeStartup.Consumer;

var stage = "args";
try
{
    stage = "args";
    if (args.Length == 0)
    {
        using var lifetime = new CancellationTokenSource();
        ConsoleCancelEventHandler canceled = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += canceled;
        try
        {
            await using var healthEndpoint = await ConsumerHealthEndpoint.StartAfterAsync(async () =>
            {
                var bootstrap = RuntimeBootstrapCodec.Decode(Environment.GetEnvironmentVariable(RuntimeBootstrap.Variable)!);
                stage = "channel";
                using var configuredChannel = RuntimeBootstrapChannel.Create(bootstrap.Delivery);
                stage = "fetch";
                using var documents = await new RuntimeStartupClient(new ConfigurationDelivery.ConfigurationDeliveryClient(configuredChannel))
                    .FetchAsync(bootstrap.BindingId, bootstrap.Documents.Values.ToArray(), bootstrap.ProjectedTokenPath, RuntimeBootstrapChannel.Options(bootstrap.Delivery.Client), lifetime.Token);
                var named = RuntimeBootstrapChannel.Map(bootstrap, documents);
                if (!named.TryGetValue("settings", out var settings) ||
                    !ConsumerStartupProfile.Accepts(named.Count, named.ContainsKey("other"), settings.Json))
                    throw new InvalidOperationException();
                stage = "primary";
            }, 8080, lifetime.Token);
            Console.WriteLine("primary-started");
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
        }
        finally { Console.CancelKeyPress -= canceled; }
        return 0;
    }
    if (args.Length is not (5 or 6)) throw new InvalidOperationException();
    stage = "endpoint-policy";
    var endpoint = new Uri(args[0]);
    var loopbackTest = args.Length == 6 && args[5] == "--allow-loopback-http" && endpoint.IsLoopback && endpoint.Scheme == "http";
    if (endpoint.Scheme != "https" && !loopbackTest) throw new InvalidOperationException();
    // Caller owns endpoint/system TLS trust and channel. No ambient credentials or retry/hedging policy.
    stage = "channel";
    using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { MaxReceiveMessageSize = 8 * 1024 * 1024 });
    stage = "client";
    var startup = new RuntimeStartupClient(new ConfigurationDelivery.ConfigurationDeliveryClient(channel));
    stage = "fetch";
    using var complete = await startup.FetchAsync(args[1], [args[3], args[4]], args[2]);
    // Application-specific initialization/binding starts here, only after the entire mandatory set is present.
    stage = "primary";
    if (complete.Documents.Count != 2) throw new InvalidOperationException();
    Console.WriteLine("primary-started");
    return 0;
}
catch (RuntimeStartupException failure)
{
    Console.Error.WriteLine(failure.Failure switch
    {
        RuntimeStartupFailure.InvalidBootstrap => "runtime-startup-refused:invalid-bootstrap",
        RuntimeStartupFailure.CredentialUnavailable => "runtime-startup-refused:credential-unavailable",
        RuntimeStartupFailure.InvalidCredential => "runtime-startup-refused:invalid-credential",
        RuntimeStartupFailure.InvalidResponse => "runtime-startup-refused:invalid-response",
        RuntimeStartupFailure.OutputLimit => "runtime-startup-refused:output-limit",
        RuntimeStartupFailure.IdentityRefused => "runtime-startup-refused:identity-refused",
        RuntimeStartupFailure.AccessDenied => "runtime-startup-refused:access-denied",
        RuntimeStartupFailure.ConfigurationUnavailable => "runtime-startup-refused:configuration-unavailable",
        RuntimeStartupFailure.TransportFailure => "runtime-startup-refused:transport-failure",
        RuntimeStartupFailure.CallerCancelled => "runtime-startup-refused:caller-cancelled",
        RuntimeStartupFailure.StartupDeadlineExceeded => "runtime-startup-refused:startup-deadline-exceeded",
        _ => "runtime-startup-refused:unknown"
    });
    return 1;
}
catch
{
    Console.Error.WriteLine(stage switch
    {
        "args" => "runtime-startup-refused:unknown;stage=args",
        "endpoint-policy" => "runtime-startup-refused:unknown;stage=endpoint-policy",
        "channel" => "runtime-startup-refused:unknown;stage=channel",
        "client" => "runtime-startup-refused:unknown;stage=client",
        "fetch" => "runtime-startup-refused:unknown;stage=fetch",
        "primary" => "runtime-startup-refused:unknown;stage=primary",
        _ => "runtime-startup-refused:unknown"
    });
    return 1;
}


internal static class ConsumerStartupProfile
{
    internal static bool Accepts(int documentCount, bool hasOther, ReadOnlyMemory<byte> settings)
    {
        if (documentCount == 2 && hasOther) return true;
        if (documentCount != 1 || hasOther) return false;

        // Only the PreviousSource fixture explicitly opts in through its delivered settings.
        using var document = JsonDocument.Parse(settings);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
        var markers = document.RootElement.EnumerateObject().Where(property => property.NameEquals("HabyExampleStartupProfile"u8));
        using var matching = markers.GetEnumerator();
        return matching.MoveNext() && matching.Current.Value.ValueKind == JsonValueKind.String &&
            matching.Current.Value.ValueEquals("previous-source-settings"u8) && !matching.MoveNext();
    }
}
