using System.Diagnostics;
using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Haby.Application;
using Haby.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class TlsRevocationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_CRL_proves_online_result_and_offline_never_fetches_or_falls_back(bool revoked)
    {
        await using var crl = await LocalCrlEndpoint.Start();
        using var ca = TlsPolicyTests.Authority();
        using var leaf = TlsPolicyTests.Leaf(ca, distributionPoint: crl.Address.AbsoluteUri);
        crl.Content = BuildCrl(ca, leaf, revoked, DateTimeOffset.UtcNow);
        await crl.RequireReadyAsync();
        await using var endpoint = await LocalTlsEndpoint.Start(leaf);
        var secrets = new Secrets();
        KubernetesChainFailure? onlineChain = null;
        var recorded = 0;
        var handler = new KubernetesPreflightHandler(new(), (environment, access, token) =>
            KubernetesClientFactory.CreateAccess(environment, access, secrets, token, chain =>
            {
                if (Interlocked.Increment(ref recorded) == 1) onlineChain = chain;
            }));
        var configuration = new KubernetesProviderConfiguration(endpoint.Address, ca.ExportCertificatePem(),
            new(SecretId.New(), SecretVersionId.New()), null, null, new(KubernetesTlsMode.CustomCa, KubernetesRevocationMode.Online));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var elapsed = Stopwatch.StartNew();
        var online = await handler.CheckTypedAsync(new(EnvironmentRecordId.New(), ProviderInstanceId.New(), ProviderConfigurationRevisionNumber.Create(1)), configuration, timeout.Token);
        Snapshot(DiagnosticPhase.Online, online);
        if (!online.IsReady && Volatile.Read(ref recorded) == 1 && onlineChain is { } chain)
            output.WriteLine($"TLS_CHAIN_FAILURE BuildMilliseconds={chain.BuildMilliseconds}; Elements={chain.Elements}; " +
                $"Chain={chain.Chain}; Leaf={chain.Leaf}; FirstIssuer={chain.FirstIssuer}");
        if (revoked)
        {
            Assert.False(online.IsReady);
            Assert.Equal(ProviderConnectionDiagnostic.TlsCertificateRevoked, online.ConnectionDiagnostic);
            Assert.Equal(0, endpoint.Requests);
        }
        else Assert.True(online.IsReady);
        Assert.True(crl.Requests > 0);
        var requests = crl.Requests;
        Volatile.Write(ref crl.Available, false);
        elapsed.Restart();
        var offline = await handler.CheckTypedAsync(new(EnvironmentRecordId.New(), ProviderInstanceId.New(), ProviderConfigurationRevisionNumber.Create(1)), configuration with
        { Tls = new(KubernetesTlsMode.CustomCa, KubernetesRevocationMode.Offline) }, timeout.Token);
        Snapshot(DiagnosticPhase.Offline, offline);
        Assert.Equal(requests, crl.Requests);
        if (revoked)
        {
            Assert.False(offline.IsReady);
            Assert.Contains(offline.ConnectionDiagnostic, new ProviderConnectionDiagnostic?[]
            { ProviderConnectionDiagnostic.TlsCertificateRevoked, ProviderConnectionDiagnostic.TlsRevocationUnavailable });
        }
        else if (OperatingSystem.IsWindows()) Assert.True(offline.IsReady);
        else if (!offline.IsReady) Assert.Equal(ProviderConnectionDiagnostic.TlsRevocationUnavailable, offline.ConnectionDiagnostic);
        // Linux/OpenSSL need not retain the Windows URL cache across separate chain instances.
        // In either case a missing cached answer is not converted to a successful NoCheck result.
        elapsed.Restart();
        var uncheckedResult = await handler.CheckTypedAsync(new(EnvironmentRecordId.New(), ProviderInstanceId.New(), ProviderConfigurationRevisionNumber.Create(1)), configuration with
        { Tls = new(KubernetesTlsMode.CustomCa, KubernetesRevocationMode.NoCheck) }, timeout.Token);
        Snapshot(DiagnosticPhase.NoCheck, uncheckedResult);
        Assert.True(uncheckedResult.IsReady); Assert.Equal(requests, crl.Requests);

        if (revoked)
        {
            // Use a fresh distribution URL and leaf so a cached revoked answer cannot satisfy this refusal.
            using var unavailableCa = TlsPolicyTests.Authority();
            using var unavailableLeaf = TlsPolicyTests.Leaf(unavailableCa, distributionPoint: crl.NewDistributionPoint().AbsoluteUri);
            await using var unavailableEndpoint = await LocalTlsEndpoint.Start(unavailableLeaf);
            var unavailable = await handler.CheckTypedAsync(
                new(EnvironmentRecordId.New(), ProviderInstanceId.New(), ProviderConfigurationRevisionNumber.Create(1)),
                configuration with { Endpoint = unavailableEndpoint.Address, ServerCaPem = unavailableCa.ExportCertificatePem() }, timeout.Token);
            Assert.False(unavailable.IsReady);
            Assert.Equal(ProviderConnectionDiagnostic.TlsRevocationUnavailable, unavailable.ConnectionDiagnostic);
            Assert.Equal(0, unavailableEndpoint.Requests);
            Assert.True(crl.Requests > requests);
            Assert.Equal(503, crl.ResponseStatus);
        }

        void Snapshot(DiagnosticPhase phase, ProviderPreflightResult result) => output.WriteLine(
            $"TLS_REVOCATION Phase={phase}; ElapsedMilliseconds={elapsed.ElapsedMilliseconds}; Outcome={result.Outcome}; Diagnostic={result.ConnectionDiagnostic}; CallerCancelled={timeout.IsCancellationRequested}; " +
            $"CrlStarted={Volatile.Read(ref crl.Requests)}; CrlCompleted={Volatile.Read(ref crl.Completed)}; CrlHttpStatus={Volatile.Read(ref crl.ResponseStatus)}; CrlContentLength={Volatile.Read(ref crl.ResponseLength)}; " +
            $"CrlAvailable={Volatile.Read(ref crl.Available)}; TlsApplicationRequests={Volatile.Read(ref endpoint.Requests)}");
    }

    [Fact]
    public void Revoked_fixture_DER_records_revocation_within_leaf_validity_before_CRL_issuance()
    {
        using var ca = TlsPolicyTests.Authority();
        using var leaf = TlsPolicyTests.Leaf(ca);
        var notBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime());
        var now = notBefore.AddMinutes(1);
        var tbs = new AsnReader(BuildCrl(ca, leaf, revoked: true, now), AsnEncodingRules.DER).ReadSequence().ReadSequence();
        _ = tbs.ReadInteger(); // version
        _ = tbs.ReadEncodedValue(); // signature algorithm
        _ = tbs.ReadEncodedValue(); // issuer
        var issue = ReadTime(tbs);
        var next = ReadTime(tbs);
        var entry = tbs.ReadSequence().ReadSequence();
        Assert.Equal(leaf.SerialNumberBytes.ToArray(), entry.ReadIntegerBytes().ToArray());
        var revocation = ReadTime(entry);

        Assert.InRange(revocation, notBefore, issue);
        Assert.True(issue < now && now < next);
        Assert.True(revocation < new DateTimeOffset(leaf.NotAfter.ToUniversalTime()));

        static DateTimeOffset ReadTime(AsnReader value) => value.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime)
            ? value.ReadUtcTime() : value.ReadGeneralizedTime();
    }

    private static byte[] BuildCrl(X509Certificate2 ca, X509Certificate2 leaf, bool revoked, DateTimeOffset now)
    {
        var builder = new CertificateRevocationListBuilder();
        var thisUpdate = now.AddMinutes(-1);
        if (revoked) builder.AddEntry(leaf, thisUpdate);
        return builder.Build(ca, 1, now.AddMinutes(10), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, thisUpdate);
    }

    private enum DiagnosticPhase { Online, Offline, NoCheck }

    private sealed class Secrets : ISecretStore
    {
        public ValueTask<SecretMaterial?> ResolveBoundedAsync(SecretDefinition definition, SecretRef reference, int maximumBytes, CancellationToken token) =>
            ValueTask.FromResult<SecretMaterial?>(new(Encoding.ASCII.GetBytes("test-only")));
        public ValueTask<SecretMaterial?> ResolveAsync(SecretDefinition definition, SecretRef reference, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<EnvironmentRecordId> CreateEnvironmentAsync(EnvironmentId id, CancellationToken token) => throw new NotSupportedException();
        public ValueTask CreateAsync(SecretDefinition definition, SecretRef reference, byte[] material, CancellationToken token) => throw new NotSupportedException();
        public ValueTask AddVersionAsync(EnvironmentRecordId environment, SecretRef reference, byte[] material, CancellationToken token) => throw new NotSupportedException();
    }
}

internal sealed class LocalCrlEndpoint(WebApplication application) : IAsyncDisposable
{
    internal Uri Address { get; private set; } = null!;
    internal byte[] Content = [];
    internal int Requests;
    internal int Completed;
    internal int ResponseStatus;
    internal int ResponseLength;
    internal bool Available = true;
    internal Uri NewDistributionPoint() => new(Address, Guid.NewGuid().ToString("N") + ".crl");

    internal async Task RequireReadyAsync()
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // Fetch via a separate URL so readiness cannot prime the revocation client's URL cache.
        var payload = await client.GetByteArrayAsync(new Uri(Address, "fixture-readiness"), timeout.Token);
        Assert.Equal(Content, payload);
        Assert.Equal(0, Requests);
    }

    internal static async Task<LocalCrlEndpoint> Start()
    {
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build(); var endpoint = new LocalCrlEndpoint(app);
        app.Run(async context =>
        {
            var readiness = context.Request.Path == "/fixture-readiness";
            var available = Volatile.Read(ref endpoint.Available);
            var body = available ? endpoint.Content : [];
            context.Response.StatusCode = available ? 200 : 503;
            context.Response.ContentType = "application/pkix-crl";
            context.Response.ContentLength = body.Length;
            if (!readiness)
            {
                Interlocked.Increment(ref endpoint.Requests);
                Interlocked.Exchange(ref endpoint.ResponseStatus, context.Response.StatusCode);
                Interlocked.Exchange(ref endpoint.ResponseLength, body.Length);
                context.Response.OnCompleted(() => { Interlocked.Increment(ref endpoint.Completed); return Task.CompletedTask; });
            }
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
            await context.Response.CompleteAsync();
        });
        try
        {
            await app.StartAsync();
            endpoint.Address = new Uri(new Uri(app.Urls.Single()), Guid.NewGuid().ToString("N") + ".crl");
            return endpoint;
        }
        catch { await app.DisposeAsync(); throw; }
    }
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await application.StopAsync(timeout.Token); }
        finally { await application.DisposeAsync(); }
    }
}
