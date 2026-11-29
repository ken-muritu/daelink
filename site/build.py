"""Assemble site pages: parts/head.html + pages/<name>.html + parts/foot.html -> <name>.html. Run: python site/build.py"""
import pathlib, re
root = pathlib.Path(__file__).parent
head = (root / "parts/head.html").read_text(encoding="utf-8")
foot = (root / "parts/foot.html").read_text(encoding="utf-8")
for page in sorted((root / "pages").glob("*.html")):
    body = page.read_text(encoding="utf-8")
    title = re.search(r"<!--TITLE:(.*?)-->", body).group(1)
    desc = re.search(r"<!--DESC:(.*?)-->", body).group(1)
    body = re.sub(r"<!--(TITLE|DESC):.*?-->\n", "", body)
    h = head.replace("{{TITLE}}", title).replace("{{DESC}}", desc)
    for name in ("security", "docs"):
        h = h.replace("{{CUR_%s}}" % name, ' aria-current="page"' if page.stem == name else "")
    (root / page.name).write_text(h + body + foot, encoding="utf-8")
    print("built", page.name)
