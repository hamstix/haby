using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

// Scoped HTTPS backend for stock Workload observation and runtime authentication tests.
internal sealed class WorkloadPlanAbsenceFixture : IAsyncDisposable
{
    internal const string ProjectedToken = "fixture-projected-worker-token";
    private const string TokenReviewPath = "/apis/authentication.k8s.io/v1/tokenreviews";
    private sealed record ExpectedTokenReview(string Audience, string Namespace, string Name, string Uid, string Token, string Pod);

    private readonly WebApplication backend;
    private readonly X509Certificate2 certificate;
    private readonly string serverCaPem;
    private readonly Func<HttpContext, Task<bool>>? namedNetwork;
    private readonly ConcurrentDictionary<string, int> namedReads = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> unexpected = new();
    private EnvironmentRecordId? fixtureEnvironment;
    private KubernetesProviderConfiguration? fixtureConfiguration;
    private ExpectedTokenReview? expectedTokenReview;
    private int tokenReviews;

    internal WorkloadPlanAbsenceFixture(Func<HttpContext, Task<bool>>? namedNetwork = null)
    {
        this.namedNetwork = namedNetwork;
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Workload planning fixture CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var authority = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(2));
        serverCaPem = authority.ExportCertificatePem();
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var signed = serverRequest.Create(authority, now.AddMinutes(-2), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var issued = signed.CopyWithPrivateKey(serverKey);
        var pfx = issued.Export(X509ContentType.Pkcs12);
        try { certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        backend = builder.Build();
        backend.Run(ObserveAsync);
    }

    internal Task StartAsync() => backend.StartAsync();

    internal void ConfigureDeclaration(JsonNode properties, EnvironmentRecordId environment, SecretRef secret)
    {
        var configuration = Configure(environment, secret);
        properties["endpoint"] = configuration.Endpoint.AbsoluteUri;
        properties["serverCaPem"] = serverCaPem;
        properties["tls"] = new JsonObject { ["mode"] = "customCa", ["revocation"] = "noCheck" };
    }

    internal void ExpectMissing(string path) => Assert.True(namedReads.TryAdd(path, 0));

    internal void ExpectTokenReview(string audience, string accountNamespace, string accountName, string accountUid,
        string token = ProjectedToken, string pod = "fixture-worker-pod") =>
        Assert.Null(Interlocked.CompareExchange(ref expectedTokenReview, new(audience, accountNamespace, accountName, accountUid, token, pod), null));

    internal void AssertTokenReviewed(int expected = 1)
    {
        Assert.Empty(unexpected);
        Assert.Equal(expected, Volatile.Read(ref tokenReviews));
    }

    internal void AssertReads(int perObject)
    {
        Assert.Empty(unexpected);
        Assert.NotEmpty(namedReads);
        Assert.All(namedReads, read => Assert.Equal(perObject, read.Value));
    }

    internal async Task<KubernetesProviderConfiguration> ConfigureAsync(ISecretStore secrets, EnvironmentRecordId environment)
    {
        var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
        await secrets.CreateAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret,
            "fixture-token"u8.ToArray(), default);
        return Configure(environment, secret);
    }

    private KubernetesProviderConfiguration Configure(EnvironmentRecordId environment, SecretRef secret)
    {
        fixtureEnvironment = environment;
        return fixtureConfiguration = new(new Uri(backend.Urls.Single()), serverCaPem,
            secret, null, null, new(KubernetesTlsMode.CustomCa, KubernetesRevocationMode.NoCheck));
    }

    // Only fixture setup uses this probe. The public Host uses its own stock transport.
    internal ValueTask<ProviderPreflightResult> CheckFixtureBindingAsync(ISecretStore secrets, EnvironmentRecordId environment,
        ProviderAliasBinding binding, KubernetesProviderConfiguration configuration, CancellationToken token) =>
        CheckFixtureConfigurationAsync(secrets, environment, configuration, token);

    internal async ValueTask<ProviderPreflightResult> CheckFixtureConfigurationAsync(ISecretStore secrets, EnvironmentRecordId environment,
        KubernetesProviderConfiguration configuration, CancellationToken token)
    {
        if (environment != fixtureEnvironment || configuration != fixtureConfiguration || configuration.BearerToken is not { } secret)
            return new(ProviderPreflightOutcome.ConfigurationUnavailable);
        using var material = await secrets.ResolveBoundedAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator),
            secret, 64, token);
        if (material is null) return new(ProviderPreflightOutcome.SecretUnavailable);
        var bytes = material.CopyBytes();
        try { return new(bytes.AsSpan().SequenceEqual("fixture-token"u8) ? ProviderPreflightOutcome.Ready : ProviderPreflightOutcome.AuthenticationFailed); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task ObserveAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        if (namedNetwork is not null && await namedNetwork(context)) return;
        if (HttpMethods.IsGet(context.Request.Method) && namedReads.ContainsKey(path))
        {
            namedReads.AddOrUpdate(path, 1, (_, count) => count + 1);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404}""");
            return;
        }
        if (path == TokenReviewPath && HttpMethods.IsPost(context.Request.Method) && await ReviewTokenAsync(context))
            return;

        unexpected.Enqueue(context.Request.Method + " " + path);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
    }

    private async Task<bool> ReviewTokenAsync(HttpContext context)
    {
        var expected = Volatile.Read(ref expectedTokenReview);
        if (expected is null || context.Request.ContentLength is not (> 0 and <= 4096) ||
            context.Request.Headers.Authorization.ToString() != "Bearer fixture-token")
            return false;

        V1TokenReview? request;
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            request = KubernetesJson.Deserialize<V1TokenReview>(await reader.ReadToEndAsync(context.RequestAborted));
        }
        catch (JsonException) { return false; }

        if (request is not { ApiVersion: "authentication.k8s.io/v1", Kind: "TokenReview", Spec: { } spec } ||
            spec.Token != expected.Token || spec.Audiences is not [var audience] || audience != expected.Audience ||
            !ReferenceEquals(Interlocked.CompareExchange(ref expectedTokenReview, null, expected), expected))
            return false;

        Interlocked.Increment(ref tokenReviews);
        var response = new V1TokenReview
        {
            ApiVersion = "authentication.k8s.io/v1",
            Kind = "TokenReview",
            Status = new V1TokenReviewStatus
            {
                Authenticated = true,
                Audiences = [expected.Audience],
                User = new V1UserInfo
                {
                    Username = $"system:serviceaccount:{expected.Namespace}:{expected.Name}",
                    Uid = expected.Uid,
                    Extra = new Dictionary<string, IList<string>>
                    {
                        ["authentication.kubernetes.io/pod-name"] = [expected.Pod],
                        ["authentication.kubernetes.io/pod-uid"] = [expected.Pod + "-uid"]
                    }
                }
            }
        };
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(KubernetesJson.Serialize(response), context.RequestAborted);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        try { await backend.DisposeAsync(); }
        finally { certificate.Dispose(); }
    }
}
