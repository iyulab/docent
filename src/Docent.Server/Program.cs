using Docent;
using Docent.Embedding.Local;
using Docent.PageReading.Local;
using Docent.Reranking.Local;
using Docent.Server;

try
{
    switch (args)
    {
        // What the image is built with, and what looks after a container. The image has no shell and no curl to do it.
        case ["prepare-runtime"]:
            await LocalModel.PrepareRuntimeAsync();
            return 0;
        case ["prepare-model", var repository, var folder]:
            await LocalModel.PrepareAsync(repository, folder);
            return 0;
        case [ReadingApart.Command, var name]:
            await ReadingApart.AnswerAsync(name);
            return 0;
        case [ReadingApart.DrawCommand, var name, var page]:
            await ReadingApart.AnswerAsync(name, int.Parse(page, System.Globalization.CultureInfo.InvariantCulture));
            return 0;
        case ["prepare-page-model", var language, var folder]:
            await LocalPageModel.PrepareAsync(language, folder);
            return 0;
        case ["prepare-rerank-model", var folder]:
            await LocalRerankModel.PrepareAsync(folder);
            return 0;
        case ["health"]:
            return await HealthCheck.RunAsync();
    }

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
