#!/usr/bin/env python3
"""Makes the sample documents from their manuscripts. Only needed to change them: the results are in the repository.

Needs Google Chrome with the Nanum Gothic font (SIL OFL) for the PDF files, LibreOffice for the files of Office 97,
and the package python-pptx for the slides. The programs are named by the variables CHROME and SOFFICE.
A manuscript is plain text: '#' starts a heading, '| a | b |' is a table row, '[page]' starts a page. What remains
after taking those marks away must come out of the document character by character.
"""
import datetime, hashlib, html, os, pathlib, shutil, struct, subprocess, sys, tempfile, zipfile, zlib

HERE = pathlib.Path(__file__).resolve().parent
GOOD, BAD, SCANNED, SHEETS, SLIDES = HERE / "readable", HERE / "unreadable", HERE / "pictures", HERE / "sheets", HERE / "slides"
CHROME = os.environ.get("CHROME", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
SOFFICE = os.environ.get("SOFFICE", "soffice")
OLD = (2020, 1, 1, 0, 0, 0)


def blocks(name):
    """(kind, value): h1-h3, p, page, or table with its rows."""
    result = []
    for line in (HERE / "manuscripts" / f"{name}.txt").read_text("utf-8").splitlines():
        if line.startswith("#"):
            marks, text = line.split(" ", 1)
            result.append((f"h{len(marks)}", text))
        elif line.startswith("|"):
            row = [cell.strip() for cell in line.strip("|").split("|")]
            if result[-1][0] == "table":
                result[-1][1].append(row)
            else:
                result.append(("table", [row]))
        elif line == "[page]":
            result.append(("page", None))
        elif line:
            result.append(("p", line))
    return result


def package(path, parts, stored=()):
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as z:
        for name, data in parts:
            info = zipfile.ZipInfo(name, OLD)
            info.compress_type = zipfile.ZIP_STORED if name in stored else zipfile.ZIP_DEFLATED
            z.writestr(info, data)


# ---- Word

W = 'xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"'
HEAD = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n'


def docx_parts(body):
    types = (HEAD + '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
             '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
             '<Default Extension="xml" ContentType="application/xml"/>'
             '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>'
             '<Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/></Types>')
    rel = (HEAD + '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" '
           'Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/%s" Target="%s"/></Relationships>')
    styles = HEAD + f"<w:styles {W}>" + "".join(
        f'<w:style w:type="paragraph" w:styleId="Heading{n}"><w:name w:val="heading {n}"/><w:pPr><w:outlineLvl w:val="{n - 1}"/></w:pPr>'
        f'<w:rPr><w:b/><w:sz w:val="{36 - 4 * n}"/></w:rPr></w:style>' for n in (1, 2, 3)) + "</w:styles>"
    document = HEAD + f"<w:document {W}><w:body>{body}<w:sectPr/></w:body></w:document>"
    return [("[Content_Types].xml", types), ("_rels/.rels", rel % ("officeDocument", "word/document.xml")),
            ("word/_rels/document.xml.rels", rel % ("styles", "styles.xml")), ("word/styles.xml", styles), ("word/document.xml", document)]


def docx_body(content):
    def p(text, style=""):
        # Words change formatting in the middle of a sentence, so a sentence is several runs.
        half = len(text) // 2
        runs = "".join(f'<w:r><w:rPr>{bold}</w:rPr><w:t xml:space="preserve">{html.escape(part, False)}</w:t></w:r>' for part, bold in ((text[:half], ""), (text[half:], "<w:b/>")))
        return f"<w:p>{style}{runs}</w:p>"

    out = ""
    for kind, value in content:
        if kind == "table":
            rows = "".join("<w:tr>" + "".join(f"<w:tc>{p(cell)}</w:tc>" for cell in row) + "</w:tr>" for row in value)
            out += f"<w:tbl>{rows}</w:tbl>"
        elif kind != "page":
            out += p(value, f'<w:pPr><w:pStyle w:val="Heading{kind[1]}"/></w:pPr>' if kind[0] == "h" else "")
    return out


# ---- Hangul (HWPX)

def hwpx(path, content):
    ns = 'xmlns:hp="http://www.hancom.co.kr/hwpml/2011/paragraph" xmlns:hs="http://www.hancom.co.kr/hwpml/2011/section" xmlns:hh="http://www.hancom.co.kr/hwpml/2011/head" xmlns:hc="http://www.hancom.co.kr/hwpml/2011/core"'

    def p(text, style=0):
        return f'<hp:p id="0" paraPrIDRef="{style}" styleIDRef="{style}" pageBreak="0" columnBreak="0" merged="0"><hp:run charPrIDRef="0"><hp:t>{html.escape(text, False)}</hp:t></hp:run></hp:p>'

    body = ""
    for kind, value in content:
        if kind == "table":
            rows = "".join("<hp:tr>" + "".join(
                f'<hp:tc><hp:subList>{p(cell)}</hp:subList><hp:cellAddr colAddr="{c}" rowAddr="{r}"/><hp:cellSpan colSpan="1" rowSpan="1"/></hp:tc>'
                for c, cell in enumerate(row)) + "</hp:tr>" for r, row in enumerate(value))
            body += f'<hp:p id="0" paraPrIDRef="0" styleIDRef="0"><hp:run charPrIDRef="0"><hp:tbl rowCnt="{len(value)}" colCnt="{len(value[0])}">{rows}</hp:tbl></hp:run></hp:p>'
        else:
            body += p(value, int(kind[1]) if kind[0] == "h" else 0)
    styles = "".join(f'<hh:style id="{n}" type="PARA" name="{"바탕글" if n == 0 else f"개요 {n}"}" engName="{"Normal" if n == 0 else f"Outline {n}"}" paraPrIDRef="{n}" charPrIDRef="0" nextStyleIDRef="{n}" langID="1042" lockForm="0"/>' for n in range(4))
    paragraphs = "".join(f'<hh:paraPr id="{n}"><hh:align horizontal="JUSTIFY" vertical="BASELINE"/><hh:heading type="{"NONE" if n == 0 else "OUTLINE"}" idRef="0" level="{max(n - 1, 0)}"/></hh:paraPr>' for n in range(4))
    header = (HEAD + f'<hh:head {ns} version="1.4" secCnt="1"><hh:refList><hh:charProperties itemCnt="1"><hh:charPr id="0" height="1000" textColor="#000000"/></hh:charProperties>'
              f'<hh:paraProperties itemCnt="4">{paragraphs}</hh:paraProperties><hh:styles itemCnt="4">{styles}</hh:styles></hh:refList></hh:head>')
    manifest = (HEAD + '<opf:package xmlns:opf="http://www.idpf.org/2007/opf/" version="" unique-identifier="" id=""><opf:metadata><opf:title/></opf:metadata><opf:manifest>'
                '<opf:item id="header" href="Contents/header.xml" media-type="application/xml"/><opf:item id="section0" href="Contents/section0.xml" media-type="application/xml"/>'
                '</opf:manifest><opf:spine><opf:itemref idref="header" linear="yes"/><opf:itemref idref="section0" linear="yes"/></opf:spine></opf:package>')
    container = HEAD + '<ocf:container xmlns:ocf="urn:oasis:names:tc:opendocument:xmlns:container"><ocf:rootfiles><ocf:rootfile full-path="Contents/content.hpf" media-type="application/hwpml-package+xml"/></ocf:rootfiles></ocf:container>'
    version = HEAD + '<hv:HCFVersion xmlns:hv="http://www.hancom.co.kr/hwpml/2011/version" tagetApplication="WORDPROCESSOR" major="5" minor="1" micro="0" buildNumber="1" xmlVersion="1.4"/>'
    package(path, [("mimetype", "application/hwp+zip"), ("version.xml", version), ("META-INF/container.xml", container), ("Contents/content.hpf", manifest),
                   ("Contents/header.xml", header), ("Contents/section0.xml", HEAD + f"<hs:sec {ns}>{body}</hs:sec>")], stored=("mimetype",))


# ---- PDF and Word 97, made by other programs

def page_html(content):
    out, style = "", ""
    for kind, value in content:
        if kind == "page":
            style = ' style="break-before:page"'
            continue
        if kind == "table":
            out += f"<table{style}>" + "".join("<tr>" + "".join(f"<td>{html.escape(c)}</td>" for c in row) + "</tr>" for row in value) + "</table>"
        else:
            out += f"<{kind}{style}>{html.escape(value)}</{kind}>"
        style = ""
    css = "@page{size:A4;margin:25mm}body{font-family:'Nanum Gothic';font-size:12pt;line-height:1.7}"
    return f'<!doctype html><html lang="ko"><meta charset="utf-8"><title>{html.escape(content[0][1])}</title><style>{css}</style><body>{out}</body></html>'


def run(*command):
    subprocess.run(command, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def pdf(path, content):
    with tempfile.TemporaryDirectory() as t:
        source = pathlib.Path(t, "in.html")
        source.write_text(page_html(content), "utf-8")
        run(CHROME, "--headless", "--disable-gpu", "--no-pdf-header-footer", f"--user-data-dir={t}/profile", f"--print-to-pdf={path}", source.as_uri())


def over_pages(path):
    def row(*cells, tag="td"):
        return "<tr>" + "".join(f"<{tag}>{c}</{tag}>" for c in cells) + "</tr>"

    head = "<thead>" + row("구역", "설비", "주기", tag="th") + "</thead>"
    rows = [("포장실", "저울", "매일"), ("포장실", "띠 묶음기", "매주")] + [("가열실", f"가마 {n}", "매일" if n != 11 else "") for n in range(1, 21)]
    zones = {0: 2, 2: 20}
    body = "".join(row(*r[1:]).replace("<tr>", f"<tr><td rowspan={zones[n]}>{r[0]}</td>" if n in zones else "<tr>") for n, r in enumerate(rows))
    css = "@page{size:A5;margin:18mm}body{font:11pt/1.5 'NanumGothic','Nanum Gothic'}table{border-collapse:collapse;width:100%;table-layout:fixed}td,th{border:1px solid #000;padding:5px 8px;text-align:left;vertical-align:top}"
    other = f"<p style='break-before:page'>아래는 창고의 표이다.</p><table>{head}<tbody>{row('', '사다리', '매달')}{row('창고', '수레', '')}</tbody></table>"
    with tempfile.TemporaryDirectory() as t:
        source = pathlib.Path(t, "in.html")
        source.write_text(f'<!doctype html><html lang="ko"><meta charset="utf-8"><title>점검 주기</title><style>{css}</style><body><table>{head}<tbody>{body}</tbody></table>{other}</body></html>', "utf-8")
        run(CHROME, "--headless", "--disable-gpu", "--no-pdf-header-footer", f"--user-data-dir={t}/profile", f"--print-to-pdf={path}", source.as_uri())


def scanned_pdf(path, content, pages):
    """A PDF file whose pages with these numbers are pictures of their text, as a scanner makes them."""
    split = [[]]
    for block in content:
        split.append([]) if block[0] == "page" else split[-1].append(block)
    with tempfile.TemporaryDirectory() as t:
        body = ""
        for number, page in enumerate(split, 1):
            source, picture = pathlib.Path(t, f"{number}.html"), pathlib.Path(t, f"{number}.png")
            inner = page_html(page).split("<body>")[1].split("</body>")[0]
            if number in pages:
                source.write_text(page_html(page).replace("<body>", '<body style="margin:94px;background:#f6f4ee;color:#222;word-break:keep-all">').replace("<td>", '<td style="border:1px solid #555;padding:4px 24px">'), "utf-8")
                run(CHROME, "--headless", "--disable-gpu", "--hide-scrollbars", "--force-device-scale-factor=2", "--window-size=794,1123", f"--user-data-dir={t}/profile", f"--screenshot={picture}", source.as_uri())
                inner = f'<img src="{picture.as_uri()}" style="width:210mm;height:296mm">'
            body += f'<section class="{"scan" if number in pages else "text"}">{inner}</section>'
        css = "@page{size:A4;margin:0}body{margin:0;font-family:'Nanum Gothic';font-size:12pt;line-height:1.7}section{box-sizing:border-box;width:210mm;height:296mm;break-after:page;overflow:hidden}section:last-child{break-after:auto}.text{padding:25mm;word-break:keep-all}img{display:block}"
        source = pathlib.Path(t, "in.html")
        source.write_text(f'<!doctype html><html lang="ko"><meta charset="utf-8"><title>{path.stem}</title><style>{css}</style><body>{body}</body></html>', "utf-8")
        run(CHROME, "--headless", "--disable-gpu", "--no-pdf-header-footer", "--allow-file-access-from-files", f"--user-data-dir={t}/profile", f"--print-to-pdf={path}", source.as_uri())


def doc(path, content):
    with tempfile.TemporaryDirectory() as t:
        source = pathlib.Path(t, f"{path.stem}.docx")
        package(source, docx_parts(docx_body(content)))
        run(SOFFICE, "--headless", "--convert-to", "doc", "--outdir", str(path.parent), str(source))


# ---- PDF files nobody can read, written by hand

PAD = bytes.fromhex("28BF4E5E4E758A4164004E56FFFA01082E2E00B6D0683E802F0CA9FE6453697A")


def rc4(key, data):
    s, j, out = list(range(256)), 0, bytearray()
    for i in range(256):
        j = (j + s[i] + key[i % len(key)]) % 256
        s[i], s[j] = s[j], s[i]
    i = j = 0
    for b in data:
        i = (i + 1) % 256
        j = (j + s[i]) % 256
        s[i], s[j] = s[j], s[i]
        out.append(b ^ s[(s[i] + s[j]) % 256])
    return bytes(out)


def raw_pdf(path, pages, password=None):
    """pages: bytes drawn in Helvetica, None for a page that is one picture, or (bytes, height) for such a page with text typed over it."""
    ident, objects = hashlib.md5(b"docent sample").digest(), {1: b"<< /Type /Catalog /Pages 2 0 R >>", 3: b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"}
    key = None
    if password is not None:
        padded, flags = (password + PAD)[:32], struct.pack("<i", -4)
        owner = rc4(hashlib.md5(padded).digest()[:5], padded)
        key = hashlib.md5(padded + owner + flags + ident).digest()[:5]

    def stream(number, data, extra=b""):
        if key:
            data = rc4(hashlib.md5(key + struct.pack("<I", number)[:3] + b"\0\0").digest()[:10], data)
        return b"<< /Length %d %s>>\nstream\n%s\nendstream" % (len(data), extra, data)

    kids, number = [], 4
    for text in pages:
        kids.append(b"%d 0 R" % number)
        if text is None or isinstance(text, tuple):
            resources = b"/XObject << /Im0 %d 0 R >> /Font << /F1 3 0 R >>" % (number + 2) if text else b"/XObject << /Im0 %d 0 R >>" % (number + 2)
            drawing = b"q 612 0 0 792 0 0 cm /Im0 Do Q"
            if text:
                drawing += b" BT /F1 10 Tf 288 %d Td (" % text[1] + text[0] + b") Tj ET"
            picture = zlib.compress(bytes((x * y) % 200 + 40 for y in range(200) for x in range(160)))
            objects[number + 2] = stream(number + 2, picture, b"/Type /XObject /Subtype /Image /Width 160 /Height 200 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode ")
        else:
            resources = b"/Font << /F1 3 0 R >>"
            drawing = b"BT /F1 12 Tf 72 720 Td (" + text + b") Tj ET"
        objects[number] = b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents %d 0 R /Resources << %s >> >>" % (number + 1, resources)
        objects[number + 1] = stream(number + 1, drawing)
        number += 3
    objects[2] = b"<< /Type /Pages /Kids [%s] /Count %d >>" % (b" ".join(kids), len(pages))
    trailer = b""
    if key:
        objects[number] = b"<< /Filter /Standard /V 1 /R 2 /O <%s> /U <%s> /P -4 >>" % (owner.hex().encode(), rc4(key, PAD).hex().encode())
        trailer = b"/Encrypt %d 0 R /ID [<%s> <%s>] " % (number, ident.hex().encode(), ident.hex().encode())
    out, at = b"%PDF-1.4\n", {}
    for n in sorted(objects):
        at[n] = len(out)
        out += b"%d 0 obj\n%s\nendobj\n" % (n, objects[n])
    last = max(objects) + 1
    table = b"".join(b"%010d 00000 n \n" % at[n] if n in at else b"0000000000 00000 f \n" for n in range(1, last))
    path.write_bytes(out + b"xref\n0 %d\n0000000000 65535 f \n" % last + table + b"trailer << /Size %d /Root 1 0 R %s>>\nstartxref\n%d\n%%%%EOF\n" % (last, trailer, len(out)))


# ---- Excel

S = 'xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"'
# The formats of the cells by name: how the number is shown is not how it is stored.
FORMATS = {"date": (1, "yyyy-mm-dd"), "percent": (2, "0.0%"), "money": (3, "#,##0")}


def xlsx(path, sheets):
    """Each sheet: its name, whether it is hidden, its rows {number: {column letter: value}}, merged ranges and comments {cell: text}.
    A value is a text, a number, or (what is stored, format) with a formula as a third."""
    office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
    names, kinds, links, parts = "", "", "", []
    for n, (name, hidden, rows, merged, comments) in enumerate(sheets, 1):
        data = ""
        for number, row in rows.items():
            cells = ""
            for column, value in row.items():
                at, value = f"{column}{number}", value if isinstance(value, tuple) else (value, None)
                style = f' s="{FORMATS[value[1]][0]}"' if value[1] else ""
                if isinstance(value[0], str):
                    cells += f'<c r="{at}"{style} t="inlineStr"><is><t>{html.escape(value[0], False)}</t></is></c>'
                else:
                    cells += f'<c r="{at}"{style}>{f"<f>{value[2]}</f>" if len(value) > 2 else ""}<v>{value[0]}</v></c>'
            data += f'<row r="{number}">{cells}</row>'
        joined = f'<mergeCells count="{len(merged)}">{"".join(f"<mergeCell ref={chr(34)}{m}{chr(34)}/>" for m in merged)}</mergeCells>' if merged else ""
        parts.append((f"xl/worksheets/sheet{n}.xml", HEAD + f"<worksheet {S}><sheetData>{data}</sheetData>{joined}</worksheet>"))
        if comments:
            said = "".join(f'<comment ref="{at}" authorId="0"><text><t>{html.escape(text, False)}</t></text></comment>' for at, text in comments.items())
            parts.append((f"xl/comments{n}.xml", HEAD + f"<comments {S}><authors><author>-</author></authors><commentList>{said}</commentList></comments>"))
            parts.append((f"xl/worksheets/_rels/sheet{n}.xml.rels", HEAD + '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                          f'<Relationship Id="rId1" Type="{office}/comments" Target="../comments{n}.xml"/></Relationships>'))
            kinds += f'<Override PartName="/xl/comments{n}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.comments+xml"/>'
        kinds += f'<Override PartName="/xl/worksheets/sheet{n}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'
        names += f'<sheet name="{name}" sheetId="{n}"{" state=" + chr(34) + "hidden" + chr(34) if hidden else ""} r:id="rId{n}"/>'
        links += f'<Relationship Id="rId{n}" Type="{office}/worksheet" Target="worksheets/sheet{n}.xml"/>'
    styles = (HEAD + f'<styleSheet {S}><numFmts count="{len(FORMATS)}">' + "".join(f'<numFmt numFmtId="{170 + i}" formatCode="{code}"/>' for i, code in FORMATS.values())
              + '</numFmts><fonts count="1"><font><sz val="11"/><name val="NanumGothic"/></font></fonts><fills count="1"><fill><patternFill patternType="none"/></fill></fills><borders count="1"><border/></borders>'
              '<cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="4"><xf numFmtId="0"/>' + "".join(f'<xf numFmtId="{170 + i}" applyNumberFormat="1"/>' for i, _ in FORMATS.values()) + "</cellXfs></styleSheet>")
    package(path, [
        ("[Content_Types].xml", HEAD + '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
         '<Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>'
         f'<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>{kinds}</Types>'),
        ("_rels/.rels", HEAD + f'<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{office}/officeDocument" Target="xl/workbook.xml"/></Relationships>'),
        ("xl/workbook.xml", HEAD + f'<workbook {S} xmlns:r="{office}"><sheets>{names}</sheets></workbook>'),
        ("xl/_rels/workbook.xml.rels", HEAD + f'<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{links}<Relationship Id="rId99" Type="{office}/styles" Target="styles.xml"/></Relationships>'),
        ("xl/styles.xml", styles), *parts])


def valves():
    """A list as offices keep them: a title over all columns, an empty row, headers, groups in merged cells, a comment, a sum, and a hidden sheet."""
    day = lambda n: (46023 + n, "date")  # 2026-01-01 and later
    checks = {1: {"A": "2026년 밸브 점검표"}, 3: dict(zip("ABCDEF", ("구역", "밸브", "점검 횟수", "완료율", "다음 점검일", "담당")))}
    people = ("정비 1팀", "정비 2팀", "설비 관리팀")
    for i in range(24):
        row = {"B": f"V-{11 + i}", "C": 4 + i * 7 % 9, "D": ((40 + i * 13 % 60) / 100, "percent"), "E": day(75 + i * 11), "F": people[i * 5 % 3]}
        checks[4 + i] = {**({"A": f"{'가나다라'[i // 6]}동"} if i % 6 == 0 else {}), **row}
    checks[29] = {"B": "합계", "C": (sum(checks[r]["C"] for r in range(4, 28)), None, "SUM(C4:C27)")}
    spares = {1: dict(zip("ABCD", ("품목", "규격", "재고", "단가"))), 2: {"A": "개스킷", "B": "50A 흑연", "C": 120, "D": (3500, "money")}, 3: {"A": "볼트", "B": "M16 x 70", "C": 860, "D": (1200, "money")},
              4: {"A": "밸브 시트", "B": "PTFE", "C": 14, "D": (48000, "money")}}
    costs = {1: {"A": "항목", "B": "원가"}, 2: {"A": "외주 점검비", "B": (7310000, "money")}}
    return [("점검표", False, checks, ["A1:F1"] + [f"A{4 + 6 * g}:A{9 + 6 * g}" for g in range(4)], {"B6": "핸들이 뻑뻑하니 다음에는 윤활제를 챙긴다."}), ("예비품", False, spares, [], {}), ("원가", True, costs, [], {})]


def old(path, source):
    """The format of Office 97, by LibreOffice, from the new one."""
    with tempfile.TemporaryDirectory() as work:
        subprocess.run([SOFFICE, "--headless", "--convert-to", path.suffix[1:], "--outdir", work, source], check=True, capture_output=True)
        shutil.move(pathlib.Path(work) / (source.stem + path.suffix), path)


# ---- PowerPoint

def slides(path):
    """Six slides: a title; a table and a box; steps with a note; a hidden one; one that is only a picture; grouped boxes."""
    from pptx import Presentation
    from pptx.util import Inches
    show = Presentation()
    titled, bulleted, bare, empty = (show.slide_layouts[i] for i in (0, 1, 5, 6))

    def box(shapes, x, y, text):
        shapes.add_textbox(Inches(x), Inches(y), Inches(4), Inches(0.8)).text_frame.text = text

    slide = show.slides.add_slide(titled)
    slide.shapes.title.text, slide.placeholders[1].text = "경화 공정 교육", "2026년 신입 과정"

    slide = show.slides.add_slide(bare)
    slide.shapes.title.text = "경화 조건"
    table = slide.shapes.add_table(4, 3, Inches(1), Inches(1.8), Inches(8), Inches(2.4)).table
    for r, row in enumerate((("품번", "온도", "시간"), ("C-210", "165 ℃", "22분"), ("C-305", "172 ℃", "18분"), ("C-440", "158 ℃", "31분"))):
        for c, value in enumerate(row):
            table.cell(r, c).text = value
    box(slide.shapes, 1, 5, "온도는 금형 가운데에서 잰다.")

    slide = show.slides.add_slide(bulleted)
    slide.shapes.title.text = "작업 순서"
    frame = slide.placeholders[1].text_frame
    frame.text = "배기 밸브 V-13 을 연다."
    for step in ("금형을 예열한다.", "이형제를 고르게 뿌린다."):
        frame.add_paragraph().text = step
    slide.notes_slide.notes_text_frame.text = "V-13 은 정비 1팀이 맡는다고 다시 말한다."

    slide = show.slides.add_slide(bulleted)
    slide.shapes.title.text, slide.placeholders[1].text = "교육 예산", "강사료는 420만 원이다."
    slide._element.set("show", "0")

    slide = show.slides.add_slide(empty)
    with tempfile.TemporaryDirectory() as t:
        source, picture = pathlib.Path(t, "in.html"), pathlib.Path(t, "in.png")
        words = "<h1>비상 정지</h1><p>경보가 울리면 붉은 단추를 누른다.</p><p>다시 켜기 전에 압력을 0.2 MPa 아래로 낮춘다.</p>"
        source.write_text(f'<!doctype html><meta charset="utf-8"><body style="margin:60px;background:#fff8e8;font:34px/1.8 Nanum Gothic;word-break:keep-all">{words}', "utf-8")
        run(CHROME, "--headless", "--disable-gpu", "--hide-scrollbars", "--window-size=1200,900", f"--user-data-dir={t}/profile", f"--screenshot={picture}", source.as_uri())
        shape = slide.shapes.add_picture(str(picture), 0, 0, show.slide_width)
    # What PowerPoint writes by itself when it guesses what a picture shows.
    shape._element.nvPicPr.cNvPr.set("descr", "텍스트이(가) 표시된 사진\n\n자동 생성된 설명")

    slide = show.slides.add_slide(bare)
    slide.shapes.title.text = "마무리"
    group = slide.shapes.add_group_shape()
    box(group.shapes, 1, 2, "배기 밸브를 잠근다.")
    box(group.shapes, 5, 2, "열쇠는 관리실에 돌려준다.")

    about = show.core_properties
    about.author = about.last_modified_by = about.comments = ""
    about.title, about.created, about.modified = "경화 공정 교육", datetime.datetime(2026, 1, 2), datetime.datetime(2026, 1, 2)
    show.save(path)


def markdown(content):
    out = ""
    for kind, value in content:
        if kind == "table":
            rows = ["| " + " | ".join(row) + " |" for row in value]
            out += "\n".join([rows[0], "|" + "---|" * len(value[0]), *rows[1:]]) + "\n\n"
        elif kind[0] == "h":
            out += "#" * int(kind[1]) + " " + value + "\n\n"
        else:
            out += value.replace("x*y", "x\\*y").replace("안전모와 안전화", "**안전모**와 *안전화*") + "\n\n"
    return out + "![보호구 그림](gear.png)\n\n<!-- 다음 개정 때 그림을 바꾼다 -->\n"


def main():
    for folder in (GOOD, BAD, SCANNED, SHEETS, SLIDES):
        shutil.rmtree(folder, ignore_errors=True)
    for folder in (GOOD / "공정", GOOD / "인사", GOOD / "안전", BAD, SCANNED, SHEETS, SLIDES):
        folder.mkdir(parents=True)
    package(GOOD / "공정/mold-check.docx", docx_parts(docx_body(blocks("mold-check"))))
    pdf(GOOD / "공정/oven-manual.pdf", blocks("oven-manual"))
    hwpx(GOOD / "인사/leave-rule.hwpx", blocks("leave-rule"))
    doc(GOOD / "인사/travel-cost.doc", blocks("travel-cost"))
    (GOOD / "안전/protective-gear.md").write_text(markdown(blocks("protective-gear")), "utf-8")
    (GOOD / "parking-notice.txt").write_bytes((HERE / "manuscripts/parking-notice.txt").read_bytes())
    (GOOD / "old-notice.txt").write_bytes((HERE / "manuscripts/old-notice.txt").read_text("utf-8").replace("\n", "\r\n").encode("cp949"))

    scanned_pdf(SCANNED / "inspection-scan.pdf", blocks("inspection-scan"), {1, 2, 3})
    scanned_pdf(SCANNED / "line-manual.pdf", blocks("line-manual"), {2})
    xlsx(SHEETS / "valves-2026.xlsx", valves())
    old(SHEETS / "valves-2026.xls", SHEETS / "valves-2026.xlsx")

    slides(SLIDES / "curing-training.pptx")
    old(SLIDES / "curing-training.ppt", SLIDES / "curing-training.pptx")

    # Lists and broken lines, of which PDF readers do not tell everything yet. For the tests only.
    pdf(HERE.parents[1] / "tests/Docent.Tests/documents/work-steps.pdf", blocks("work-steps"))

    # A table on three pages: a merged cell reaches over to the second, and the third holds another table with the same columns after a line of its own.
    over_pages(HERE.parents[1] / "tests/Docent.Tests/documents/table-over-pages.pdf")

    # Scanned pages with a page number or a running head typed by the scanner; the third has a sentence of its own.
    raw_pdf(HERE.parents[1] / "tests/Docent.Tests/documents/numbered-scan.pdf", [(b"- 1 -", 50), (b"Pump manual, page 2 of 3", 750), (b"Oven 3 is checked every Monday.", 400)])

    raw_pdf(BAD / "line-scan.pdf", [None, None])
    raw_pdf(BAD / "half-scanned.pdf", [b"The pump valve is inspected every Monday.", None, b"Replace the gasket after 2000 hours."])
    raw_pdf(BAD / "contract.pdf", [b"This contract is secret."], password=b"open-sesame")
    whole = (GOOD / "공정/mold-check.docx").read_bytes()
    (BAD / "old-report.docx").write_bytes(whole[:len(whole) // 2])
    (BAD / "price-list.html").write_text('<!DOCTYPE html>\n<html lang="ko"><head><meta charset="utf-8"><title>단가표</title></head><body><p>개스킷 3,500원</p></body></html>\n', "utf-8")
    (BAD / "empty.txt").write_bytes(b"")
    package(BAD / "blank.docx", docx_parts("<w:p/>"))


if __name__ == "__main__":
    sys.exit(main())
