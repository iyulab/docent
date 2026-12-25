#!/usr/bin/env python3
"""Makes the sample documents from their manuscripts. Only needed to change them: the results are in the repository.

Needs Google Chrome with the Nanum Gothic font (SIL OFL) for the PDF file and LibreOffice for the Word 97 file. Their
programs are named by the variables CHROME and SOFFICE.
A manuscript is plain text: '#' starts a heading, '| a | b |' is a table row, '[page]' starts a page. What remains
after taking those marks away must come out of the document character by character.
"""
import hashlib, html, os, pathlib, shutil, struct, subprocess, sys, tempfile, zipfile, zlib

HERE = pathlib.Path(__file__).resolve().parent
GOOD, BAD, SCANNED = HERE / "readable", HERE / "unreadable", HERE / "pictures"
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
    for folder in (GOOD, BAD, SCANNED):
        shutil.rmtree(folder, ignore_errors=True)
    for folder in (GOOD / "공정", GOOD / "인사", GOOD / "안전", BAD, SCANNED):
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

    # Lists and broken lines, of which PDF readers do not tell everything yet. For the tests only.
    pdf(HERE.parents[1] / "tests/Docent.Tests/documents/work-steps.pdf", blocks("work-steps"))

    # Scanned pages with a page number or a running head typed by the scanner; the third has a sentence of its own.
    raw_pdf(HERE.parents[1] / "tests/Docent.Tests/documents/numbered-scan.pdf", [(b"- 1 -", 50), (b"Pump manual, page 2 of 3", 750), (b"Oven 3 is checked every Monday.", 400)])

    raw_pdf(BAD / "line-scan.pdf", [None, None])
    raw_pdf(BAD / "half-scanned.pdf", [b"The pump valve is inspected every Monday.", None, b"Replace the gasket after 2000 hours."])
    raw_pdf(BAD / "contract.pdf", [b"This contract is secret."], password=b"open-sesame")
    whole = (GOOD / "공정/mold-check.docx").read_bytes()
    (BAD / "old-report.docx").write_bytes(whole[:len(whole) // 2])
    package(BAD / "price-list.xlsx", [("[Content_Types].xml", HEAD + '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>')])
    (BAD / "empty.txt").write_bytes(b"")
    package(BAD / "blank.docx", docx_parts("<w:p/>"))


if __name__ == "__main__":
    sys.exit(main())
