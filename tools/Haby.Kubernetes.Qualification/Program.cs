using System.Security.Cryptography.X509Certificates;
using Haby.Kubernetes.Qualification;
using Haby.PostgreSql.IntegrationTests;
using k8s;

if (args is ["--postgresql-progress-controls"] or ["--postgresql-progress-verify"])
{
    try
    {
        if (args[0] == "--postgresql-progress-controls") await PostgreSqlProgressControls.Run();
        else PostgreSqlProgressControls.Verify();
        return 0;
    }
    catch (Exception) { Console.Error.WriteLine("Progress control refused; content withheld."); return 1; }
}

if (args is ["--configured-corrective-wait-controls"])
{
    try { ConfiguredCorrectiveWaitControls.Run(); return 0; }
    catch (Exception) { Console.Error.WriteLine("Corrective wait controls failed; content withheld."); return 1; }
}

if (args is ["--configured-reporting-controls"])
{
    ConfiguredReportingControls.Run();
    return 0;
}

if (args is ["--configured-operator-controls"])
{
    ReplacementAcceptance.VerifyShape();
    await ConfiguredReleaseControls.Run();
    await ConfiguredOperatorClientControls.Run();
    await DirectMigrationContinuationControls.Run();
    await DirectMigrationObservationControls.Run();
    await MigrationPodSnapshotControls.Run();
    return 0;
}

if (args is ["--configured-setup-controls"])
{
    await ConfiguredSetupControls.Run();
    return 0;
}

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] is not ("--probe-stock-tls" or "--deployment-kernel" or "--durable-actions" or "--configured-deployment" or "--configured-history" or "--configured-document" or "--configured-update-diagnostic" or "--staged-acquisition" or "--mixed-adoption-direct" or "--staged-replacement" or "--update-settings")))
{
    Console.Error.WriteLine("Usage: qualification <explicit-https-endpoint> <private-credential-directory>");
    return 2;
}
try
{
    var endpoint = new Uri(args[0]);
    if (endpoint.Scheme != "https") return 2;
    var directory = Path.GetFullPath(args[1]);
    if (args.Length == 3 && args[2] == "--update-settings")
    {
        using var lifetime = new ConfiguredLifecycle();
        await ReplacementAcceptance.RequireNodeAsync(args[0], directory, lifetime.Functional.Token);
        using var bootstrap = ClientFactory.Create(endpoint, directory);
        await ConfiguredDeploymentCases.Run(bootstrap, endpoint, directory, lifetime, settingsOnly: true);
        lifetime.Complete();
        Console.WriteLine("Q422 namespace and owned catalog cleanup verified");
        return 0;
    }
    if (args.Length == 3 && args[2] == "--staged-replacement")
    {
        using var lifetime = new ConfiguredLifecycle();
        await ReplacementAcceptance.RequireNodeAsync(args[0], directory, lifetime.Functional.Token);
        using var bootstrap = ClientFactory.Create(endpoint, directory);
        await ConfiguredDeploymentCases.Run(bootstrap, endpoint, directory, lifetime, replacementOnly: true);
        lifetime.Complete();
        Console.WriteLine("Q459 owned catalog cleanup verified");
        return 0;
    }
    if (args.Length == 3 && args[2] is "--staged-acquisition" or "--mixed-adoption-direct")
    {
        // The composition fixture launches the published managed entry point through dotnet.
        Environment.SetEnvironmentVariable("HABY_COMPOSITION_SAMPLE_PATH",
            Path.Combine(directory, "composition-sample", "Haby.Operator.Composition.Sample.dll"));
        var adoption = args[2] == "--mixed-adoption-direct";
        var profile = adoption ? ConfiguredLifecycle.Profile.Standard : ConfiguredLifecycle.Profile.PureStaged;
        using var lifetime = new ConfiguredLifecycle(report: line => Console.WriteLine(line.Replace("Q243 configured budget ", "Q243 staged budget ", StringComparison.Ordinal)),
            profile: profile);
        if (profile == ConfiguredLifecycle.Profile.PureStaged)
            Console.WriteLine(FormattableString.Invariant($"Q320 staged profile {PostgreSqlPairImportTests.StagedSubmitMilliseconds} {ConfiguredLifecycle.PureStagedFunctionalSeconds} {ConfiguredLifecycle.PureStagedCooperativeSeconds} {ConfiguredLifecycle.PureStagedHarnessSeconds}"));
        using var bootstrap = ClientFactory.Create(endpoint, directory);
        await StagedAcquisitionCases.Run(bootstrap, endpoint, directory, lifetime, adoption);
        lifetime.Complete();
        return 0;
    }
    if (args.Length == 3 && args[2] is "--configured-deployment" or "--configured-history" or "--configured-document" or "--configured-update-diagnostic")
    {
        Console.WriteLine("Q243 configured entry start");
        using var canceled = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; canceled.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            using var lifetime = new ConfiguredLifecycle(canceled.Token, profile: ConfiguredLifecycle.ForConfiguredMode(args[2]));
            using var bootstrap = ClientFactory.Create(endpoint, directory);
            await ConfiguredDeploymentCases.Run(bootstrap, endpoint, directory, lifetime,
                focusedUpdate: args[2] == "--configured-update-diagnostic", historyOnly: args[2] == "--configured-history",
                documentOnly: args[2] == "--configured-document");
            lifetime.Complete();
        }
        finally { Console.CancelKeyPress -= cancel; }
        return 0;
    }
    if (args.Length == 3 && args[2] == "--durable-actions")
    {
        var diagnostics = new QualificationDiagnosticJournal(directory);
        Exception? primary = null;
        try
        {
            diagnostics.Mark(QualificationMilestone.DurableEntry);
            using var bootstrap = ClientFactory.Create(endpoint, directory);
            using var actionDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            await DurableActionCases.Run(bootstrap, endpoint, directory, diagnostics, actionDeadline.Token);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            diagnostics.Dispose();
            if (diagnostics.Failed)
            {
                Console.Error.WriteLine("Diagnostic journal: writer-failure");
                if (primary is null) throw new IOException("Qualification diagnostic journal failed.");
            }
        }
        return 0;
    }
    if (args.Length == 3 && args[2] == "--deployment-kernel")
    {
        Console.WriteLine("Q243 kernel entry start");
        using var bootstrap = ClientFactory.Create(endpoint, directory);
        using var kernelDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        await DeploymentKernelCases.Run(bootstrap, endpoint, directory, kernelDeadline.Token);
        return 0;
    }
    if (args.Length == 3)
    {
        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(Path.Combine(directory, "ca.crt"));
        Kubernetes Stock(string serverName) => new(new KubernetesClientConfiguration
        {
            Host = endpoint.AbsoluteUri,
            SslCaCerts = roots,
            TlsServerName = serverName,
            ClientCertificateFilePath = Path.Combine(directory, "admin.crt"),
            ClientKeyFilePath = Path.Combine(directory, "admin.key"),
            HttpClientTimeout = TimeSpan.FromSeconds(10),
        });
        using var stockDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var trusted = Stock(endpoint.Host);
        var trustedVersion = await trusted.Version.GetCodeAsync(stockDeadline.Token);
        if (string.IsNullOrWhiteSpace(trustedVersion?.GitVersion)) return 1;
        using var wrongName = Stock("wrong.haby-qualification.invalid");
        try
        {
            await wrongName.Version.GetCodeAsync(stockDeadline.Token);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError &&
            error.InnerException is System.Security.Authentication.AuthenticationException)
        {
            stockDeadline.Token.ThrowIfCancellationRequested();
            Console.Error.WriteLine("EXPECTED stock SslCaCerts rejected mismatched server name after trusted request.");
            return 1;
        }
        Console.Error.WriteLine("FAIL stock TLS mismatched server name was accepted.");
        return 1;
    }
    using var client = ClientFactory.Create(endpoint, directory);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    var version = await client.Version.GetCodeAsync(deadline.Token);
    Console.WriteLine($"mTLS version: {version.GitVersion}; framework: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
    using var mismatch = ClientFactory.Create(endpoint, directory, tlsName: "wrong.haby-qualification.invalid");
    try
    {
        await mismatch.Version.GetCodeAsync(deadline.Token);
        Console.Error.WriteLine("FAIL TLS mismatched server name was accepted");
        return 1;
    }
    catch (HttpRequestException)
    {
        Console.WriteLine("PASS TLS mismatched server name rejected");
    }
    using var untrusted = ClientFactory.Create(endpoint, directory, untrusted: true);
    try
    {
        await untrusted.Version.GetCodeAsync(deadline.Token);
        Console.Error.WriteLine("FAIL untrusted CA accepted");
        return 1;
    }
    catch (HttpRequestException) { Console.WriteLine("PASS untrusted CA rejected"); }
    try
    {
        using var wrongKey = ClientFactory.Create(endpoint, directory, wrongKey: true);
        await wrongKey.Version.GetCodeAsync(deadline.Token);
        Console.Error.WriteLine("FAIL mismatched client key accepted");
        return 1;
    }
    catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or ArgumentException or HttpRequestException)
    {
        Console.WriteLine("PASS mismatched client key rejected");
    }
    await Cases.Run(client, endpoint, directory, deadline.Token);
    return 0;
}
catch (Exception exception)
{
    // Never emit exception messages, response bodies, headers or credential material.
    Console.Error.WriteLine($"Qualification failed: {exception.GetType().Name}");
    if (exception is k8s.Autorest.HttpOperationException http) Console.Error.WriteLine($"HTTP {(int)http.Response.StatusCode}");
    return 1;
}
