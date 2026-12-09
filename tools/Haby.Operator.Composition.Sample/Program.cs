using Haby.Application;
using Haby.Domain;
using Haby.TestDiagnostics;
using System.Security.Claims;
using Grpc.Core;
using Grpc.Core.Interceptors;
using System.Diagnostics;
using Haby.Operator.Composition.Sample.Wire;
using Haby.Operator.Host;
using Haby.PostgreSql;
using Haby.Operator.Composition.Sample;

if (args.FirstOrDefault() == "operator-token-issue")
    return await LocalOperatorIssuance.RunAsync(args[1..], Console.Out, Console.Error);

await using var app = await OperatorHostApplication.BuildComposedMigratedAsync(args, (services, configuration) =>
{
    ReferenceAdapter.Register(services);
    ImportAdapter.Register(services);
    if (configuration.GetValue<bool>("Sample:EnableFixtureManagement"))
    {
        services.AddSingleton<IResourceManagementCapability>(new FixtureManagementCapability("sample.fixture-management/v1"));
        services.AddSingleton<IResourceManagementCapability>(new FixtureManagementCapability("sample.fixture-alternative/v1"));
    }
    if (configuration.GetValue<bool>("Sample:InterruptStagedImport"))
        services.AddSingleton<IPostgreSqlImportFaultHooks, StagedImportInterruptions>();
    if (CompositionExceptionDiagnostics.FromEnvironment() is { } diagnostics)
    {
        services.AddLogging(logging => logging.AddProvider(diagnostics).AddFilter<CompositionExceptionDiagnostics>((category, level) => true));
        if (Environment.GetEnvironmentVariable("HABY_TEST_PREVIOUS_CHECKPOINT") == "1")
        {
            services.AddSingleton(diagnostics);
            services.AddGrpc(options => options.Interceptors.Add<CheckpointProbeInterceptor>());
        }
    }
    services.AddSingleton(provider => new SampleValue(
        configuration["Sample:Value"] ?? throw new InvalidOperationException("Sample:Value is required."),
        provider.GetRequiredService<TimeProvider>()));
});
app.MapGrpcService<ProbeService>();
// This verification executable exposes only process lifecycle coordination, never a network fault API.
Console.WriteLine("composition-built");
if (await Console.In.ReadLineAsync() != "start") return 2;
await app.StartAsync();
Console.WriteLine("composition-started");
if (await Console.In.ReadLineAsync() != "stop") return 2;
await app.StopAsync();
Console.WriteLine("composition-stopped");
return 0;

internal sealed record SampleValue(string Value, TimeProvider Clock);
internal sealed class ProbeService(SampleValue value) : CompositionProbe.CompositionProbeBase
{
    public override Task<ReadReply> Read(ReadRequest request, ServerCallContext context) => Task.FromResult(new ReadReply
    {
        Value = value.Value,
        Actor = context.GetHttpContext().User.FindFirstValue(ClaimTypes.NameIdentifier) ??
            throw new InvalidOperationException("Authenticated operator actor is required."),
        UtcYear = value.Clock.GetUtcNow().Year
    });
}

internal sealed class CheckpointProbeInterceptor(CompositionExceptionDiagnostics diagnostics) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (context.Method is not "/haby.operator.v1alpha1.ManifestOperator/GetGeneration" ||
            context.RequestHeaders.Where(h => h.Key is "haby-fixture-checkpoint" or "haby-fixture-checkpoint-witness").Take(2).ToArray() is not [var header] ||
            !CompositionExceptionDiagnostics.IsCheckpointNonce(header.Value))
            return await continuation(request, context);

        var started = Stopwatch.GetTimestamp();
        var witness = header.Key == "haby-fixture-checkpoint-witness";
        if (witness && !diagnostics.EnterCheckpointWitness(header.Value))
            return await continuation(request, context);
        using var probe = new Activity("Haby.Fixture.CheckpointProbe").Start();
        try { return await continuation(request, context); }
        finally
        {
            if (witness) diagnostics.FinishCheckpointWitness(header.Value, probe.Events, Stopwatch.GetElapsedTime(started));
            else diagnostics.RecordCheckpoint(header.Value, probe.Events);
        }
    }
}

internal sealed class StagedImportInterruptions : IPostgreSqlImportFaultHooks
{
    private int markerBarrier;

    public async ValueTask AfterMarkerAsync(int confirmedMarkers, CancellationToken token)
    {
        if (confirmedMarkers != 1 || Interlocked.Exchange(ref markerBarrier, 1) != 0)
            return;
        Console.WriteLine("staged-import-dispatched");
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    public async ValueTask AfterAcceptanceAsync(CancellationToken token)
    {
        Console.WriteLine("staged-import-accepted");
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}

// The sample is a verification executable. This capability has no external effect handler.
internal sealed class FixtureManagementCapability(string contract) : IResourceManagementCapability
{
    public DurableActionAdmissionKey ImportAdapter => PostgreSqlImportContracts.Database.Admission;
    public OperationContractId Capability => OperationContractId.Create(contract);

    public bool Supports(ManifestLocalId resource, NormalizedResource declaration, DurableActionInputReferences provider,
        PreparedProviderConfiguration configuration) => resource.Value == "db" && configuration.ProviderKindId == "postgresql/v1";
}
