"""Regenerate the committed program font and glyph map with fonttools==4.62.1."""

import hashlib
import json
from pathlib import Path
from xml.etree import ElementTree

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.svgLib.path import parse_path

ROOT = Path(__file__).parent
OUTPUT = ROOT / "Generated"
FAMILY = "Porchlight Program Icons"
EM, ASCENT, DESCENT = 1024, 896, -128


def glyph(key, source):
    svg = ElementTree.fromstring(source)
    if (svg.attrib != {"viewBox": "0 0 24 24"} or len(svg) != 1
            or svg[0].tag != "{http://www.w3.org/2000/svg}path" or set(svg[0].attrib) != {"d"}):
        raise ValueError(f"{key}: expected one filled path on a 24x24 canvas")
    data = svg[0].attrib["d"]
    if not data.strip().lower().endswith("z") or data.lower().count("m") != data.lower().count("z"):
        raise ValueError(f"{key}: close each contour with Z")

    # The source canvas is 24x24, y-down. Map its bottom edge to the descender.
    scale = EM / 24
    pen = TTGlyphPen(None)
    outline = TransformPen(Cu2QuPen(pen, max_err=1), (scale, 0, 0, -scale, 0, ASCENT))
    parse_path(data, outline)
    result = pen.glyph()
    if not result.numberOfContours:
        raise ValueError(f"{key}: empty glyph")
    return result


def build():
    keys = sorted(json.loads((ROOT / "catalog.json").read_text(encoding="utf-8")))
    if len(keys) > 0xF900 - 0xE000:
        raise ValueError("Program icons exceed the BMP private use area")
    cmap = dict(enumerate(keys, start=0xE000))
    glyphs = {".notdef": TTGlyphPen(None).glyph()}
    artwork = hashlib.sha256()
    for key in keys:
        source = (ROOT / "svg" / f"{key}.svg").read_text(encoding="utf-8")
        artwork.update(source.encode("utf-8"))
        glyphs[key] = glyph(key, source)

    font = FontBuilder(EM, isTTF=True)
    font.font["head"].created = font.font["head"].modified = 3660681600  # 2020-01-01 UTC
    font.setupGlyphOrder(list(glyphs))
    font.setupCharacterMap(cmap)
    font.setupGlyf(glyphs)
    font.setupHorizontalMetrics({key: (EM, g.xMin) for key, g in glyphs.items()})
    font.setupHorizontalHeader(ascent=ASCENT, descent=DESCENT)
    font.setupNameTable(dict(familyName=FAMILY, styleName="Regular", fullName=FAMILY,
                             psName="PorchlightProgramIcons-Regular", version="Version 1.0",
                             uniqueFontIdentifier=artwork.hexdigest()))
    font.setupOS2(sTypoAscender=ASCENT, sTypoDescender=DESCENT,
                  usWinAscent=ASCENT, usWinDescent=-DESCENT)
    font.setupPost(keepGlyphNames=True)
    OUTPUT.mkdir(exist_ok=True)
    font.save(OUTPUT / "PorchlightProgramIcons.ttf")
    table = {key: chr(code) for code, key in cmap.items()}
    (OUTPUT / "glyphs.json").write_text(json.dumps(table, indent=2) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    build()
