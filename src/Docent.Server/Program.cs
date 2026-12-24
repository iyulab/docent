using Docent;
using Docent.Server;

try
{
    await using var server = await DocentServer.StartAsync(ServerSettings.From(new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build()));
    Console.WriteLine($"docent {DocentServer.Version} listens at {server.Address}");
    await server.WaitAsync();
    return 0;
}
catch (DocentException e)
{
    Console.Error.WriteLine($"docent did not start ({e.Rule}): {e.Message}");
    return 1;
}
