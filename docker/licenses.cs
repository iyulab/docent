// Writes down what the image carries besides docent: every package in the program with its license and the texts that
// go with it, and what the base image is made of.
// dotnet run docker/licenses.cs <published>.deps.json <output folder> <name of the base image> <its dpkg status and doc> <runtimes>
#:property TargetFramework=net11.0
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

if (args is not [var deps, var output, var image, var system, var runtimes]) throw new ArgumentException("Give a .deps.json file, an output folder, the name of the base image, the folder of its notices and the folder of the runtimes.");
var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
var texts = Path.Combine(output, "texts");
Directory.CreateDirectory(texts);
var list = new List<string> { "# What is in this image besides docent", "", "The base image brings .NET and the parts of Ubuntu it needs: see BASE-IMAGE.md.", "", "| Package | License | Copyright |", "|---|---|---|" };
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

var count = list.Count - 6;

// The publisher of the format asks for this sentence, in these words, of every program that was made with its description.
if (list.Any(l => l.StartsWith("| Unhwp ", StringComparison.Ordinal))) list.AddRange(["", "Unhwp reads Hangul files: 본 제품은 한글과컴퓨터의 한글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다."]);
File.WriteAllLines(Path.Combine(output, "THIRD-PARTY.md"), list);

// The runtime is downloaded apart from its package, and the notices in texts/ are the package's: they have to be of one version.
var noticed = read.RootElement.GetProperty("libraries").EnumerateObject().Select(l => l.Name.Split('/')).Single(l => l[0] == "Microsoft.ML.OnnxRuntime")[1];
var carried = Directory.GetDirectories(Path.Combine(runtimes, "onnxruntime"), "*", SearchOption.AllDirectories).Where(d => Directory.GetParent(d)!.Parent!.Name == "onnxruntime").Select(Path.GetFileName).ToArray();
if (carried is not [var one] || one != noticed) throw new InvalidDataException($"The image carries the ONNX Runtime {string.Join(", ", carried)}, and the notices of {noticed}.");

var lines = new List<string>
{
    "# The base image", "", $"This image is built on {image}, unmodified.", "",
    ".NET is under the MIT license: /usr/share/dotnet/LICENSE.txt and /usr/share/dotnet/ThirdPartyNotices.txt.",
    "The Ubuntu packages keep their notices in /usr/share/doc/<package>/copyright. Where the last column says so, the notice names the GNU GPL or LGPL, for all of the package or for a part of it. The links lead to the exact source packages.", "",
    "| Package | Version | Source | GPL or LGPL |", "|---|---|---|---|",
};
foreach (var entry in File.ReadAllText(Path.Combine(system, "status")).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Fields).OrderBy(e => e["Package"], StringComparer.Ordinal))
{
    var notice = File.ReadAllText(Path.Combine(system, "doc", entry["Package"], "copyright"));
    var from = Regex.Match(entry.GetValueOrDefault("Source", entry["Package"]), @"^(\S+)(?: \((.+)\))?$");
    var version = from.Groups[2].Success ? from.Groups[2].Value : entry["Version"];
    lines.Add($"| {entry["Package"]} | {entry["Version"]} | https://launchpad.net/ubuntu/+source/{from.Groups[1].Value}/{version} | {(Regex.IsMatch(notice, @"GPL|General\s+Public\s+License") ? "yes" : "")} |");
}

if (!lines.Any(l => l.EndsWith("| yes |", StringComparison.Ordinal))) throw new InvalidDataException("No package of the base image names the GPL. The notices were not read as they are written.");
lines.AddRange(["", "The texts of these licenses are in named/base-image/."]);
File.WriteAllLines(Path.Combine(output, "BASE-IMAGE.md"), lines);
Console.WriteLine($"{count} packages of the program, {lines.Count(l => l.Contains("launchpad.net", StringComparison.Ordinal))} of the base image");

static Dictionary<string, string> Fields(string entry) => entry.Split('\n').Where(l => l.Length > 0 && !char.IsWhiteSpace(l[0]) && l.Contains(": ")).Select(l => l.Split(": ", 2)).ToDictionary(l => l[0], l => l[1].Trim());
