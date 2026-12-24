using Docent.Core;

namespace Docent.Reranking;

/// <summary>
/// Finds out whether a reranker can tell what answers a question from what does not. One that was converted wrongly, or
/// is no reranker at all, answers like any other, and would quietly make every search worse.
/// </summary>
internal sealed class CheckedReranker(IReranker inner) : IReranker
{
    public const string CannotTell = "it cannot tell answers from texts that have nothing to do with the question";

    private bool? _canTell;

    /// <summary>In each language: questions, and what answers them in the same order. The other answers are the wrong ones.</summary>
    private static readonly (string Question, string Answer)[][] Languages =
    [
        [
            ("How warm must the oven be?", "The oven is kept at 175 degrees for four hours."),
            ("Who signs the contract?", "The contract is signed by the head of purchasing."),
            ("When does the next meeting take place?", "The next meeting takes place on Thursday at ten."),
            ("Which colour does the warning lamp have?", "The warning lamp is red and blinks twice."),
            ("How often is the filter changed?", "The filter is changed every three months."),
        ],
        [
            ("오븐 온도는 몇 도인가?", "오븐 온도는 175도로 네 시간 동안 유지한다."),
            ("계약서에는 누가 서명하는가?", "계약서에는 구매팀장이 서명한다."),
            ("다음 회의는 언제 열리는가?", "다음 회의는 목요일 열 시에 열린다."),
            ("경고등은 무슨 색인가?", "경고등은 빨간색이고 두 번 깜박인다."),
            ("필터는 얼마나 자주 교체하는가?", "필터는 석 달마다 교체한다."),
        ],
    ];

    public string Model => inner.Model;

    public int Depth => inner.Depth;

    /// <summary>One that did not answer when the instance was opened is checked when it does.</summary>
    public async Task<RerankScores> ScoreAsync(string query, IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (_canTell is null) await CheckAsync(ct).ConfigureAwait(false);
        return _canTell == false ? new RerankScores(null, CannotTell) : await inner.ScoreAsync(query, texts, ct).ConfigureAwait(false);
    }

    /// <summary>Whether it can, in one language at least; null when it did not answer, which says nothing about it.</summary>
    public async Task<bool?> CheckAsync(CancellationToken ct) => _canTell ??= await CanTellAsync(inner, ct).ConfigureAwait(false);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private static async Task<bool?> CanTellAsync(IReranker reranker, CancellationToken ct)
    {
        foreach (var pairs in Languages)
        {
            var answers = pairs.Select(p => p.Answer).ToArray();
            var right = 0;
            for (var i = 0; i < pairs.Length; i++)
            {
                if ((await reranker.ScoreAsync(pairs[i].Question, answers, ct).ConfigureAwait(false)).Values is not { } scores) return null;
                if (scores.Where((_, other) => other != i).All(s => s < scores[i])) right++;
            }

            // By chance, four of five are right once in a hundred and fifty times.
            if (right >= pairs.Length - 1) return true;
        }

        return false;
    }
}
