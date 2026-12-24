// Writes down what a published program carries: every package in it with its license, and the texts that go with them.
// dotnet run docker/licenses.cs <published>.deps.json <output folder>
#:property TargetFramework=net11.0
using System.Text.Json;
using System.Xml.Linq;

if (args is not [var deps, var output]) throw new ArgumentException("Give a .deps.json file and an output folder.");
var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
var texts = Path.Combine(output, "texts");
Directory.CreateDirectory(texts);
var list = new List<string> { "# What is in this image besides docent", "", "The base image brings .NET and the parts of Ubuntu it needs; their notices are where they put them.", "", "| Package | License | Copyright |", "|---|---|---|" };
using var read = JsonDocument.Parse(File.ReadAllText(deps));
foreach (var library in read.RootElement.GetProperty("libraries").EnumerateObject().Where(l => l.Value.GetProperty("type").GetString() == "package").OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
{
    var (name, version) = library.Name.Split('/') is [var n, var v] ? (n, v) : throw new InvalidDataException(library.Name);
    var folder = Path.Combine(packages, name.ToLowerInvariant(), version);
    var about = XDocument.Load(Directory.GetFiles(folder, "*.nuspec").Single()).Descendants().ToLookup(e => e.Name.LocalName, e => e);
    var license = about["license"].FirstOrDefault();
    var isNamed = license?.Attribute("type")?.Value == "expression";
    var own = Directory.GetFiles(folder).Where(f => new[] { "license", "notice", "third" }.Any(w => Path.GetFileName(f).Contains(w, StringComparison.OrdinalIgnoreCase))).ToArray();
    if (isNamed && !File.Exists(Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? "docker", "licenses", license!.Value + ".txt")))
        throw new InvalidDataException($"{library.Name} is under {license.Value}, whose text is not in docker/licenses. Add it once the license fits.");
    if (!isNamed && own.Length == 0) throw new InvalidDataException($"{library.Name} does not say what license it is under.");
    foreach (var file in own) File.Copy(file, Path.Combine(texts, $"{name}.{Path.GetFileName(file)}"), overwrite: true);
    list.Add($"| {name} {version} | {(isNamed ? license!.Value : "its own, in texts/")} | {about["copyright"].FirstOrDefault()?.Value.ReplaceLineEndings(" ") ?? about["authors"].FirstOrDefault()?.Value} |");
}

File.WriteAllLines(Path.Combine(output, "THIRD-PARTY.md"), list);
Console.WriteLine($"{list.Count - 6} packages");
