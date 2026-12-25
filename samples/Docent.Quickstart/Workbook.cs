using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace Docent.Quickstart;

/// <summary>Writes a plain Excel workbook, and reads one by its XML: to compare with what docent says is in its cells.</summary>
internal static class Workbook
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main", Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
        Package = "http://schemas.openxmlformats.org/package/2006/relationships", Types = "http://schemas.openxmlformats.org/package/2006/content-types";

    /// <summary>Writes sheets of rows. What parses as a number is stored as one; an empty value leaves its cell out.</summary>
    public static byte[] Write(params (string Name, IEnumerable<string[]> Rows)[] sheets)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("[Content_Types].xml", new XElement(Types + "Types",
                new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                Part("/xl/workbook.xml", "sheet.main"), sheets.Select((_, i) => Part($"/xl/worksheets/sheet{i + 1}.xml", "worksheet"))));
            Add("_rels/.rels", new XElement(Package + "Relationships", Link(1, "officeDocument", "xl/workbook.xml")));
            Add("xl/workbook.xml", new XElement(Main + "workbook", new XElement(Main + "sheets",
                sheets.Select((s, i) => new XElement(Main + "sheet", new XAttribute("name", s.Name), new XAttribute("sheetId", i + 1), new XAttribute(Office + "id", $"rId{i + 1}"))))));
            Add("xl/_rels/workbook.xml.rels", new XElement(Package + "Relationships", sheets.Select((_, i) => Link(i + 1, "worksheet", $"worksheets/sheet{i + 1}.xml"))));
            for (var i = 0; i < sheets.Length; i++)
                Add($"xl/worksheets/sheet{i + 1}.xml", new XElement(Main + "worksheet", new XElement(Main + "sheetData", sheets[i].Rows.Select((row, r) =>
                    new XElement(Main + "row", new XAttribute("r", r + 1), row.Select((value, c) => (value, At: Column(c + 1) + (r + 1))).Where(c => c.value.Length > 0).Select(c => Cell(c.At, c.value)))))));

            void Add(string name, XElement content)
            {
                using var entry = zip.CreateEntry(name).Open();
                content.Save(entry, SaveOptions.DisableFormatting);
            }
        }

        return file.ToArray();

        static XElement Part(string name, string kind) => new(Types + "Override", new XAttribute("PartName", name), new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.spreadsheetml.{kind}+xml"));

        static XElement Link(int id, string kind, string target) => new(Package + "Relationship", new XAttribute("Id", $"rId{id}"), new XAttribute("Type", $"{Office.NamespaceName}/{kind}"), new XAttribute("Target", target));

        static XElement Cell(string at, string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? new XElement(Main + "c", new XAttribute("r", at), new XElement(Main + "v", value))
            : new XElement(Main + "c", new XAttribute("r", at), new XAttribute("t", "inlineStr"), new XElement(Main + "is", new XElement(Main + "t", value)));
    }

    /// <summary>What the cells of a workbook from <see cref="Write"/> hold, by the number of the sheet, the row and the column.</summary>
    public static Dictionary<(int Sheet, int Row, int Column), string> Read(byte[] workbook)
    {
        var cells = new Dictionary<(int, int, int), string>();
        using var zip = new ZipArchive(new MemoryStream(workbook));
        for (var i = 1; zip.GetEntry($"xl/worksheets/sheet{i}.xml") is { } entry; i++)
        {
            using var part = entry.Open();
            foreach (var cell in XElement.Load(part).Descendants(Main + "c"))
            {
                var (column, row) = Place((string)cell.Attribute("r")!);
                cells[(i, row, column)] = cell.Value;
            }
        }

        return cells;
    }

    /// <summary><c>B6:D8</c> as its first and last column and row. A single cell is its own end.</summary>
    public static (int FirstColumn, int FirstRow, int LastColumn, int LastRow) Range(string cells)
    {
        var ends = cells.Split(':');
        var ((firstColumn, firstRow), (lastColumn, lastRow)) = (Place(ends[0]), Place(ends[^1]));
        return (firstColumn, firstRow, lastColumn, lastRow);
    }

    private static (int Column, int Row) Place(string cell)
    {
        var letters = cell.TakeWhile(char.IsAsciiLetter).ToArray();
        return (letters.Aggregate(0, (n, c) => n * 26 + c - 'A' + 1), int.Parse(cell.AsSpan(letters.Length), CultureInfo.InvariantCulture));
    }

    private static string Column(int number) => number == 0 ? "" : Column((number - 1) / 26) + (char)('A' + (number - 1) % 26);
}
