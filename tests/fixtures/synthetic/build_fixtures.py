"""生成并自检独立验收输入。Python 3.10+，只使用标准库。"""

import argparse
import base64
import csv
import hashlib
import json
import re
import struct
import unicodedata
import xml.etree.ElementTree as ET
import zipfile
import zlib
from pathlib import Path
from uuid import NAMESPACE_URL, uuid5
from xml.sax.saxutils import escape


HERE = Path(__file__).resolve().parent
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
TABLE_COLUMNS = (
    "type", "stem", "chapterPath", "options", "answer", "explanation",
    "stemMedia", "explanationMedia",
)
NS_REL = "http://schemas.openxmlformats.org/package/2006/relationships"
NS_DOC_REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
NS_SHEET = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
NS_WORD = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
WIDTH, HEIGHT = 96, 56
COLORS = {
    "paper": (248, 249, 252), "orange": (227, 113, 37),
    "blue": (31, 90, 198), "frame": (197, 140, 0), "purple": (136, 56, 164),
}
TEXT_LINES = [
    "# Message records",
    "[single] 1. The contact number is 17. Select the contact number.",
    "A. 71",
    "B. 11",
    "C. 17",
    "D. 77",
    "Answer: C",
    "Explanation: The agreed contact number is 17.",
    "",
    "## Review",
    "[multiple] 2. The header requires the sender and send time.",
    "A. Sender",
    "B. Font",
    "C. Paper weight",
    "D. Send time",
    "Answer: A,D",
    "Explanation: Both required fields belong in the header.",
]
BAD_TEXT = [
    "",
    "[single] 3. This block has no answer.",
    "A. Morning",
    "B. Evening",
]


def compact_json(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def stable_id(key):
    return str(uuid5(NAMESPACE_URL, f"local-quiz-qa.synthetic.v1/{key}"))


def png_chunk(name, value):
    return (struct.pack(">I", len(value)) + name + value
            + struct.pack(">I", zlib.crc32(name + value)))


def fixture_pixel(x, y, image):
    if image == "replacement":
        if (x - 48) ** 2 + (y - 28) ** 2 <= 14 ** 2:
            return COLORS["purple"]
    else:
        if 15 <= y <= 41 and abs(x - 24) * 2 <= y - 15:
            return COLORS["orange"]
        if 57 <= x < 83 and 15 <= y < 41:
            return COLORS["blue"]
        if image == "explanation" and 53 <= x < 87 and 11 <= y < 45:
            if x in (53, 54, 85, 86) or y in (11, 12, 43, 44):
                return COLORS["frame"]
    return COLORS["paper"]


def make_png(image):
    raw = b"".join(
        b"\0" + bytes(component for x in range(WIDTH)
                       for component in fixture_pixel(x, y, image))
        for y in range(HEIGHT)
    )
    header = struct.pack(">IIBBBBB", WIDTH, HEIGHT, 8, 2, 0, 0, 0)
    return (PNG_SIGNATURE + png_chunk(b"IHDR", header)
            + png_chunk(b"IDAT", zlib.compress(raw, 9)) + png_chunk(b"IEND", b""))


def write_package(path, parts):
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
        for name, body in parts.items():
            entry = zipfile.ZipInfo(name, (2026, 12, 8, 0, 0, 0))
            bundle.writestr(entry, body, compress_type=zipfile.ZIP_DEFLATED)


def content_types(parts):
    overrides = "".join(
        f'<Override PartName="/{name}" ContentType="{kind}"/>'
        for name, kind in parts.items()
    )
    return ('<?xml version="1.0" encoding="UTF-8"?>'
            '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
            '<Default Extension="xml" ContentType="application/xml"/>'
            f'{overrides}</Types>')


def rels(kind, target):
    return (f'<Relationships xmlns="{NS_REL}"><Relationship Id="rId1" '
            f'Type="{NS_DOC_REL}/{kind}" Target="{target}"/></Relationships>')


def make_xlsx(path, rows, formula=False):
    rendered_rows = []
    for row_no, row in enumerate(rows, 1):
        cells = []
        for col_no, value in enumerate(row):
            ref = f"{chr(65 + col_no)}{row_no}"
            if formula and ref == "B2":
                cells.append(f'<c r="{ref}" t="str"><f>"cached stem"</f><v>cached stem</v></c>')
            else:
                cells.append(f'<c r="{ref}" t="inlineStr"><is><t xml:space="preserve">'
                             f'{escape(value)}</t></is></c>')
        rendered_rows.append(f'<row r="{row_no}">{"".join(cells)}</row>')

    write_package(path, {
        "[Content_Types].xml": content_types({
            "xl/workbook.xml": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml",
            "xl/worksheets/sheet1.xml": "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml",
        }),
        "_rels/.rels": rels("officeDocument", "xl/workbook.xml"),
        "xl/workbook.xml": (
            f'<workbook xmlns="{NS_SHEET}" xmlns:r="{NS_DOC_REL}"><sheets>'
            '<sheet name="Questions" sheetId="1" r:id="rId1"/></sheets></workbook>'
        ),
        "xl/_rels/workbook.xml.rels": rels("worksheet", "worksheets/sheet1.xml"),
        "xl/worksheets/sheet1.xml": (
            f'<worksheet xmlns="{NS_SHEET}"><sheetData>'
            f'{"".join(rendered_rows)}</sheetData></worksheet>'
        ),
    })


def make_docx(path, lines):
    paragraphs = "".join(
        f'<w:p><w:r><w:t xml:space="preserve">{escape(line)}</w:t></w:r></w:p>'
        if line else "<w:p/>"
        for line in lines
    )
    write_package(path, {
        "[Content_Types].xml": content_types({
            "word/document.xml": "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml",
        }),
        "_rels/.rels": rels("officeDocument", "word/document.xml"),
        "word/document.xml": f'<w:document xmlns:w="{NS_WORD}"><w:body>{paragraphs}</w:body></w:document>',
    })


def make_pdf(path, lines, with_blank_page=False):
    commands = ["BT /F1 11 Tf 14 TL 40 750 Td"]
    for line in lines:
        literal = line.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)")
        commands.append(f"({literal}) Tj T*")
    commands.append("ET")
    stream = "\n".join(commands).encode("ascii")
    children = "3 0 R 6 0 R" if with_blank_page else "3 0 R"
    objects = [
        b"<< /Type /Catalog /Pages 2 0 R >>",
        f"<< /Type /Pages /Kids [{children}] /Count {2 if with_blank_page else 1} >>".encode("ascii"),
        b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
        b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        b"<< /Length %d >>\nstream\n" % len(stream) + stream + b"\nendstream",
    ]
    if with_blank_page:
        objects.append(b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>")

    output = bytearray(b"%PDF-1.4\n%\xe2\xe3\xcf\xd3\n")
    offsets = [0]
    for index, body in enumerate(objects, 1):
        offsets.append(len(output))
        output += f"{index} 0 obj\n".encode("ascii") + body + b"\nendobj\n"
    xref = len(output)
    output += f"xref\n0 {len(offsets)}\n0000000000 65535 f \n".encode("ascii")
    output += b"".join(f"{offset:010d} 00000 n \n".encode("ascii") for offset in offsets[1:])
    output += f"trailer\n<< /Root 1 0 R /Size {len(offsets)} >>\nstartxref\n{xref}\n%%EOF\n".encode("ascii")
    path.write_bytes(output)


def get_options(question):
    return [{"id": key, "text": text} for key, text in question.get("options", [])]


def get_answer(question):
    if question["type"] in {"single", "multiple", "indefinite"}:
        return {"optionIds": question["answer"]}
    if question["type"] == "fill":
        return {"blanks": [
            {"id": blank["key"], "accepted": blank["accepted"]}
            for blank in question["blanks"]
        ]}
    return {"reference": question["reference"], "points": [
        {"id": point["key"], "text": point["text"]} for point in question["points"]
    ]}


def chapter_path(bank, key):
    chapters = {chapter["key"]: chapter for chapter in bank["chapters"]}
    path = []
    while key is not None:
        chapter = chapters[key]
        path.append(chapter["name"])
        key = chapter.get("parent")
    return list(reversed(path))


def table_rows(bank):
    rows = [list(TABLE_COLUMNS)]
    for question in bank["questions"]:
        path = chapter_path(bank, question["chapter"])
        media = [compact_json(question[key]) if key in question else ""
                 for key in ("stemMedia", "explanationMedia")]
        rows.append([
            question["type"], native_stem(question), compact_json(path) if path else "",
            compact_json(get_options(question)), compact_json(get_answer(question)),
            question["explanation"], *media,
        ])
    return rows


def write_csv(path, rows, encoding):
    with path.open("w", encoding=encoding, newline="") as handle:
        csv.writer(handle).writerows(rows)


def build(source):
    (HERE / "images").mkdir(exist_ok=True)
    for image in ("prompt", "explanation", "replacement"):
        (HERE / "images" / f"shape-{image}.png").write_bytes(make_png(image))
    for bank in source["banks"]:
        key = bank["key"].lower()
        rows = table_rows(bank)
        write_csv(HERE / f"{key}-questions.csv", rows, "utf-8-sig")
        make_xlsx(HERE / f"{key}-questions.xlsx", rows)
    write_csv(HERE / "b2-gb18030.csv", table_rows(source["banks"][1]), "gb18030")

    rows = table_rows(source["banks"][0])
    invalid = [rows[0] + ["qaUnused"], rows[2] + ["模拟未知列"]]
    bad = rows[1].copy()
    bad[4] = compact_json({"optionIds": ["Z"]})
    invalid.append(bad + ["无效选项 Z"])
    missing_image = rows[1].copy()
    missing_image[6] = compact_json([{"path": "images/absent.png", "alt": "缺图"}])
    invalid.append(missing_image + ["不存在的图片"])
    ambiguous_type = rows[3].copy()
    ambiguous_type[0] = "未知类型"
    invalid.append(ambiguous_type + ["未知类型"])
    write_csv(HERE / "invalid-rows.csv", invalid, "utf-8-sig")
    make_xlsx(HERE / "invalid-formula.xlsx", rows[:2], formula=True)

    (HERE / "text-sample.txt").write_text("\n".join(TEXT_LINES) + "\n", encoding="utf-8")
    (HERE / "text-with-error.txt").write_text("\n".join(TEXT_LINES + BAD_TEXT) + "\n", encoding="utf-8")
    make_docx(HERE / "text-sample.docx", TEXT_LINES)
    make_pdf(HERE / "text-sample.pdf", TEXT_LINES)
    make_pdf(HERE / "text-with-blank-page.pdf", TEXT_LINES, with_blank_page=True)


def native_stem(question):
    stem = question["stem"]
    for blank in question.get("blanks", []):
        stem = stem.replace("____", "{{" + blank["key"] + "}}", 1)
    assert "____" not in stem
    return stem


def native_bank(bank):
    assets = {}
    chapters = []
    chapter_orders = {}
    for chapter in bank["chapters"]:
        parent = chapter.get("parent")
        order = chapter_orders.get(parent, 0)
        chapters.append({"id": stable_id(chapter["key"]),
                         "parentId": stable_id(parent) if parent else None,
                         "title": chapter["name"], "order": order})
        chapter_orders[parent] = order + 1

    questions = []
    question_orders = {}
    for question in bank["questions"]:
        key = question["key"]
        chapter = question["chapter"]
        order = question_orders.get(chapter, 0)
        converted = {
            "id": stable_id(key), "revisionId": stable_id(f"{key}/revision/1"),
            "chapterId": stable_id(chapter) if chapter else None, "order": order,
            "type": question["type"], "stem": native_stem(question),
            "options": get_options(question), "answer": get_answer(question),
            "explanation": question["explanation"],
        }
        question_orders[chapter] = order + 1

        for field in ("stemMedia", "explanationMedia"):
            if field in question:
                references = []
                for media in question[field]:
                    data = (HERE / media["path"]).read_bytes()
                    digest = hashlib.sha256(data).hexdigest()
                    assets[digest] = {"id": digest, "mimeType": "image/png",
                                      "dataBase64": base64.b64encode(data).decode("ascii")}
                    references.append({"assetId": digest, "alt": media["alt"]})
                converted[field] = references
        questions.append(converted)
    return {
        "format": "local-quiz-bank", "schemaVersion": 1,
        "bank": {"id": stable_id(bank["key"]), "title": bank["name"],
                 "groupTitle": "独立验收演练"},
        "chapters": chapters, "questions": questions, "assets": list(assets.values()),
    }


def write_json(name, data):
    (HERE / name).write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n",
                            encoding="utf-8")


def chat_response(content):
    return {
        "id": "chatcmpl-synthetic-qa", "object": "chat.completion", "created": 0,
        "model": "qa-stub",
        "choices": [{"index": 0, "message": {"role": "assistant", "content": content},
                     "finish_reason": "stop"}],
    }


def build_native(source):
    for bank in source["banks"]:
        write_json(f"{bank['key'].lower()}.quizbank.json", native_bank(bank))
    broken = native_bank(source["banks"][0])
    broken["questions"][0]["answer"] = None
    write_json("invalid-answer.quizbank.json", broken)
    conflict = native_bank(source["banks"][0])
    conflict["questions"][0]["stem"] += "（冲突样本）"
    write_json("conflict-b1.quizbank.json", conflict)

    text_bank = {
        "key": "AI", "name": "Message drill",
        "chapters": [{"key": "AI1", "name": "Message records"},
                     {"key": "AI2", "parent": "AI1", "name": "Review"}],
        "questions": [
            {"key": "AIQ1", "chapter": "AI1", "type": "single",
             "stem": "The contact number is 17. Select the contact number.",
             "options": [["A", "71"], ["B", "11"], ["C", "17"], ["D", "77"]],
             "answer": ["C"], "explanation": "The agreed contact number is 17."},
            {"key": "AIQ2", "chapter": "AI2", "type": "multiple",
             "stem": "The header requires the sender and send time.",
             "options": [["A", "Sender"], ["B", "Font"], ["C", "Paper weight"], ["D", "Send time"]],
             "answer": ["A", "D"], "explanation": "Both required fields belong in the header."},
        ],
    }
    valid = native_bank(text_bank)
    write_json("ai-response-valid.json", chat_response(compact_json(valid)))
    valid["questions"][0]["answer"] = {"optionIds": ["Z"]}
    write_json("ai-response-invalid-answer.json", chat_response(compact_json(valid)))
    write_json("ai-response-invalid-json.json", chat_response("{ malformed"))


def read_csv(name, encoding):
    with (HERE / name).open(encoding=encoding, newline="") as handle:
        return list(csv.reader(handle))


def read_xlsx(name):
    with zipfile.ZipFile(HERE / name) as bundle:
        assert bundle.testzip() is None
        book = ET.fromstring(bundle.read("xl/workbook.xml"))
        assert book.find(f".//{{{NS_SHEET}}}sheet").get("name") == "Questions"
        sheet = ET.fromstring(bundle.read("xl/worksheets/sheet1.xml"))
    ns = {"s": NS_SHEET}
    rows = [[cell.findtext("s:is/s:t", default="", namespaces=ns) for cell in row]
            for row in sheet.findall("s:sheetData/s:row", ns)]
    return rows, sheet


def read_docx(name):
    with zipfile.ZipFile(HERE / name) as bundle:
        assert bundle.testzip() is None
        document = ET.fromstring(bundle.read("word/document.xml"))
    return ["".join(node.text or "" for node in paragraph.iter(f"{{{NS_WORD}}}t"))
            for paragraph in document.iter(f"{{{NS_WORD}}}p")]


def read_pdf_fixture(name, page_count):
    raw = (HERE / name).read_bytes()
    assert raw.startswith(b"%PDF-1.4")
    footer = re.search(rb"startxref\n(\d+)\n%%EOF\n$", raw)
    xref = int(footer.group(1))
    assert raw[xref:xref + 5] == b"xref\n"
    assert re.search(rb"/Type /Pages /Kids \[[^\]]+\] /Count " + str(page_count).encode(), raw)
    entries = raw[xref:].splitlines()[3:]
    for number, entry in enumerate(entries, 1):
        if entry == b"trailer":
            break
        start = int(entry.split()[0])
        assert raw[start:].startswith(f"{number} 0 obj\n".encode())
    streams = re.findall(rb"/Length (\d+) >>\nstream\n(.+?)\nendstream", raw, re.S)
    assert len(streams) == 1
    size, stream = streams[0]
    assert int(size) == len(stream)
    return [line.decode("ascii") for line in re.findall(rb"^\(([^()]*)\) Tj T\*$", stream, re.M)]


def read_png(raw):
    assert raw.startswith(PNG_SIGNATURE)
    parts = {}
    cursor = len(PNG_SIGNATURE)
    while cursor < len(raw):
        size = struct.unpack_from(">I", raw, cursor)[0]
        kind = raw[cursor + 4:cursor + 8]
        data = raw[cursor + 8:cursor + 8 + size]
        crc = struct.unpack_from(">I", raw, cursor + 8 + size)[0]
        assert crc == zlib.crc32(kind + data)
        parts[kind] = parts.get(kind, b"") + data
        cursor += 12 + size
    assert cursor == len(raw) and parts.get(b"IEND") == b""
    assert struct.unpack(">IIBBBBB", parts[b"IHDR"]) == (96, 56, 8, 2, 0, 0, 0)
    pixels = zlib.decompress(parts[b"IDAT"])
    stride = 96 * 3 + 1
    assert len(pixels) == 56 * stride
    assert all(pixels[y * stride] == 0 for y in range(56))

    def pixel_at(x, y):
        start = y * stride + 1 + x * 3
        return tuple(pixels[start:start + 3])

    return pixel_at


def normalize(text):
    return " ".join(unicodedata.normalize("NFC", text).split()).casefold()


def grade_case(question, case):
    if case.get("action") == "Skip":
        return "Skipped", None
    kind = question["type"]
    submitted = case["input"]
    if kind == "short":
        assert submitted["text"].strip()
        if "selfVerdict" not in submitted:
            return "PendingSelfReview", None
        assert set(submitted["metPoints"]) <= {point["key"] for point in question["points"]}
        assert submitted["selfVerdict"] in {"Correct", "Incorrect"}
        return "Graded", submitted["selfVerdict"]
    if kind == "fill":
        assert set(submitted) == {blank["key"] for blank in question["blanks"]}
        correct = all(
            normalize(submitted[blank["key"]]) in set(map(normalize, blank["accepted"]))
            for blank in question["blanks"]
        )
    else:
        assert submitted and set(submitted) <= {key for key, _ in question["options"]}
        if kind == "single":
            assert len(submitted) == 1
        correct = set(submitted) == set(question["answer"])
    return "Graded", "Correct" if correct else "Incorrect"


def read_json(name):
    return json.loads((HERE / name).read_text(encoding="utf-8"))


def verify(source):
    questions = {q["key"]: q for bank in source["banks"] for q in bank["questions"]}
    assert len(questions) == sum(len(bank["questions"]) for bank in source["banks"]) == 11
    assert {q["type"] for q in questions.values()} == {"single", "multiple", "indefinite", "fill", "short"}
    for bank in source["banks"]:
        chapter_keys = {c["key"] for c in bank["chapters"]}
        assert len(chapter_keys) == len(bank["chapters"]) >= 2
        for q in bank["questions"]:
            assert q["chapter"] is None or q["chapter"] in chapter_keys
            assert q["explanation"].strip()
            if q["type"] in {"single", "multiple", "indefinite"}:
                option_keys = {key for key, _ in q["options"]}
                assert len(option_keys) == len(q["options"]) >= 2
                assert set(q["answer"]) <= option_keys
                assert len(set(q["answer"])) == len(q["answer"])
                assert q["answer"] and (q["type"] != "single" or len(q["answer"]) == 1)
                assert q["type"] != "multiple" or len(q["answer"]) >= 2
            elif q["type"] == "fill":
                assert q["blanks"] and q["stem"].count("____") == len(q["blanks"])
                assert len({b["key"] for b in q["blanks"]}) == len(q["blanks"])
                assert all(b["accepted"] for b in q["blanks"])
            else:
                assert q["reference"].strip() and q["points"]
                assert len({p["key"] for p in q["points"]}) == len(q["points"])
        key = bank["key"].lower()
        expected_rows = table_rows(bank)
        assert read_csv(f"{key}-questions.csv", "utf-8-sig") == expected_rows
        assert read_xlsx(f"{key}-questions.xlsx")[0] == expected_rows
        native = read_json(f"{key}.quizbank.json")
        assert native == native_bank(bank)
        for asset in native["assets"]:
            raw = base64.b64decode(asset["dataBase64"], validate=True)
            assert hashlib.sha256(raw).hexdigest() == asset["id"]
            read_png(raw)
    assert read_csv("b2-gb18030.csv", "gb18030") == table_rows(source["banks"][1])
    invalid_rows = read_csv("invalid-rows.csv", "utf-8-sig")
    assert invalid_rows[0][-1] == "qaUnused" and len(invalid_rows) == 5
    assert json.loads(invalid_rows[2][4])["optionIds"] == ["Z"]
    assert not (HERE / json.loads(invalid_rows[3][6])[0]["path"]).exists()
    assert invalid_rows[4][0] == "未知类型"
    _, formula = read_xlsx("invalid-formula.xlsx")
    assert formula.find(".//s:c[@r='B2']/s:f", {"s": NS_SHEET}) is not None
    valid = read_json("b1.quizbank.json")
    assert read_json("invalid-answer.quizbank.json")["questions"][0]["answer"] is None
    conflict = read_json("conflict-b1.quizbank.json")
    assert conflict["bank"] == valid["bank"]
    assert conflict["questions"][0]["id"] == valid["questions"][0]["id"]
    assert conflict["questions"][0]["stem"] != valid["questions"][0]["stem"]

    cases = {case["case"]: case for case in source["expected"]}
    assert len(cases) == len(source["expected"]) == 23
    assert {case["question"] for case in cases.values()} == set(questions)
    for case in cases.values():
        expected = case["state"], case.get("verdict")
        actual = grade_case(questions[case["question"]], case)
        assert actual == expected, (case["case"], actual, expected)
    for session in source["sessions"]:
        inputs = [cases[key] for key in session["finalCases"]]
        assert [case["question"] for case in inputs] == session["order"]
        counts = {
            "graded": sum(case["state"] == "Graded" for case in inputs),
            "correct": sum(case.get("verdict") == "Correct" for case in inputs),
            "wrong": sum(case.get("verdict") == "Incorrect" for case in inputs),
            "skipped": sum(case["state"] == "Skipped" for case in inputs),
            "pendingSelfReview": sum(case["state"] == "PendingSelfReview" for case in inputs),
        }
        assert counts == session["counts"], session["key"]
        print(f"{session['key']} {counts}")
    print("Banks: 2, chapters: 5, questions: 11, question types: 5, expectations: 23")

    images = {key: read_png((HERE / "images" / f"shape-{key}.png").read_bytes())
              for key in ("prompt", "explanation", "replacement")}
    assert images["prompt"](24, 32) == (227, 113, 37)
    assert images["prompt"](69, 28) == (31, 90, 198)
    assert images["prompt"](53, 28) == (248, 249, 252)
    assert images["explanation"](69, 28) == (31, 90, 198)
    assert images["explanation"](53, 28) == (197, 140, 0)
    assert images["replacement"](48, 28) == (136, 56, 164)
    print("PNG: 3 files, 96x56, CRC and landmark pixels checked; 2 embedded image hashes checked")

    assert (HERE / "text-sample.txt").read_text(encoding="utf-8").splitlines() == TEXT_LINES
    assert (HERE / "text-with-error.txt").read_text(encoding="utf-8").splitlines() == TEXT_LINES + BAD_TEXT
    assert read_docx("text-sample.docx") == TEXT_LINES
    assert read_pdf_fixture("text-sample.pdf", 1) == TEXT_LINES
    assert read_pdf_fixture("text-with-blank-page.pdf", 2) == TEXT_LINES
    good = read_json("ai-response-valid.json")["choices"][0]["message"]["content"]
    bad = read_json("ai-response-invalid-answer.json")["choices"][0]["message"]["content"]
    malformed = read_json("ai-response-invalid-json.json")["choices"][0]["message"]["content"]
    assert [q["answer"]["optionIds"] for q in json.loads(good)["questions"]] == [["C"], ["A", "D"]]
    assert json.loads(bad)["questions"][0]["answer"] == {"optionIds": ["Z"]}
    try:
        json.loads(malformed)
    except json.JSONDecodeError:
        pass
    else:
        raise AssertionError("Malformed response parsed successfully")
    print("Native JSON, CSV (UTF-8 BOM and GB18030), XLSX, TXT, DOCX, PDF and 3 mock responses checked")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="只读取现有文件并自检")
    arguments = parser.parse_args()
    source = read_json("question-source.json")
    if not arguments.check:
        build(source)
        build_native(source)
    verify(source)


if __name__ == "__main__":
    main()
