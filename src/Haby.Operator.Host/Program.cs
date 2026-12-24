using Haby.Operator.Host;
using System.Reflection;

if (args is ["--version"])
{
    Console.WriteLine(typeof(OperatorHostApplication).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
    return 0;
}

if (args.FirstOrDefault() == "operator-token-issue")
    return await LocalOperatorIssuance.RunAsync(args[1..], Console.Out, Console.Error);

await using var app = await OperatorHostApplication.BuildMigratedAsync(args);
app.Run();
return 0;
