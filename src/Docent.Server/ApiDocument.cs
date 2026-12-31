using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Docent.Remote;

namespace Docent.Server;

/// <summary>
/// The description of the HTTP interface in OpenAPI's form. What an address does is written here; what goes in and out
/// is taken from the types the server reads and writes, so the two cannot differ.
/// </summary>
internal static class ApiDocument
{
    public const string Address = "/openapi.json";

    private const string Collection = "/v1/collections/{collection}";
    private static readonly string[] Wait = ["wait: Seconds to wait for the end before answering, 60 at most."], None = [];

    /// <summary>One address. A body that is no JSON is a <see cref="byte"/> array.</summary>
    /// <param name="Who">The key it takes: read, write, operator or none.</param>
    /// <param name="Query">The parameters after the question mark, each with what it means.</param>
    private sealed record Operation(string Method, string Path, string Who, string Summary, Type? Takes, Type? Gives, int Status, params string[] Query)
    {
        /// <summary>What a 200 gives instead, when a parameter or the body asks for it.</summary>
        public Type? Or { get; init; }
    }

    private static readonly Operation[] Operations =
    [
        new("get", "/v1", "read", "What the key opens, and what the instance behind it is.", null, typeof(InstanceBody), 200),
        new("get", "/v1/sync", "read", "How far the index follows what is stored in the namespace, and how many files are on their way.", null, typeof(NamespaceApi.SyncBody), 200),
        new("post", "/v1/sync", "write", "Indexes at once what is stored and not indexed yet. The server also does this by itself.", null, typeof(ReconcileResult), 200),
        new("get", "/v1/collections", "read", "The collections of the namespace.", null, typeof(CollectionsBody), 200),
        new("put", Collection, "write", "Creates the collection, or answers with the one that is there. Its attributes are declared here, once: other ones than it has are refused.", typeof(DeclareBody), typeof(CollectionBody), 201),
        new("get", Collection, "read", "One collection, with how many documents it has and how many of them are found.", null, typeof(CollectionBody), 200),
        new("delete", Collection, "write", "Deletes the collection with everything in it.", null, null, 204, "confirm!: The name of the collection once more."),
        new("get", Collection + "/sync", "read", "How far the index follows what is stored in the collection.", null, typeof(SyncStatus), 200),

        new("get", Collection + "/documents", "read", "The documents, with where each one is on its way to being found.", null, typeof(DocumentsBody), 200),
        new("put", Collection + "/documents/{name}", "write",
            "Uploads a file: the body itself or, with attributes, a form with the parts 'file' and 'attributes' (JSON). Answers 202 as soon as the file is safe; it is read and indexed afterwards. The name may hold '/', as it is or escaped.",
            typeof(byte[]), typeof(UploadBody), 202, Wait),
        new("get", Collection + "/documents/{name}", "read", "One document. With 'include=text', its text and all its passages as well.", null, typeof(DocumentBody), 200, "include: 'text' for the text and the passages.") { Or = typeof(StoredDocumentBody) },
        new("delete", Collection + "/documents/{name}", "write", "Deletes the document, also when its file is still on its way.", null, null, 204),
        new("get", Collection + "/uploads/{id}", "read", "How far an uploaded file is. 202 while it is on its way.", null, typeof(UploadBody), 200, Wait),
        new("post", Collection + "/documents/search", "read", "Finds passages by meaning and by words. The explanation names what could not be searched.", typeof(SearchBody), typeof(PassageHitsBody), 200),
        new("get", Collection + "/passages/{id}", "read", "Reads a passage again by the id a search gave, with those around it.", null, typeof(WindowBody), 200, "before: How many passages before it.", "after: How many passages after it."),
        new("get", Collection + "/tables/{name}", "read", "The tables of an Excel workbook and their columns, by the document's name.", null, typeof(TablesBody), 200),
        new("post", Collection + "/tables/{name}", "read", "Asks these tables with one SELECT, as SQLite takes it. The answer says which columns and rows of the sheet it was made from. It holds at most 100 rows.", typeof(TableQueryBody), typeof(TableAnswerBody), 200),

        new("post", Collection + "/records", "write", "Stores records: texts of your own, each with an id. All of them or none.", typeof(RecordsBody), typeof(PutResultsBody), 200),
        new("post", Collection + "/records/search", "read", "Finds records by meaning and by words.", typeof(SearchBody), typeof(RecordHitsBody), 200),
        new("get", Collection + "/records/{id}", "read", "One record.", null, typeof(StoredRecordBody), 200),
        new("delete", Collection + "/records/{id}", "write", "Deletes the record.", null, null, 204),

        new("post", Collection + "/folder/sync", "write",
            "Brings the collection in step with a folder below the one the server has for the namespace. Runs on after a 202. With 'preview' it only says what it would do.", typeof(FolderSyncBody), typeof(FolderBody), 202, Wait) { Or = typeof(FolderPreviewBody) },
        new("get", Collection + "/folder", "read", "The folder the collection follows, and how its last synchronization went.", null, typeof(FolderBody), 200, Wait),

        new("post", "/v1/keys", "operator", "Issues a key for a namespace. The answer is the only one that holds the key.", typeof(OperatorApi.IssueBody), typeof(OperatorApi.KeyBody), 201),
        new("get", "/v1/keys", "operator", "The keys, without what they are.", null, typeof(OperatorApi.KeysBody), 200, "namespace: Only the keys of this one."),
        new("delete", "/v1/keys/{id}", "operator", "Revokes a key. It is refused from the next request on.", null, null, 204),
        new("get", "/v1/namespaces", "operator", "The namespaces, and how much is in each.", null, typeof(OperatorApi.NamespacesBody), 200),
        new("delete", "/v1/namespaces", "operator", "Deletes a namespace with everything in it, and its keys. Answers with what is left, which is nothing.", null, typeof(OperatorApi.NamespaceBody), 200, "namespace!: The namespace.", "confirm!: Its name once more."),
        new("get", "/v1/status", "operator", "How the server is doing: the files waiting, what lags, and why a model does not answer.", null, typeof(OperatorApi.StatusBody), 200),

        new("get", "/health", "none", "Whether the server can work. 503 while its store or its model does not answer, or nothing can be written ('cannot_write'), as with a full disk.", null, typeof(Health.HealthBody), 200),
        new("get", "/health/live", "none", "Whether the server runs at all.", null, typeof(Health.HealthBody), 200),
        new("get", Address, "none", "This description.", null, null, 200),
    ];

    public static void Map(IEndpointRouteBuilder app)
    {
        var document = Build().ToJsonString(Wire.Json);
        app.MapGet(Address, () => Results.Text(document, "application/json"));
    }

    private static JsonObject Build()
    {
        var schemas = new JsonObject();
        var paths = new JsonObject();
        foreach (var operation in Operations)
        {
            var body = new JsonObject { ["summary"] = operation.Summary };
            if (operation.Who == "none") body["security"] = new JsonArray();
            else body["description"] = $"Takes {(operation.Who == "operator" ? "the operator key" : $"a key that may {operation.Who}")}.";
            var parameters = new JsonArray();
            foreach (var name in operation.Path.Split('/').Where(p => p.StartsWith('{')).Select(p => p.Trim('{', '}'))) parameters.Add(Parameter("path", name, true, null));
            foreach (var parameter in operation.Query)
            {
                var (name, meaning) = parameter.Split(": ", 2) is [var n, var m] ? (n, m) : (parameter, "");
                parameters.Add(Parameter("query", name.TrimEnd('!'), name.EndsWith('!'), meaning));
            }

            if (parameters.Count > 0) body["parameters"] = parameters;
            if (operation.Takes is { } takes) body["requestBody"] = new JsonObject { ["required"] = takes != typeof(DeclareBody), ["content"] = Content(takes) };
            var answers = new JsonObject();
            var good = new JsonObject { ["description"] = "Done." };
            if (operation.Gives is { } gives) good["content"] = Content(gives);
            answers[$"{operation.Status}"] = good;
            if (operation.Status is 201 or 202) answers["200"] = good.DeepClone();
            if (operation.Or is { } other)
                answers["200"]!["content"]!["application/json"]!["schema"] = new JsonObject { ["oneOf"] = new JsonArray(Reference(operation.Gives!), Reference(other)) };
            if (operation.Who != "none") answers["default"] = new JsonObject { ["description"] = "Refused. 'rule' is stable and says why.", ["content"] = Content(typeof(ErrorBody)) };
            body["responses"] = answers;
            if (paths[operation.Path] is not JsonObject path) paths[operation.Path] = path = [];
            path[operation.Method] = body;
        }

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject { ["title"] = "docent", ["version"] = DocentServer.Version, ["description"] = "Files and records in, passages with their place in the source out. Agents connect to /mcp instead.", ["license"] = new JsonObject { ["name"] = "AGPL-3.0-only", ["identifier"] = "AGPL-3.0-only" } },
            ["externalDocs"] = new JsonObject { ["description"] = "The source code of docent", ["url"] = "https://github.com/iyulab/docent" },
            ["security"] = new JsonArray(new JsonObject { ["key"] = new JsonArray() }),
            ["paths"] = paths,
            ["components"] = new JsonObject { ["securitySchemes"] = new JsonObject { ["key"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" } }, ["schemas"] = schemas },
        };

        JsonObject Content(Type type)
        {
            if (type == typeof(byte[])) return new JsonObject { ["application/octet-stream"] = new JsonObject() };
            return new JsonObject { ["application/json"] = new JsonObject { ["schema"] = Reference(type) } };
        }

        JsonObject Reference(Type type)
        {
            var name = type.Name.EndsWith("Body", StringComparison.Ordinal) ? type.Name[..^4] : type.Name;

            // A repeated type is written as a pointer from the top of its own schema, which is not the top here.
            schemas[name] ??= JsonNode.Parse(Wire.Json.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true })
                .ToJsonString(Wire.Json).Replace("\"$ref\":\"#", $"\"$ref\":\"#/components/schemas/{name}", StringComparison.Ordinal));
            return new JsonObject { ["$ref"] = $"#/components/schemas/{name}" };
        }

        static JsonObject Parameter(string place, string name, bool isNeeded, string? meaning)
        {
            var parameter = new JsonObject { ["name"] = name, ["in"] = place, ["required"] = isNeeded, ["schema"] = new JsonObject { ["type"] = name is "wait" or "before" or "after" ? "integer" : "string" } };
            if (meaning is not null) parameter["description"] = meaning;
            return parameter;
        }
    }
}
