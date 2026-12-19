using Docent;
using Docent.Embedding.Local;
using Docent.Quickstart;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var options = Options.Parse(args);
var app = new Scenarios(options);
var files = new FileScenarios(options);
try
{
    switch (options.Command)
    {
        case "put-find": await app.PutFind(); break;
        case "revise": await app.Revise(); break;
        case "filter-reject": await app.FilterReject(); break;
        case "isolate-delete": await app.IsolateDelete(); break;
        case "engine-fault": await app.EngineFault(); break;
        case "two-processes": await app.TwoProcesses(); break;
        case "writer": await app.Writer(); break;
        case "reader": await app.Reader(); break;
        case "rewriter": await app.Rewriter(); break;
        case "misconfigured": await app.Misconfigured(); break;
        case "openai": await app.OpenAi(); break;
        case "files-find": await files.Find(); break;
        case "files-reread": await files.Reread(); break;
        case "files-sync": await files.Sync(); break;
        case "files-unreadable": await files.Unreadable(); break;
        case "files-attributes": await files.Attributes(); break;
        case "files-interrupt": await files.Interrupt(); break;
        case "files-long": await files.Long(); break;
        case "files-engine-fault": await files.EngineFault(); break;
        case "files-loader": await files.Loader(); break;
        case "files-reader": await files.Reader(); break;
        case "describe": await app.Describe(); break;
        case "all":
            await app.PutFind();
            await app.Revise();
            await app.FilterReject();
            await app.IsolateDelete();
            await app.EngineFault();
            await app.TwoProcesses();
            await app.Misconfigured();
            await app.OpenAi();
            await files.Find();
            await files.Reread();
            await files.Sync();
            await files.Unreadable();
            await files.Attributes();
            await files.Interrupt();
            await files.Long();
            await files.EngineFault();
            break;
        case "prepare-model":
            Console.WriteLine($"Downloading {Options.ModelRepository} to {options.ModelFolder} (about 500 MB)…");
            await LocalModel.PrepareAsync(Options.ModelRepository, options.ModelFolder);
            Console.WriteLine("Ready. The other commands now use it.");
            break;
        case "embedding-server":
            await using (var server = MockEmbeddingServer.Start(options.Port, options.Refuse))
            {
                Console.WriteLine($"An OpenAI-compatible embedding server with deterministic vectors listens at {server.Endpoint}.");
                Console.WriteLine($"Connect with: Embedding=openai; Embedding Endpoint={server.Endpoint}; Model={MockEmbeddingServer.Model}; Dimensions={MockEmbeddingServer.Dimensions}; Embedding Key=anything");
                await Task.Delay(Timeout.Infinite);
            }

            break;
        default:
            Console.WriteLine(Options.Help);
            return options.Command == "help" ? 0 : 2;
    }
}
catch (DocentException e)
{
    Console.WriteLine(Output.Headline(e));
    return 1;
}

return Output.Summary();
