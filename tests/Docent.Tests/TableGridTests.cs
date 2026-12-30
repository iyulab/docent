using Docent.Core;
using Xunit;

namespace Docent.Tests;

public sealed class TableGridTests
{
    [Fact]
    public void A_cell_under_a_merged_one_stays_in_its_column() => Same(
        ["Team | Quarter 1", "| January | February | March", "Logistics | 12 | 15 | 9", "| 3 | 4 | 5"],
        [new("Team", 1, 2), new("Quarter 1", 3)],
        [new("January"), new("February"), new("March")],
        [new("Logistics", 1, 2), new("12"), new("15"), new("9")],
        [new("3"), new("4"), new("5")]);

    [Fact]
    public void Cells_that_are_merged_both_ways_cover_their_rows_and_columns() => Same(
        ["A |  | B", "|  | C", "D | E | F"],
        [new("A", 2, 2), new("B")],
        [new("C")],
        [new("D"), new("E"), new("F")]);

    [Fact]
    public void A_cell_between_two_merged_ones_finds_its_place() => Same(
        ["A | 1 | B", "| 2", "| 3 | C"],
        [new("A", 1, 3), new("1"), new("B", 1, 2)],
        [new("2")],
        [new("3"), new("C")]);

    [Fact]
    public void Columns_in_which_nothing_begins_are_left_out() => Same(
        ["Name | Kim", "Reason | Family"],
        [new("Name", 3), new("", 1), new("Kim", 7)],
        [new("Reason", 3), new("", 1), new("Family", 7)]);

    [Fact]
    public void A_width_that_no_table_has_costs_nothing()
    {
        var rows = TableGrid.Lay([[new("A", int.MaxValue, int.MaxValue), new("B")], [new("C")]]);

        Assert.All(rows, r => Assert.InRange(r.Length, 1, 3));
        Assert.Equal(["A", "B", "C"], rows.SelectMany(r => r).Select(c => c.Text).Where(c => c.Length > 0));
    }

    [Fact]
    public void A_place_under_a_merged_cell_is_told_from_an_empty_one()
    {
        var (text, passages) = Cut(1_000,
            [new("Tank"), new("Checked by"), new("Limit")],
            [new("1"), new("Team A", 1, 3), new("40")],
            [new("2"), new("", 1, 2)],
            [new("3")]);

        Assert.Equal("Tank | Checked by | Limit\n1 | Team A | 40\n2 |  |\n3 |  |", text);
        Assert.Equal([new(3, 2, "Team A", true), new(4, 2, "Team A", true)], Assert.Single(passages).Covered);
    }

    [Fact]
    public void A_title_across_a_table_covers_what_is_beside_it() => Assert.Equal(
        [new(1, 2, "Line 1", false), new(1, 3, "Line 1", false), new(2, 2, "V-1", false), new(3, 1, "V-1", true), new(3, 2, "V-1", true)],
        Assert.Single(Cut(1_000, [new("Line 1", 3)], [new("V-1", 2, 2), new("open")], [new("shut")], [new("a"), new("b"), new("c")]).Passages).Covered);

    [Fact]
    public void A_merged_cell_that_begins_in_an_earlier_passage_is_told_in_the_later_ones()
    {
        var (text, passages) = Cut(24, [new("Team A", 1, 4), new("first valve")], [new("second valve")], [new("third valve")], [new("fourth valve")]);

        Assert.Equal(["Team A | first valve", "| second valve", "| third valve", "| fourth valve"], text.Split('\n'));
        Assert.True(passages.Count > 1);
        Assert.Equal(3, passages.Sum(p => p.Covered.Count));
        foreach (var (words, covered) in passages)
            foreach (var cell in covered)
            {
                Assert.Equal((1, "Team A", true), (cell.Column, cell.Text, cell.IsFromAbove));
                Assert.StartsWith("| ", words.Split('\n')[cell.Line - 1], StringComparison.Ordinal);
            }
    }

    [Fact]
    public void Each_piece_of_a_row_that_is_cut_tells_its_own_places()
    {
        var (_, passages) = Cut(30,
            [new("a"), new("over it", 1, 2), new("b"), new("beyond", 1, 2)],
            [new("one two three four five six"), new("seven eight nine ten eleven")]);

        Assert.Equal(
            [("a | over it | b | beyond", ""), ("one two three four five six |", "1/2/over it"), ("| seven eight nine ten eleven", ""), ("|", "1/4/beyond")],
            passages.Select(p => (p.Words, string.Join(',', p.Covered.Select(c => $"{c.Line}/{c.Column}/{c.Text}")))));
    }

    [Fact]
    public void A_long_merged_cell_is_told_in_part()
    {
        var cell = Assert.Single(Assert.Single(Cut(5_000, [new(new string('x', 3_000), 1, 2), new("1")], [new("2")]).Passages).Covered);

        Assert.Equal(new string('x', 200) + "…", cell.Text);
    }

    [Fact]
    public void An_empty_place_at_the_top_of_the_next_page_may_go_on_from_the_cell_above_it()
    {
        GridCell[][] first = [[new("Room"), new("Machine"), new("Cleaned")], [new("Boiling", 1, 2), new("Kettle"), new("daily")], [new("Tunnel"), new("weekly")]];
        GridCell[][] second = [[new("Room"), new("Machine"), new("Cleaned")], [new("", 1, 2), new("Pipes"), new("")], [new("Hood"), new("")], [new(""), new("Lamp"), new("")]];
        var builder = new ExtractionBuilder();
        builder.AddTable(second, 2, before: new GoingOn(1, TableGrid.Last(first)));
        var read = builder.Build();
        var passage = Assert.Single(new Splitter(1_000, null).Split(read));

        Assert.Equal("Room | Machine | Cleaned\n| Pipes |\n| Hood |\n| Lamp |", read.Text);
        Assert.Equal([new(2, 1, "Boiling"), new(2, 3, "weekly"), new(3, 1, "Boiling")], passage.Origin!.MaybeContinuedCells!);
        Assert.Null(passage.Origin.CoveredCells);
        Assert.Equal("Boiling", TableGrid.Last(second[..3], new GoingOn(1, TableGrid.Last(first)))[0]); // and to the page after
    }

    private static (string Text, IReadOnlyList<(string Words, IReadOnlyList<CoveredCell> Covered)> Passages) Cut(int longest, params GridCell[][] rows)
    {
        var builder = new ExtractionBuilder();
        builder.AddTable(rows);
        var read = builder.Build();
        return (read.Text, [.. new Splitter(longest, null).Split(read).Select(p => (read.Text[p.Start..p.End], p.Origin?.CoveredCells ?? []))]);
    }

    private static void Same(string[] expected, params GridCell[][] rows)
    {
        var builder = new ExtractionBuilder();
        builder.AddTable(rows);
        Assert.Equal(expected, builder.Build().Text.Split('\n').Select(l => l.TrimEnd(' ', '|')));
    }
}
