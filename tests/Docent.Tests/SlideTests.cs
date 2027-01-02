using System.IO.Compression;
using System.Text.RegularExpressions;
using Docent.Core;
using Docent.Quickstart;
using Docent.Readers;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteSlideTests : SlideTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresSlideTests(PostgresServer server) : SlideTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class RemoteSqliteSlideTests : SlideTests
{
    private protected override Store Store { get; } = new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresSlideTests(PostgresServer server) : SlideTests
{
    private protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));
}

/// <summary>A passage of a presentation says its slide, whether it is a speaker's note, and whether a model read it.</summary>
public abstract class SlideTests : IAsyncDisposable
{
    private readonly TemporaryFolder _folder = new();

    private protected abstract Store Store { get; }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Slides_notes_and_pictures_are_told_apart()
    {
        File.Copy(SlideReaderTests.Sample, _folder.At("a.pptx"));
        await using (var docent = await Store.OpenAsync())
        {
            var c = await docent.Collections.EnsureAsync("c");
            var info = (await c.Documents.SyncFolderAsync(_folder.Path)).Changes[0].Document;
            Assert.Equal((true, 6, 5), (info.Pages!.AreSlides, info.Pages.Count, Assert.Single(info.Pages.Unread)));
            Assert.StartsWith("slide 5 could not be read, or not wholly; slide 4 is hidden and was left out; ", info.Detail);

            var notes = await c.Documents.SearchAsync("정비 1팀이 맡는다고 다시 말한다", top: 1);
            Assert.Equal((3, null, PassagePart.SpeakerNotes), (notes.Passages[0].Slide, notes.Passages[0].Page, notes.Passages[0].Part));
            Assert.StartsWith("slide 3, speaker notes, 작업 순서 (chars ", notes.Passages[0].Place);
            Assert.Contains("a.pptx slide 5 (partial)", notes.Explanation.ToString());
            Assert.Equal(notes.Passages[0].Place, (await c.Documents.ReadAsync(notes.Passages[0].Location)).Passage.Place);
        }

        await using var models = MockModelServer.Start();
        models.Sight = _ => Task.FromResult("경보가 울리면 붉은 단추를 누른다.");
        await using (var docent = await Store.OpenAsync($"{Store.Deterministic};Page Reading=openai;Page Reading Endpoint={models.Endpoint};Page Reading Model={MockModelServer.VisionModel}"))
        {
            var c = await docent.Collections.GetAsync("c");
            var synced = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal((1, 1, "slide 4 is hidden and was left out"), (models.Pictures, synced.PagesReadFromPictures, synced.Changes[0].Document.Detail));
            Assert.Contains("1 of 6 slides read from pictures by mock-vision", synced.Changes[0].Document.ToString());
            var found = (await c.Documents.SearchAsync("붉은 단추를 누른다", top: 1)).Passages[0];
            Assert.Equal((5, null, "slide 5 · read from a picture by mock-vision"), (found.Slide, found.Page, found.Place));
        }
    }
}

/// <summary>What is taken out of a presentation.</summary>
public sealed class SlideReaderTests
{
    internal static string Sample { get; } = Path.Combine(SampleDocuments.Root, "slides", "curing-training.pptx");

    [Theory]
    [InlineData("pptx")]
    [InlineData("ppt")]
    public void The_old_and_the_new_format_say_the_same(string ending)
    {
        var read = FileReaders.For("a." + ending).Read(File.ReadAllBytes(Path.ChangeExtension(Sample, ending)));

        Assert.Equal([1, 1, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 6, 6, 6], read.Blocks.Select(b => b.Page!.Value));
        Assert.Equal(["V-13 은 정비 1팀이 맡는다고 다시 말한다."], read.Blocks.Where(b => b.IsNotes).Select(b => read.Text[b.Start..b.End]));
        Assert.Equal(["경화 공정 교육", "경화 조건", "작업 순서", "마무리"], read.Blocks.Where(b => b.Heading == 1).Select(b => read.Text[b.Start..b.End]));
        Assert.Contains("C-305 | 172 ℃ | 18분", read.Text);
        Assert.DoesNotContain("강사료", read.Text);
        Assert.DoesNotContain("자동 생성", read.Text);
        Assert.Equal((DocumentReason.Partial, "slide 5 could not be read, or not wholly; slide 4 is hidden and was left out"), (read.Reason, read.Detail));

        // The old format cannot be drawn, so no model is asked and none is promised.
        Assert.Equal(ending == "pptx" ? [5] : [], read.Needs!.Wanted());
    }

    [Fact]
    public void A_passage_keeps_to_its_slide_and_to_what_it_is()
    {
        var read = FileReaders.For("a.pptx").Read(File.ReadAllBytes(Sample));
        var passages = new Splitter(1000, null).Split(read);

        Assert.Equal([(1, false), (2, false), (3, false), (3, true), (6, false)], passages.Select(p => (p.Page!.Value, p.Origin!.IsNotes)));
        Assert.All(passages, p => Assert.True(p.Origin!.IsSlide));
        Assert.Equal(["작업 순서"], passages[3].Headings);
    }

    [Fact]
    public void Comments_are_not_quoted_and_said()
    {
        var read = FileReaders.For("a.pptx").Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "documents", "commented.pptx")));

        Assert.Equal((DocumentReason.Partial, "1 comment was left out"), (read.Reason, read.Detail));
        Assert.Equal("장의 본문", read.Text.Trim());
    }

    [Fact]
    public void The_title_of_one_slide_does_not_stand_over_the_next()
    {
        var builder = new ExtractionBuilder();
        builder.Add("첫 장", 1, 1);
        builder.Add("제목이 없는 장", 0, 2);
        var read = new PageNeeds(2, [], [], [], [], [], AreSlides: true).Told(builder);

        Assert.Equal(["첫 장", ""], new Splitter(1000, null).Split(read).Select(p => string.Join('>', p.Headings)));
    }

    [Fact]
    public void A_shape_that_is_hidden_on_its_slide_is_not_quoted_and_said()
    {
        var read = FileReaders.For("a.pptx").Read(Changed("ppt/slides/slide1.xml", slide => Regex.Replace(slide, "(<p:cNvPr )(?=id=\"2\")", "$1hidden=\"1\" ")));

        Assert.DoesNotContain("경화 공정 교육", read.Text);
        Assert.Contains("it holds 6 characters of hidden text, which are left out", read.Detail);
    }

    [Fact]
    public void A_slide_whose_picture_is_its_background_is_no_empty_slide()
    {
        var file = Changed("ppt/slides/slide5.xml", slide =>
        {
            var picture = Regex.Match(slide, "r:embed=\"([^\"]+)\"").Groups[1].Value;
            return Regex.Replace(slide, "<p:pic>.*</p:pic>", "", RegexOptions.Singleline)
                .Replace("<p:spTree>", $"<p:bg><p:bgPr><a:blipFill><a:blip r:embed=\"{picture}\"/><a:stretch><a:fillRect/></a:stretch></a:blipFill><a:effectLst/></p:bgPr></p:bg><p:spTree>", StringComparison.Ordinal);
        });

        var read = FileReaders.For("a.pptx").Read(file);

        Assert.Equal([5], read.Needs!.Missing);
        Assert.StartsWith("slide 5 could not be read, or not wholly", read.Detail);
    }

    [Fact]
    public void The_words_of_a_diagram_are_read_where_it_stands()
    {
        const string Diagram = "http://schemas.openxmlformats.org/drawingml/2006/diagram", Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        string Point(int id, string words) => $"<dgm:pt modelId=\"{id}\"><dgm:prSet/><dgm:spPr/><dgm:t><a:bodyPr/><a:p><a:r><a:rPr/><a:t>{words}</a:t></a:r></a:p></dgm:t></dgm:pt>";
        var file = Changed("ppt/slides/slide1.xml", slide => slide.Replace("</p:spTree>",
            $"<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id=\"90\" name=\"d\"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr><p:xfrm><a:off x=\"0\" y=\"5000000\"/><a:ext cx=\"5000000\" cy=\"1000000\"/></p:xfrm><a:graphic><a:graphicData uri=\"{Diagram}\"><dgm:relIds xmlns:dgm=\"{Diagram}\" xmlns:r=\"{Office}\" r:dm=\"rId90\"/></a:graphicData></a:graphic></p:graphicFrame></p:spTree>", StringComparison.Ordinal),
            ("ppt/slides/_rels/slide1.xml.rels", rels => rels.Replace("</Relationships>", $"<Relationship Id=\"rId90\" Type=\"{Office}/diagramData\" Target=\"../diagrams/data1.xml\"/></Relationships>", StringComparison.Ordinal)),
            ("ppt/diagrams/data1.xml", _ => $"<dgm:dataModel xmlns:dgm=\"{Diagram}\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><dgm:ptLst><dgm:pt modelId=\"1\" type=\"doc\"/>{Point(2, "경보를 울린다")}{Point(3, "계단으로 나간다")}</dgm:ptLst><dgm:cxnLst><dgm:cxn modelId=\"8\" srcId=\"1\" destId=\"2\" srcOrd=\"0\" destOrd=\"0\"/><dgm:cxn modelId=\"9\" srcId=\"1\" destId=\"3\" srcOrd=\"1\" destOrd=\"0\"/></dgm:cxnLst></dgm:dataModel>"));

        var read = FileReaders.For("a.pptx").Read(file);

        Assert.Equal(["경보를 울린다", "계단으로 나간다"], read.Blocks.Where(b => b.Page == 1).Select(b => read.Text[b.Start..b.End].Trim('•', '-', ' ')).TakeLast(2));
    }

    [Fact]
    public async Task A_slide_is_drawn_without_the_words_that_are_known()
    {
        using var pictures = new SlidePictures(File.ReadAllBytes(Sample));

        var words = await pictures.DrawAsync(1, TestContext.Current.CancellationToken);
        Assert.True(words.IsWhole && Picture.IsPlain(words.Png!));
        var picture = await pictures.DrawAsync(5, TestContext.Current.CancellationToken);
        Assert.True(picture.IsWhole && !Picture.IsPlain(picture.Png!));
        Assert.Null((await pictures.DrawAsync(99, TestContext.Current.CancellationToken)).Png);
    }

    private static byte[] Changed(string part, Func<string, string> change, params (string Part, Func<string, string> Change)[] more)
    {
        using var file = new MemoryStream();
        file.Write(File.ReadAllBytes(Sample));
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var (name, edit) in more.Prepend((part, change)))
            {
                var old = "";
                if (zip.GetEntry(name) is { } entry)
                {
                    using (var reader = new StreamReader(entry.Open())) old = reader.ReadToEnd();
                    entry.Delete();
                }

                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(edit(old));
            }
        }

        return file.ToArray();
    }
}
