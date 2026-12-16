using Haby.Cli;
using Haby.Developer;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    stop.Cancel();
};
return await new DeveloperCommand(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    Environment.CurrentDirectory, Console.Out, Console.Error, new SecretTerminal()).RunAsync(args, stop.Token);
