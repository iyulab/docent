using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>PowerPoint presentations.</summary>
internal sealed class SlideScenarios(Options options)
{
    private const string Name = "curing-training.pptx";

    public async Task Find()
    {
        Title("slides — a table, boxes, speaker notes, a hidden slide and one that is only a picture");
        using var folder = SampleFolder.Empty();
        File.Copy(Path.Combine(SampleFolder.Source, "slides", Name), folder.At(Name));

        Say("Sync without a model that reads pictures:");
        await using (var docent = await DocentClient.OpenAsync(options.Place.Connection))
        {
            var training = await Fresh(docent, "training");
            var info = (await SyncAsync(training, folder)).Changes[0].Document;
            Check("the slide that is only a picture is named as not read, and the hidden one as left out",
                info is { Reason: "partial", Pages: { AreSlides: true, Unread: [5] } } && info.Detail!.Contains("slide 5 could not be read", StringComparison.Ordinal) && info.Detail.Contains("slide 4 is hidden and was left out", StringComparison.Ordinal));

            await AskAsync(training, "C-305 는 몇 도에서 경화하나요?", 2, "C-305 | 172 ℃ | 18분", PassagePart.Body);
            await AskAsync(training, "열쇠는 어디에 돌려주나요?", 6, "열쇠는 관리실에", PassagePart.Body);
            await AskAsync(training, "V-13 은 어느 팀이 맡는다고 말하나요?", 3, "정비 1팀", PassagePart.SpeakerNotes);

            var document = (await training.Documents.GetAsync(Name))!;
            Check("every passage says its slide, and none runs over to another", document.Passages.All(p => p is { Slide: > 0, Page: null }) && document.Passages.Count(p => p.Slide == 3) == 2);
            Check("neither the hidden slide nor the guessed description of the picture is kept", !document.Text.Contains("강사료", StringComparison.Ordinal) && !document.Text.Contains("자동 생성", StringComparison.Ordinal));
        }

        if (!File.Exists(Path.Combine(options.PageModelFolder, "rec.onnx")))
        {
            Check($"there is a model that reads pages at {options.PageModelFolder}; 'prepare-model' downloads it once", false);
            return;
        }

        Say("Name a model that reads pictures, and sync again:");
        var model = Path.GetFileName(options.PageModelFolder);
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync($"Page Reading=local;Page Reading Model=\"{options.PageModelFolder}\"")))
        {
            var training = await docent.Collections.GetAsync("training");
            var synced = await SyncAsync(training, folder);
            Check("one slide was read from its picture, and nothing is missing but the hidden one", synced.PagesReadFromPictures == 1 && synced.Changes[0].Document is { Pages.Unread.Count: 0, Detail: "slide 4 is hidden and was left out" });
            var found = await AskAsync(training, "경보가 울리면 무엇을 누르나요?", 5, "단추", PassagePart.Body);
            Check($"it says that {model} read it from a picture", found.ReadBy == model && found.ToString().Contains($"slide 5 · read from a picture by {model}", StringComparison.Ordinal));
        }
    }

    private static async Task<Passage> AskAsync(DocentCollection training, string question, int slide, string words, PassagePart part)
    {
        Say($"Ask «{question}»");
        var found = await training.Documents.SearchAsync(question, top: 1);
        Show(found);
        var best = found.Passages[0];
        Check($"slide {slide}{(part == PassagePart.SpeakerNotes ? ", what the speaker noted," : "")} comes first", best.Slide == slide && best.Part == part && best.Text.Contains(words, StringComparison.Ordinal));
        return best;
    }

    private static async Task<FolderSyncResult> SyncAsync(DocentCollection training, SampleFolder folder)
    {
        var synced = await training.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        foreach (var change in synced.Changes) Show($"  {change}");
        return synced;
    }

    private static async Task<DocentCollection> Fresh(DocentClient docent, string name)
    {
        if ((await docent.Collections.ListAsync()).Any(c => c.Name == name)) await docent.Collections.DeleteAsync(name, confirm: name);
        return await docent.Collections.EnsureAsync(name);
    }
}
