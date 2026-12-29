using Docent;
using Docent.Embedding.Local;
using Docent.PageReading.Local;
using Docent.Quickstart;
using Docent.Reranking.Local;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var options = Options.Parse(args);
var app = new Scenarios(options);
var files = new FileScenarios(options);
var pictures = new PictureScenarios(options);
var sheets = new SheetScenarios(options);
var slides = new SlideScenarios(options);
var rerank = new RerankScenarios(options);
var server = new ServerScenarios(options);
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
        case "pictures": await pictures.Read(); break;
        case "pictures-later": await pictures.Later(); break;
        case "pictures-fail": await pictures.Fail(); break;
        case "pictures-remote": await pictures.Remote(); break;
        case "sheets": await sheets.Find(); break;
        case "sheets-large": await sheets.Large(); break;
        case "slides": await slides.Find(); break;
        case "rerank": await rerank.Inside(); break;
        case "server-rerank-local": await rerank.InServer(); break;
        case "server-same": await server.Same(); break;
        case "server-upload": await server.Upload(); break;
        case "server-keys": await server.Keys(); break;
        case "server-restart": await server.Restart(); break;
        case "server-share": await server.Share(); break;
        case "server-mcp": await server.Mcp(); break;
        case "server-offline": await server.Offline(); break;
        case "server-rerank": await server.Rerank(); break;
        case "server-quiet": await server.Quiet(); break;
        case "server-swap": await server.Swap(); break;
        case "server-folder": await server.Folder(); break;
        case "server-reading": await server.Reading(); break;
        case "server-all":
            await server.Same();
            await server.Upload();
            await server.Keys();
            await server.Restart();
            await server.Share();
            await server.Mcp();
            await server.Offline();
            await server.Rerank();
            await server.Quiet();
            await server.Swap();
            await server.Folder();
            await server.Reading();
            break;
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
            await pictures.Read();
            await pictures.Later();
            await pictures.Fail();
            await pictures.Remote();
            await sheets.Find();
            await sheets.Large();
            await slides.Find();
            break;
        case "prepare-model":
            Console.WriteLine($"Downloading {Options.ModelRepository} to {options.ModelFolder} (about 500 MB)…");
            await LocalModel.PrepareAsync(Options.ModelRepository, options.ModelFolder);
            Console.WriteLine($"Downloading a model that reads pages of Korean to {options.PageModelFolder} (about 20 MB)…");
            await LocalPageModel.PrepareAsync("ko", options.PageModelFolder);
            Console.WriteLine("Ready. The other commands now use it.");
            break;
        case "prepare-rerank-model":
            Console.WriteLine($"Downloading a model that orders results to {options.RerankModelFolder} (about 600 MB)…");
            await LocalRerankModel.PrepareAsync(options.RerankModelFolder);
            Console.WriteLine("Ready. 'rerank' and 'server-rerank-local' use it.");
            break;
        case "embedding-server":
            await using (var model = MockModelServer.Start(options.Port, options.Refuse))
            {
                Console.WriteLine($"An OpenAI-compatible embedding server with deterministic vectors listens at {model.Endpoint}.");
                Console.WriteLine($"Connect with: Embedding=openai; Embedding Endpoint={model.Endpoint}; Model={MockModelServer.Model}; Dimensions={MockModelServer.Dimensions}; Embedding Key=anything");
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
