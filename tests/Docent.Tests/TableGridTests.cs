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
        Assert.Equal(["A", "B", "C"], rows.SelectMany(r => r).Where(c => c.Length > 0));
    }

    private static void Same(string[] expected, params GridCell[][] rows)
    {
        var builder = new ExtractionBuilder();
        builder.AddTable(rows);
        Assert.Equal(expected, builder.Build().Text.Split('\n').Select(l => l.TrimEnd(' ', '|')));
    }
}
