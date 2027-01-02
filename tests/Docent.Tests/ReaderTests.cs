using System.Reflection;
using System.Text;
using Docent.Core;
using Docent.Readers;
using Xunit;

namespace Docent.Tests;

/// <summary>What readers take out of files is what the author wrote, no more and no less.</summary>
public sealed class ReaderTests
{
    [Theory]
    [InlineData("공정/oven-manual.pdf")]
    [InlineData("공정/mold-check.docx")]
    [InlineData("인사/travel-cost.doc")]
    [InlineData("인사/leave-rule.hwpx")]
    [InlineData("안전/protective-gear.md")]
    [InlineData("parking-notice.txt")]
    [InlineData("old-notice.txt")]
    public void The_extraction_is_the_manuscript(string name)
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, name));

        Assert.Null(read.Reason);
        var lines = SampleDocuments.Lines(Path.GetFileNameWithoutExtension(name), marked: !name.EndsWith(".txt", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.Contains(l, read.Text));

        // A PDF file does not say where a paragraph ends, and the picture in the Markdown file has a caption of its own.
        if (name.EndsWith(".md", StringComparison.Ordinal)) lines = [.. lines, "보호구 그림"];
        Assert.Equal(string.Join(' ', lines), string.Join(' ', read.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    [Theory]
    [InlineData("공정/oven-manual.pdf")]
    [InlineData("공정/mold-check.docx")]
    [InlineData("인사/travel-cost.doc")]
    [InlineData("인사/leave-rule.hwpx")]
    [InlineData("안전/protective-gear.md")]
    public void Headings_are_known_with_their_levels(string name)
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, name));

        var expected = File.ReadAllLines(Path.Combine(SampleDocuments.Root, "manuscripts", Path.GetFileNameWithoutExtension(name) + ".txt")).Where(l => l.StartsWith('#')).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, read.Blocks.Where(b => b.Heading > 0).Select(b => $"{new string('#', b.Heading)} {read.Text[b.Start..b.End]}"));
    }

    [Fact]
    public void Pages_are_the_pages_of_the_file()
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));

        Assert.Equal(2, read.Blocks.Single(b => read.Text[b.Start..b.End].Contains("150 ℃")).Page);
        Assert.Equal(3, read.Blocks.Single(b => read.Text[b.Start..b.End].Contains("119")).Page);
    }

    [Theory]
    [InlineData("line-scan.pdf", "no_text")]
    [InlineData("half-scanned.pdf", "partial")]
    [InlineData("contract.pdf", "encrypted")]
    [InlineData("old-report.docx", "damaged")]
    [InlineData("price-list.html", "unsupported")]
    [InlineData("empty.txt", "empty")]
    [InlineData("blank.docx", "no_text")]
    public void What_cannot_be_read_has_its_reason(string name, string reason)
    {
        var read = Read(Path.Combine(SampleDocuments.Unreadable, name));

        Assert.Equal(reason, read.Reason);
        Assert.NotEmpty(read.Detail!);
        Assert.Equal(reason == "partial", read.Text.Length > 0);
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".docx")]
    [InlineData(".doc")]
    [InlineData(".hwpx")]
    [InlineData(".hwp")]
    [InlineData(".xlsx")]
    [InlineData(".xls")]
    [InlineData(".pptx")]
    [InlineData(".ppt")]
    public void Any_bytes_give_a_reason_not_an_exception(string extension)
    {
        Assert.Equal(DocumentReason.Empty, FileReaders.For("x" + extension).Read([]).Reason);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("x" + extension).Read("this is not it at all"u8.ToArray()).Reason);
        var random = new byte[5000];
        new Random(7).NextBytes(random);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("x" + extension).Read(random).Reason);
    }

    [Fact]
    public void A_program_sends_a_server_every_kind_of_file_that_is_read()
    {
        Assert.All(DocentFiles.Extensions, e => Assert.NotSame(FileReaders.None, FileReaders.For("a" + e)));
        Assert.Equal(FileReaders.Known.Count, DocentFiles.Extensions.Select(e => FileReaders.For("a" + e)).Distinct().Count());
    }

    [Fact]
    public void A_reader_this_machine_lacks_says_so()
    {
        var reader = FileReaders.With<ReaderTests>("somelib", _ => throw new InvalidOperationException(), () => throw new DllNotFoundException());

        Assert.True(reader.IsMissing);
        Assert.Equal(DocumentReason.Unsupported, reader.Read([1]).Reason);
        Assert.Contains("somelib", reader.Read([1]).Detail);
        Assert.All(FileReaders.Known, r => Assert.False(r.IsMissing));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(50)]
    [InlineData(70)]
    [InlineData(90)]
    public void A_file_cut_short_is_damaged_not_quoted(int percent)
    {
        foreach (var name in new[] { "공정/oven-manual.pdf", "공정/mold-check.docx", "인사/travel-cost.doc", "인사/leave-rule.hwpx", "../sheets/valves-2026.xlsx", "../sheets/valves-2026.xls", "../slides/curing-training.pptx", "../slides/curing-training.ppt" })
        {
            var whole = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, name));
            var read = FileReaders.For(name).Read(whole[..(whole.Length * percent / 100)]);
            Assert.Equal((name, DocumentReason.Damaged, ""), (name, read.Reason, read.Text));
        }
    }

    [Fact]
    public void A_page_of_a_pdf_that_is_broken_inside_is_told_and_not_quoted()
    {
        var content = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));
        var at = content.AsSpan().IndexOf("stream\n"u8) + 7;
        for (var i = at + 100; i < at + 116; i++) content[i] ^= 0xFF;

        var read = FileReaders.For("a.pdf").Read(content);

        Assert.Equal((DocumentReason.Partial, "page 1 could not be read, or not wholly"), (read.Reason, read.Detail));
        Assert.Equal([2, 3], read.Blocks.Select(b => b.Page!.Value).Distinct());
    }

    /// <summary>One bit after the other is changed in each compressed part, of a page or of a font: no page may give other words and say nothing.</summary>
    [Fact]
    public void Whatever_part_of_a_pdf_is_broken_no_other_words_are_quoted()
    {
        var content = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));
        var whole = PagesOf(FileReaders.For("a.pdf").Read(content));
        var told = 0;
        for (var at = 0; content.AsSpan(at).IndexOf("stream\n"u8) is >= 0 and var found;)
        {
            var start = at + found + 7;
            at = start + content.AsSpan(start).IndexOf("endstream"u8) + 10;
            foreach (var part in new[] { 5, 3, 2 })
            {
                var broken = (byte[])content.Clone();
                broken[start + ((at - 10 - start) / part)] ^= 0x10;
                var read = FileReaders.For("a.pdf").Read(broken);
                if (read.Reason is not null) told++;
                foreach (var (page, words) in PagesOf(read)) Assert.Equal(whole[page], words);
                if (read.Reason is null) Assert.Equal(whole.Keys, PagesOf(read).Keys);
            }
        }

        Assert.True(told > 0);

        static SortedDictionary<int, string> PagesOf(Extraction read) =>
            new(read.Blocks.GroupBy(b => b.Page ?? 0).ToDictionary(g => g.Key, g => string.Join('\n', g.Select(b => read.Text[b.Start..b.End]))));
    }

    [Fact]
    public void Lines_at_the_right_edge_stay_where_they_stand()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("""
            BT /F1 11 Tf 450 760 Td (2 March 2026) Tj ET
            BT /F1 11 Tf 60 730 Td (To the heads of all teams) Tj ET
            BT /F1 11 Tf 60 700 Td (The store is locked at six, and the key stays in the drawer.) Tj ET
            BT /F1 11 Tf 440 670 Td (Head of Logistics) Tj ET
            BT /F1 11 Tf 60 640 Td (Copy: General Affairs) Tj ET
            """));

        Assert.Null(read.Reason);
        string[] lines = ["2 March 2026", "To the heads of all teams", "The store is locked", "Head of Logistics", "Copy: General Affairs"];
        var places = lines.Select(l => read.Text.IndexOf(l, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);
    }

    [Fact]
    public void Words_in_a_layer_that_is_off_are_left_out_and_told()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("""
            BT /F1 11 Tf 60 760 Td (The boiler is drained every Friday.) Tj ET
            /OC /L1 BDC BT /F1 11 Tf 60 700 Td (Old draft) Tj ET EMC
            """));

        Assert.Equal((DocumentReason.Partial, "it holds 8 characters in layers that are turned off, which are left out"), (read.Reason, read.Detail));
        Assert.Contains("The boiler is drained every Friday.", read.Text);
        Assert.DoesNotContain("draft", read.Text);
    }

    [Fact]
    public void Words_in_the_color_of_the_page_are_left_out_and_told()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("""
            BT /F1 11 Tf 60 760 Td (The boiler is drained every Friday.) Tj ET
            1 1 1 rg BT /F1 11 Tf 60 700 Td (Old draft) Tj ET
            """));

        Assert.Equal((DocumentReason.Partial, "it holds 8 characters that do not show on the page, which are left out"), (read.Reason, read.Detail));
        Assert.Contains("The boiler is drained every Friday.", read.Text);
        Assert.DoesNotContain("draft", read.Text);
    }

    [Fact]
    public void White_words_on_a_dark_ground_are_read()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("""
            0 0 0.4 rg 40 680 500 120 re f
            1 1 1 rg BT /F1 11 Tf 60 740 Td (The boiler is drained every Friday.) Tj ET
            """));

        Assert.Contains("The boiler is drained every Friday.", read.Text);
        Assert.DoesNotContain("do not show", read.Detail ?? "");
    }

    [Fact]
    public void A_pdf_whose_only_text_is_in_a_layer_that_is_off_says_so()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("/OC /L1 BDC BT /F1 11 Tf 60 700 Td (Old draft) Tj ET EMC"));

        Assert.Equal((DocumentReason.NoText, "it holds no other text: it holds 8 characters in layers that are turned off, which are left out"), (read.Reason, read.Detail));
    }

    [Fact]
    public void What_is_filled_into_a_form_and_painted_nowhere_is_told_as_not_read()
    {
        var read = FileReaders.For("a.pdf").Read(Pdf("BT /F1 11 Tf 60 760 Td (Name of the applicant) Tj ET", "/Annots [7 0 R]", "/AcroForm << /Fields [7 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Kim) /Rect [200 755 400 775] >>"));

        Assert.Equal((DocumentReason.Partial, "it is a form, and what is filled into one of its fields is not read"), (read.Reason, read.Detail));
        Assert.Contains("Name of the applicant", read.Text);
    }

    [Fact]
    public void What_is_filled_into_a_form_and_painted_is_read()
    {
        const string Painted = "BT /F1 11 Tf 2 5 Td (Kim Minsu) Tj ET";
        var read = FileReaders.For("a.pdf").Read(Pdf("BT /F1 11 Tf 60 760 Td (Name of the applicant) Tj ET", "/Annots [7 0 R 9 0 R]", "/AcroForm << /Fields [7 0 R 9 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /F 4 /FT /Tx /T (name) /V (Kim Minsu) /Rect [200 755 400 775] /AP << /N 8 0 R >> >>",
            $"<< /Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Length {Painted.Length} >>\nstream\n{Painted}\nendstream",
            "<< /Type /Annot /Subtype /Widget /F 4 /FT /Tx /T (left empty) /Rect [200 725 400 745] >>"));

        Assert.Null(read.Reason);
        Assert.Contains("Kim Minsu", read.Text);
    }

    /// <summary>The picture covers a quarter of the page. With a page number and a title it is what the page shows; beside a paragraph it is a figure.</summary>
    [Theory]
    [InlineData("Annex 1", true)]
    [InlineData("The boiler is drained every Friday, and the oven is checked every Monday.", false)]
    public void A_page_with_hardly_more_than_a_picture_is_told(string words, bool told)
    {
        var read = FileReaders.For("a.pdf").Read(Pdf($"BT /F1 11 Tf 60 760 Td ({words}) Tj ET q 400 0 0 300 90 300 cm /I1 Do Q", "", "",
            "<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 1 >>\nstream\nA\nendstream"));

        Assert.Equal(told ? "what page 1 shows is mostly a picture, and words that are part of it are not read" : null, read.Detail);
        Assert.Contains(words, read.Text);
    }

    [Theory]
    [InlineData("page 4", 4)]
    [InlineData("pages 1, 3-5, 9-10", 1, 3, 4, 5, 9, 10)]
    public void Pages_are_all_named(string named, params int[] numbers) => Assert.Equal(named, DocumentPages.Name([.. numbers]));

    /// <summary>In a file of one page nothing confirms a page number, and a missing total is worse than one number too many.</summary>
    [Theory]
    [InlineData(60, 11)]
    [InlineData(60, 8)]
    [InlineData(790, 8)]
    public void A_number_at_the_edge_of_an_only_page_stays_with_its_words(int y, int size)
    {
        var lines = string.Concat(Enumerable.Range(0, 12).Select(i => $"BT /F1 11 Tf 60 {700 - (18 * i)} Td (The night shift locks the north gate and hands over the keys.) Tj ET "));
        var read = FileReaders.For("a.pdf").Read(Pdf($"{lines}BT /F1 {size} Tf 60 {y} Td (Total) Tj ET BT /F1 {size} Tf 500 {y} Td (1250) Tj ET"));

        Assert.Null(read.Reason);
        Assert.Matches(@"Total\W+1250", read.Text);
    }

    /// <summary>A PDF of one page. The layer «L1» is off. The part given last is number 7, and the picture «I1» if it is one.</summary>
    private static byte[] Pdf(string drawn, string page = "", string catalog = "", params string[] more)
    {
        string[] parts =
        [
            "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [6 0 R] /D << /OFF [6 0 R] /Order [6 0 R] >> >> " + catalog + " >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 5 0 R /Resources << /Font << /F1 4 0 R >> /Properties << /L1 6 0 R >>" + (more.Length == 0 ? "" : " /XObject << /I1 7 0 R >>") + " >> " + page + " >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Length {drawn.Length} >>\nstream\n{drawn}\nendstream",
            "<< /Type /OCG /Name (Draft) >>",
            .. more,
        ];
        var file = new StringBuilder("%PDF-1.7\n");
        var places = new List<int>();
        for (var i = 0; i < parts.Length; i++)
        {
            places.Add(file.Length);
            file.Append($"{i + 1} 0 obj\n{parts[i]}\nendobj\n");
        }

        var table = file.Length;
        file.Append($"xref\n0 {parts.Length + 1}\n0000000000 65535 f \n");
        foreach (var place in places) file.Append($"{place:D10} 00000 n \n");
        file.Append($"trailer\n<< /Size {parts.Length + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(file.ToString());
    }

    /// <summary>A PDF that opens without a password but is locked against copying, with sixteen bytes changed in what its second page holds.</summary>
    [Fact]
    public void A_broken_page_of_a_locked_pdf_is_told_and_not_quoted()
    {
        var read = Read(Own("locked-broken.pdf"));

        Assert.Equal(DocumentReason.Partial, read.Reason);
        Assert.StartsWith("page 2 ", read.Detail);
        var whole = Read(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));
        Assert.Equal(whole.Blocks.Where(b => b.Page != 2).Select(b => (b.Page, whole.Text[b.Start..b.End])), read.Blocks.Select(b => (b.Page, read.Text[b.Start..b.End])));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_pdf_that_lost_a_page_is_damaged_not_quoted(int page)
    {
        var bytes = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));
        var at = -1;
        for (var i = 0; i <= page; i++) at += 1 + bytes.AsSpan(at + 1).IndexOf("/Type /Page\n"u8);
        "/Typo"u8.CopyTo(bytes.AsSpan(at));

        var read = FileReaders.For("a.pdf").Read(bytes);

        Assert.Equal(DocumentReason.Damaged, read.Reason);
        Assert.Empty(read.Text);
    }

    [Fact]
    public void A_page_that_a_picture_covers_is_told_whatever_is_typed_on_it()
    {
        var read = Read(Own("numbered-scan.pdf"));

        Assert.Equal(DocumentReason.Partial, read.Reason);
        Assert.Equal("what pages 1-3 show is mostly a picture, and words that are part of it are not read", read.Detail);
        Assert.Contains("Oven 3 is checked every Monday.", read.Text);
    }

    [Fact]
    public void A_scanned_page_with_a_typed_stamp_is_told_and_one_the_scanner_has_read_is_not()
    {
        var read = Read(Own("stamped-scan.pdf"));

        Assert.Equal(DocumentReason.Partial, read.Reason);
        Assert.Equal("what page 1 shows is mostly a picture, and words that are part of it are not read", read.Detail);
        Assert.Contains("COPY", read.Text);
        Assert.Contains("The boiler is drained every Friday.", read.Text);
        Assert.Contains("Oven 3 is checked every Monday.", read.Text);
    }

    [Fact]
    public void Lines_in_a_fixed_width_font_are_read_like_the_others()
    {
        var read = Read(Own("fixed-width.pdf"));

        Assert.Null(read.Reason);
        Assert.Equal(
            ["The unit is delivered with this number:", "SN-2024-000317", "Start the service with these two commands:", "stop oven --now\nstart oven --line 3", "Then wait for the green light."],
            Blocks(read));
    }

    /// <summary>Page 2 has its letters drawn as shapes, 3 is empty, 4 is gray all over, 5 has only its number.</summary>
    [Fact]
    public void A_page_that_shows_something_but_has_no_letters_is_told_and_a_blank_one_is_not()
    {
        var read = Read(Own("drawn-letters.pdf"));

        Assert.Equal(DocumentReason.Partial, read.Reason);
        Assert.Equal("page 2 could not be read, or not wholly", read.Detail);
        Assert.Contains("The boiler is drained every Friday.", read.Text);
    }

    [Fact]
    public void A_pdf_cut_short_has_no_end()
    {
        foreach (var file in Directory.GetFiles(SampleDocuments.Readable, "*.pdf", SearchOption.AllDirectories))
        {
            var content = File.ReadAllBytes(file);
            Assert.True(PdfReader.HasEnd(content), file);
            Assert.False(PdfReader.HasEnd(content[..(content.Length * 9 / 10)]), file);
        }
    }

    [Fact]
    public void Markdown_keeps_lines_that_look_like_targets_of_links()
    {
        var read = FileReaders.For("a.md").Read(Encoding.UTF8.GetBytes("""
            # 안전 규정

            법에 따른다[^1]. 점검은 매월 한다[^2]. [양식][f]을 쓴다.

            [^1]: 산업안전보건법
            [^2]: 제5조를 본다.

            [담당]: 설비팀

            [//]: # (주석)
            [f]: https://example.com/form

            ## 다음

            끝
            """));

        Assert.Equal(["안전 규정", "법에 따른다[^1]. 점검은 매월 한다[^2]. 양식을 쓴다.", "[^1]: 산업안전보건법", "[^2]: 제5조를 본다.", "[담당]: 설비팀", "다음", "끝"],
            read.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData("char=\"※\" useImage=\"0\"")]
    [InlineData("char=\"\" useImage=\"1\"")]
    public void A_list_item_in_hangul_keeps_its_words_whatever_its_sign_is(string sign)
    {
        var content = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "인사/leave-rule.hwpx"));
        var plain = FileReaders.For("a.hwpx").Read(content).Text;
        var changed = Changed(content, "Contents/header.xml", h => h
            .Replace("<hh:paraProperties", $"<hh:bullets itemCnt=\"1\"><hh:bullet id=\"1\" {sign}><hh:paraHead level=\"0\"/></hh:bullet></hh:bullets><hh:paraProperties")
            .Replace("type=\"NONE\" idRef=\"0\"", "type=\"BULLET\" idRef=\"1\""));

        Assert.Equal(plain, FileReaders.For("a.hwpx").Read(changed).Text);
    }

    [Fact]
    public void Markdown_nested_without_end_is_named_not_thrown() =>
        Assert.Equal(DocumentReason.Unsupported, FileReaders.For("a.md").Read(Encoding.UTF8.GetBytes(new string('>', 500) + " 끝")).Reason);

    [Fact]
    public void A_reader_that_fails_fails_for_the_file_only() =>
        Assert.Equal(DocumentReason.Damaged, FileReaders.With<ReaderTests>("somelib", _ => throw new InvalidOperationException()).Read([1]).Reason);

    [Fact]
    public void Only_html_is_taken_for_html()
    {
        var read = FileReaders.For("a.md").Read("줄<br>바꿈 List<string> 굵<b>은</b> 글 <!-- 없음 -->"u8.ToArray());

        Assert.Equal("줄\n바꿈 List<string> 굵은 글", read.Text);
    }

    /// <summary>
    /// The reader of PDF files puts a space where a line breaks inside a word, and runs the cells of a table without
    /// lines together. All else is there, in order. What is wrong today is pinned down here, so that it shows when it
    /// changes.
    /// </summary>
    [Fact]
    public void A_list_in_a_pdf_keeps_its_marks_and_its_words()
    {
        var read = Read(Own("work-steps.pdf"));

        Assert.Null(read.Reason);
        var lines = SampleDocuments.Lines("work-steps", marked: true);
        Assert.All(lines.Where(l => l.Length < 20 && !l.Contains('|')), l => Assert.Contains(l, Blocks(read)));
        Assert.Equal(Bare(lines), Bare([read.Text]));
        Assert.Contains("유효 기간이 지 난 장비", read.Text);
        Assert.Contains("항목 기준 주기", read.Text);

        static string Bare(IEnumerable<string> lines) => string.Concat(lines.SelectMany(l => l).Where(c => c != '|' && !char.IsWhiteSpace(c)));
    }

    [Fact]
    public void Short_headings_and_a_table_with_long_cells_in_a_pdf_stay_what_they_are()
    {
        var read = Read(Own("short-headings.pdf"));

        Assert.Equal(["비상 대응 지침", "제1장 총칙", "제2장 조치", "비상 조치 표", "보고"], read.Blocks.Where(b => b.Heading > 0).Select(b => read.Text[b.Start..b.End]));
        var blocks = Blocks(read);
        Assert.Equal(["온도가 범위를 벗어나면 다음 표를 따른다.", "설비 | 조치 | 담당"], blocks[(blocks.IndexOf("비상 조치 표") + 1)..][..2]);
        Assert.Contains("금형 | 냉각수를 잠그고 압력을 뺀다 | 생산팀", blocks);
        Assert.Contains("가열로|175℃를넘으면전원을내리고문을연뒤온도가내려갈때까지설비앞을지키며기록한다|설비팀야간근무자와안전담당자가함께", read.Text.Replace(" ", ""));
        Assert.Equal("조치를 마치면 반장에게 알린다.", blocks[^1]);
    }

    /// <summary>The headings of the articles are as large as the text, and one of them is the last line of a page.</summary>
    [Fact]
    public void Headings_as_large_as_the_text_in_a_pdf_are_known_also_at_the_end_of_a_page()
    {
        var read = Read(Own("last-line-heading.pdf"));

        Assert.Equal(
            ["# 전산 장비 관리 지침",
             "## 제1장 총칙", "### 제1조(목적)", "### 제2조(적용 범위)", "### 제3조(점검)",
             "## 제2장 관리", "### 제4조(반출)", "### 제5조(보관)", "### 제6조(폐기)",
             "## 제3장 운영", "### 제7조(교육)", "### 제8조(보고)", "### 제9조(비상 조치)",
             "## 제4장 보칙", "### 제10조(예외)", "### 제11조(목적)", "### 제12조(적용 범위)"],
            read.Blocks.Where(b => b.Heading > 0).Select(b => $"{new string('#', b.Heading)} {read.Text[b.Start..b.End]}"));
        var last = read.Blocks.ToList().FindIndex(b => read.Text[b.Start..b.End] == "제7조(교육)");
        Assert.True(read.Blocks[last].Page < read.Blocks[last + 1].Page);
    }

    [Fact]
    public void Automatic_numbers_in_word_are_part_of_the_text_and_bullets_are_not() =>
        Assert.Equal(["제1조 목적", "가) 가 항목", "나) 나 항목", "제2조 범위", "모자를 쓴다.", "예외는 없다.", "다음은 →", "남은 말x", "제3조 칸 하나 | 칸 둘"], Blocks(Read(Own("numbered.docx"))));

    [Fact]
    public void Merged_cells_of_a_word_table_leave_the_others_in_their_columns() =>
        Assert.Equal(["Team | Quarter 1 |  |", "| January | February | March", "Logistics | 12 | 15 | 9", "| 3 | 4 | 5"], Blocks(Read(Own("merged-cells.docx"))));

    [Fact]
    public void What_a_word_file_hides_is_left_out_and_said()
    {
        var read = Read(Own("hidden.docx"));

        Assert.Equal(["보관 규정", "1. 첫째 항목", "점 항목", "보이는 글. 뒤의 글.", "합계 | 3,520 0 0 0 17,542"], Blocks(read));
        Assert.Equal((DocumentReason.Partial, "it holds 9 characters of hidden text, which are left out"), (read.Reason, read.Detail));
    }

    [Fact]
    public void What_stands_above_and_below_every_page_of_a_word_file_is_quoted_once()
    {
        // Two sections with the same header, another one on the first page and on even pages, and the number of the page below.
        var read = Read(Own("margins.docx"));

        Assert.Equal(["품질 매뉴얼 QM-07", "문서 번호", "QM-07 개정 3", "첫 쪽 머리글", "짝수 쪽 머리글", "첫 절의 글", "둘째 절의 글", "개정일 2026-12-01"], Blocks(read));
        Assert.Null(read.Reason);
    }

    [Theory]
    [InlineData("쪽 1", false)]
    [InlineData("- 12 쪽 -", false)]
    [InlineData("Page 3 of 10", false)]
    [InlineData("p. 7 / 20", false)]
    [InlineData("개정 3", true)]
    [InlineData("QM-07", true)]
    [InlineData("3쪽짜리 안내", true)]
    public void A_page_number_below_a_word_page_is_not_quoted(string footer, bool isQuoted)
    {
        var content = Changed(File.ReadAllBytes(Own("margins.docx")), "word/footer1.xml", s => s.Replace("개정일 2026-12-01", footer));

        Assert.Equal(isQuoted, Blocks(FileReaders.For("a.docx").Read(content)).Contains(footer));
    }

    [Fact]
    public void Comments_are_not_quoted_as_the_text_of_a_word_file()
    {
        var read = Read(Own("commented.docx"));

        Assert.Equal(["교육은 8시간 이상 한다.", "칸", "끝."], Blocks(read));
        Assert.Equal((DocumentReason.Partial, "2 comments were left out"), (read.Reason, read.Detail));
    }

    [Fact]
    public void Comments_are_not_quoted_as_the_text_of_a_hangul_file_and_notes_are()
    {
        const string memo = "<hp:ctrl><hp:fieldBegin id=\"7\" type=\"MEMO\"><hp:subList><hp:p><hp:run><hp:t>검토 의견</hp:t></hp:run></hp:p></hp:subList></hp:fieldBegin></hp:ctrl>";
        const string note = "<hp:ctrl><hp:footNote><hp:subList><hp:p><hp:run><hp:t>칸의 각주</hp:t></hp:run></hp:p></hp:subList></hp:footNote></hp:ctrl>";
        var content = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "인사/leave-rule.hwpx"));
        var read = FileReaders.For("a.hwpx").Read(Changed(content, "Contents/section0.xml", s => s
            .Replace("<hp:t>제1조(목적)</hp:t>", memo + "<hp:t>제1조(목적)</hp:t>").Replace("<hp:t>15일</hp:t>", "<hp:t>15일</hp:t>" + memo + note)));

        var plain = Blocks(FileReaders.For("a.hwpx").Read(content));
        plain.Insert(plain.IndexOf("1년 이상 | 15일") + 1, "칸의 각주");
        Assert.Equal(plain, Blocks(read));
        Assert.Equal((DocumentReason.Partial, "2 comments were left out"), (read.Reason, read.Detail));
    }

    [Fact]
    public void What_stands_above_and_below_every_page_of_a_hangul_file_is_quoted_once()
    {
        static string Margin(string kind, string text) => $"<hp:ctrl><hp:{kind} applyPageType=\"BOTH\"><hp:subList><hp:p><hp:run><hp:t>{text}</hp:t></hp:run></hp:p></hp:subList></hp:{kind}></hp:ctrl>";
        var content = File.ReadAllBytes(Path.Combine(SampleDocuments.Readable, "인사/leave-rule.hwpx"));
        var read = FileReaders.For("a.hwpx").Read(Changed(content, "Contents/section0.xml", s => s
            .Replace("<hp:t>휴가 규정</hp:t>", Margin("header", "문서번호 HR-07") + Margin("footer", "- 1 -") + "<hp:t>휴가 규정</hp:t>")));

        Assert.Equal(["문서번호 HR-07", .. Blocks(FileReaders.For("a.hwpx").Read(content))], Blocks(read));
        Assert.Null(read.Reason);
    }

    /// <summary>A zipped document with one of its parts changed.</summary>
    private static byte[] Changed(byte[] content, string part, Func<string, string> change)
    {
        using var file = new MemoryStream();
        file.Write(content);
        using (var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Update, true))
        {
            var entry = zip.GetEntry(part)!;
            string text;
            using (var reader = new StreamReader(entry.Open())) text = reader.ReadToEnd();
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(part).Open());
            writer.Write(change(text));
        }

        return file.ToArray();
    }

    private static string Own(string name) => Path.Combine(AppContext.BaseDirectory, "documents", name);

    private static List<string> Blocks(Extraction read) => [.. read.Blocks.Select(b => read.Text[b.Start..b.End])];

    [Fact]
    public void Words_in_html_are_kept_and_tags_are_not()
    {
        var read = FileReaders.For("a.md").Read(Encoding.UTF8.GetBytes("""
            <div class="a>b">
            <p>5 < 7 이고 9 > 8 이며 R&amp;D <b>굵</b>게</p><p>다음</p>
            <!-- 숨은 말 -->
            <style>p { color: red }</style>
            </div>
            """));

        Assert.Equal("5 < 7 이고 9 > 8 이며 R&D 굵게 다음", string.Join(' ', read.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public void Text_is_kept_to_the_character()
    {
        var text = "\uFEFF첫 줄 \r\n\r\n  둘째 줄\t끝\r\n";
        var read = FileReaders.For("a.txt").Read(Encoding.UTF8.GetBytes(text));

        Assert.Equal(text[1..], read.Text);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("a.txt").Read([0x50, 0, 0x4B, 1]).Reason);
        Assert.Equal("가나", FileReaders.For("a.txt").Read([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("가나")]).Text);
    }

    [Fact]
    public void Markdown_loses_its_marks_and_keeps_its_words()
    {
        var read = FileReaders.For("a.md").Read("""
            ---
            title: 점검표
            ---
            # 점검 *순서*

            1. 전원을 끈다
            2. **덮개**를 연다 [그림](a.png)
               - 나사 `M4` 넷

            <!-- 보이지 않는 말 --> 뒤의 말

            | 항목 | 값 |
            |---|---|
            | 압력 | 3 \| 4 |

            ![그림 설명](b.png)

                x = a*b*c
            """u8.ToArray());

        Assert.Equal(["title: 점검표", "점검 순서", "1. 전원을 끈다", "2. 덮개를 연다 그림", "나사 M4 넷", "뒤의 말", "항목 | 값", "압력 | 3 | 4", "그림 설명", "x = a*b*c"], read.Blocks.Select(b => read.Text[b.Start..b.End]));
    }

    [Fact]
    public void Readers_stay_behind_the_package_that_has_them()
    {
        string[] libraries = ["Unpdf.Net", "Undoc.Net", "Unhwp.Net", "Markdig"];
        Assert.DoesNotContain(typeof(LocalInstance).Assembly.GetReferencedAssemblies(), a => libraries.Contains(a.Name));

        foreach (var type in typeof(DocentFiles).Assembly.GetExportedTypes())
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Assert.All(Types(member), t => Assert.True(t.Assembly == typeof(object).Assembly || t.Assembly.GetName().Name!.StartsWith("Docent", StringComparison.Ordinal) || t.Assembly.GetName().Name!.StartsWith("System", StringComparison.Ordinal), $"{type.Name}.{member.Name} shows {t}"));
    }

    private static IEnumerable<Type> Types(MemberInfo member) => member switch
    {
        MethodInfo m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType),
        ConstructorInfo c => c.GetParameters().Select(p => p.ParameterType),
        PropertyInfo p => [p.PropertyType],
        _ => [],
    };

    private static Extraction Read(string path) => FileReaders.For(path).Read(File.ReadAllBytes(path));
}
