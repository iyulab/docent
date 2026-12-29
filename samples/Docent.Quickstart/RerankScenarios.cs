using System.Diagnostics;
using System.Globalization;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>A model on this machine that orders the first results of a search.</summary>
internal sealed class RerankScenarios(Options options)
{
    /// <summary>What answers a question in other words than its own, and the question.</summary>
    private static readonly (string Question, string Answer)[] Facts =
    [
        ("다치면 누구에게 먼저 알리나요?", "사고로 부상을 입은 사람은 현장 책임자에게 즉시 보고한다."),
        ("쉬는 날은 일 년에 며칠인가요?", "한 해를 채운 사원에게는 유급 휴가 십오 일을 준다."),
        ("기계가 너무 뜨거워지면 어떻게 하나요?", "설비가 과열되면 전원을 내리고 식을 때까지 기다린다."),
        ("출장 가서 쓴 돈은 언제까지 청구하나요?", "여비 정산은 복귀한 날부터 이 주 안에 마친다."),
        ("How long may visitors park?", "A guest's car can stay in the yard for four hours."),
    ];

    /// <summary>About as long as a passage of a manual, so that the time it takes means something.</summary>
    private const string Around = """
        이 절은 현장에서 일하는 모든 사람에게 적용한다. 담당자는 작업을 시작하기 전에 점검표를 확인하고, 빠진 항목이 있으면 채운 다음 서명한다.
        점검표는 한 달 동안 보관하며, 바뀐 내용은 게시판에 붙인다. 장비를 쓰는 사람은 보호구를 갖추고, 통로에는 물건을 두지 않는다.
        교대할 때에는 앞 조가 남긴 기록을 읽고, 풀리지 않은 문제가 있으면 다음 조에 말로도 전한다. 문서의 번호와 개정일은 첫 쪽에 적는다.
        """;

    private string Local => $"Rerank=local; Rerank Model=\"{options.RerankModelFolder}\"; Rerank Timeout=120";

    public async Task Inside()
    {
        Title("rerank — a model inside this program puts the first results in order");
        if (!HasModel()) return;
        await using var plain = await DocentClient.OpenAsync(options.Beside("rerank"));
        await FillAsync(plain);
        await using var docent = await DocentClient.OpenAsync($"{options.Beside("rerank")}; {Local}");
        await AskAsync(await plain.Collections.GetAsync("rules"), await docent.Collections.GetAsync("rules"));
        Show($"memory of this program: {Environment.WorkingSet >> 20} MB");

        Say("Name a folder that holds no model:");
        await Refused("rerank_model_not_found", async () => { await using var _ = await DocentClient.OpenAsync($"{options.Beside("rerank")}; Rerank=local; Rerank Model={SampleFolder.Source}"); });
        Say("Name a model that is none for this:");
        if (File.Exists(Path.Combine(options.ModelFolder, "model.onnx")))
            await Refused("rerank_cannot_tell", async () => { await using var _ = await DocentClient.OpenAsync($"{options.Beside("rerank")}; Rerank=local; Rerank Model=\"{options.ModelFolder}\""); });
    }

    public async Task InServer()
    {
        Title("server-rerank-local — the same in a server");
        if (!HasModel()) return;
        await using var plain = await ServerContainer.StartAsync(options.Beside("rerank_plain"));
        await using var server = await ServerContainer.StartAsync($"{options.Beside("rerank_local")}; {Local}");
        await using var without = await DocentClient.OpenAsync(await plain.ConnectAsync());
        await using var with = await DocentClient.OpenAsync(await server.ConnectAsync());
        await FillAsync(without);
        await FillAsync(with);
        await AskAsync(await without.Collections.GetAsync("rules"), await with.Collections.GetAsync("rules"));
        Show($"memory of the server: {await Docker.RunAsync("stats", "--no-stream", "--format", "{{.MemUsage}}", server.Name)}");
    }

    private bool HasModel()
    {
        if (File.Exists(Path.Combine(options.RerankModelFolder, "model.onnx"))) return true;
        Check($"there is a model that orders results at {options.RerankModelFolder}; 'prepare-rerank-model' downloads it once", false);
        return false;
    }

    private static async Task FillAsync(DocentClient docent)
    {
        if ((await docent.Collections.ListAsync()).Any(c => c.Name == "rules")) await docent.Collections.DeleteAsync("rules", confirm: "rules");
        var rules = await docent.Collections.EnsureAsync("rules");
        var others = Enumerable.Range(1, 25 - Facts.Length).Select(i => $"제{i}조에 따라 자재 {i * 7}개를 창고 {i}번 선반에 둔다.");
        await rules.PutAsync([.. Facts.Select(f => f.Answer).Concat(others).Select((text, i) => new DocentRecord($"r-{i:00}", $"{Around}\n{text}"))]);
    }

    private static async Task AskAsync(DocentCollection plain, DocentCollection rules)
    {
        var (times, right, before) = (new List<double>(), 0, 0);
        foreach (var (question, answer) in Facts)
        {
            Say($"Ask «{question}»");
            var first = await plain.SearchAsync(question, top: 25);
            var watch = Stopwatch.StartNew();
            var found = await rules.SearchAsync(question, top: 25);
            times.Add(watch.Elapsed.TotalSeconds);
            var place = first.Hits.ToList().FindIndex(h => h.Text.Contains(answer, StringComparison.Ordinal)) + 1;
            Show($"{found.Hits[0].Text.Split('\n')[^1]} (number {place} without the model)");
            Show(found.Explanation);
            if (place == 1) before++;
            if (found.Hits[0].Text.Contains(answer, StringComparison.Ordinal)) right++;
            Check("20 were judged", found.Explanation.Rerank is { Judged: 20, Problem: null });
        }

        times.Sort();
        Check($"the answer comes first more often than without the model: {right} of {Facts.Length} times, and {before} without", right > before);
        Show(string.Create(CultureInfo.InvariantCulture, $"a search took {times[times.Count / 2]:0.0} s in the middle and {times[^1]:0.0} s at most, on {Environment.ProcessorCount} processors"));
    }
}
