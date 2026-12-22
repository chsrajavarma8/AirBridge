"""Builds Documentation/AirBridge-Project-Guide.pdf from the Markdown pages in Documentation/website.

    python Documentation/tools/build_guide.py

Converts the pages to one HTML file (a small Markdown subset: headings, paragraphs, lists,
tables, code blocks, quotes, bold, italics, code and links), then prints it to PDF with
Microsoft Edge or Google Chrome in headless mode. No other dependencies.
"""
import base64
import datetime
import html
import os
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SITE = os.path.join(ROOT, "website")
OUT = os.path.join(ROOT, "AirBridge-Project-Guide.pdf")

CHAPTERS = [
    ("Home page", ["index.md"]),
    ("Features", ["features.md"]),
    ("How it works", ["how-it-works.md"]),
    ("Security in simple words", ["security.md"]),
    ("Downloads and requirements", ["download.md"]),
    ("Install guides", ["install.md"]),
    ("Firewall guides", ["firewall.md"]),
    ("Build from source", ["build.md"]),
    ("Troubleshooting", ["troubleshooting.md"]),
    ("Frequently asked questions", ["faq.md"]),
    ("Legal", ["privacy.md", "terms.md", "cookies.md"]),
    ("Open source", ["open-source.md"]),
    ("About the developer", ["about.md"]),
    ("Website structure and SEO", ["site-structure.md"]),
]


def inline(text: str) -> str:
    parts = re.split(r"(`[^`]+`)", text)
    out = []
    for p in parts:
        if p.startswith("`") and p.endswith("`") and len(p) > 1:
            out.append("<code>" + html.escape(p[1:-1]) + "</code>")
            continue
        p = html.escape(p, quote=False)
        p = re.sub(r"\[([^\]]+)\]\(([^)\s]+)\)", lambda m: f'<a href="{html.escape(m.group(2))}">{m.group(1)}</a>', p)
        p = re.sub(r"\*\*(.+?)\*\*", r"<strong>\1</strong>", p)
        p = re.sub(r"(?<![\w*])_(.+?)_(?!\w)", r"<em>\1</em>", p)
        p = re.sub(r"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?!\w)", r"<em>\1</em>", p)
        p = re.sub(r"(?<![\"'>=])(https?://[^\s<)]+)", r'<a href="\1">\1</a>', p)
        out.append(p)
    return "".join(out)


def md_to_html(md: str, shift: int) -> str:
    lines = md.replace("\r", "").split("\n")
    out, i = [], 0
    para: list[str] = []

    def flush():
        if para:
            out.append("<p>" + inline(" ".join(para)) + "</p>")
            para.clear()

    while i < len(lines):
        line = lines[i]
        s = line.strip()
        if s.startswith("```"):
            flush()
            code = []
            i += 1
            while i < len(lines) and not lines[i].strip().startswith("```"):
                code.append(lines[i])
                i += 1
            ind = min((len(c) - len(c.lstrip()) for c in code if c.strip()), default=0)
            out.append("<pre><code>" + html.escape("\n".join(c[ind:] for c in code)) + "</code></pre>")
            i += 1
            continue
        if not s:
            flush()
            i += 1
            continue
        m = re.match(r"^(#{1,6})\s+(.*)$", s)
        if m:
            flush()
            level = min(len(m.group(1)) + shift, 6)
            out.append(f"<h{level}>{inline(m.group(2))}</h{level}>")
            i += 1
            continue
        if s.startswith("|"):
            flush()
            rows = []
            while i < len(lines) and lines[i].strip().startswith("|"):
                rows.append([c.strip() for c in lines[i].strip().strip("|").split("|")])
                i += 1
            head, body = rows[0], [r for r in rows[1:] if not all(re.fullmatch(r":?-+:?", c) for c in r)]
            t = "<table><thead><tr>" + "".join(f"<th>{inline(c)}</th>" for c in head) + "</tr></thead><tbody>"
            t += "".join("<tr>" + "".join(f"<td>{inline(c)}</td>" for c in r) + "</tr>" for r in body)
            out.append(t + "</tbody></table>")
            continue
        if s.startswith(">"):
            flush()
            quote = []
            while i < len(lines) and lines[i].strip().startswith(">"):
                quote.append(lines[i].strip()[1:].strip())
                i += 1
            out.append("<blockquote>" + "".join(f"<p>{inline(q)}</p>" for q in quote if q) + "</blockquote>")
            continue
        if re.match(r"^([-*]|\d+\.)\s+", s):
            flush()
            ordered = bool(re.match(r"^\d+\.", s))
            items: list[list[str]] = []
            base = len(line) - len(line.lstrip())
            while i < len(lines):
                l = lines[i]
                ls = l.strip()
                ind = len(l) - len(l.lstrip())
                if re.match(r"^([-*]|\d+\.)\s+", ls) and ind <= base + 1:
                    items.append([re.sub(r"^([-*]|\d+\.)\s+", "", ls)])
                elif ls and ind > base:
                    items[-1].append(l[base + 2:] if len(l) > base + 2 else ls)
                elif not ls and i + 1 < len(lines) and (len(lines[i + 1]) - len(lines[i + 1].lstrip())) > base and lines[i + 1].strip():
                    items[-1].append("")
                else:
                    break
                i += 1
            tag = "ol" if ordered else "ul"
            html_items = []
            for it in items:
                first, rest = it[0], it[1:]
                inner = inline(first)
                if any(x.strip() for x in rest):
                    inner += md_to_html("\n".join(rest), shift)
                html_items.append(f"<li>{inner}</li>")
            out.append(f"<{tag}>" + "".join(html_items) + f"</{tag}>")
            continue
        para.append(s)
        i += 1
    flush()
    return "\n".join(out)


CSS = """
@page { size: A4; margin: 18mm 16mm 20mm 16mm; }
body { font-family: 'Segoe UI', 'Helvetica Neue', Arial, sans-serif; font-size: 10.5pt; line-height: 1.5; color: #1b1b1f; }
.cover { height: 250mm; display: flex; flex-direction: column; justify-content: center; page-break-after: always; }
.cover .mark { width: 84px; height: 84px; border-radius: 20px; margin-bottom: 28px; }
.cover h1 { font-size: 34pt; margin: 0 0 8px; border: 0; }
.cover .sub { font-size: 15pt; color: #555; margin-bottom: 48px; }
.cover .meta { font-size: 11pt; color: #333; line-height: 1.8; }
.toc { page-break-after: always; }
.toc ol { font-size: 11.5pt; line-height: 2; }
.chapter { page-break-before: always; }
h1 { font-size: 22pt; margin: 0 0 14px; padding-bottom: 6px; border-bottom: 2px solid #e4e4e8; }
h2 { font-size: 15pt; margin: 22px 0 8px; }
h3 { font-size: 12.5pt; margin: 18px 0 6px; }
h4, h5, h6 { font-size: 11pt; margin: 14px 0 4px; }
.chapter-num { color: #c2410c; font-size: 11pt; font-weight: 600; letter-spacing: .06em; text-transform: uppercase; display: block; margin-bottom: 2px; }
p { margin: 0 0 8px; }
ul, ol { margin: 0 0 10px; padding-left: 22px; }
li { margin: 2px 0; }
code { font-family: Consolas, 'SF Mono', Menlo, monospace; font-size: 9pt; background: #f1f1f4; padding: 1px 4px; border-radius: 3px; }
pre { background: #f5f5f7; border: 1px solid #e4e4e8; border-radius: 6px; padding: 9px 11px; white-space: pre-wrap; word-break: break-all; page-break-inside: avoid; }
pre code { background: none; padding: 0; }
table { border-collapse: collapse; width: 100%; margin: 6px 0 12px; font-size: 9.5pt; page-break-inside: avoid; }
th, td { border: 1px solid #dcdce2; padding: 5px 7px; text-align: left; vertical-align: top; }
th { background: #f3f3f6; }
blockquote { margin: 8px 0; padding: 6px 12px; border-left: 3px solid #c2410c; background: #fff7f2; color: #444; }
a { color: #0b57d0; text-decoration: none; }
.legal-part { page-break-before: always; }
"""


def build() -> str:
    today = datetime.date.today().strftime("%d %B %Y")
    icon_path = os.path.join(os.path.dirname(ROOT), "AirBridge.Mobile", "public", "icon-192.png")
    icon = base64.b64encode(open(icon_path, "rb").read()).decode()
    props = open(os.path.join(os.path.dirname(ROOT), "Directory.Build.props"), encoding="utf-8").read()
    version = re.search(r"<Version>([^<]+)</Version>", props).group(1)
    body = [f"""
<section class="cover">
  <img class="mark" src="data:image/png;base64,{icon}" alt="AirBridge icon">
  <h1>AirBridge</h1>
  <div class="sub">Complete Project Guide</div>
  <div class="meta">
    Secure file sharing between your computer and your phone over your own Wi-Fi<br>
    Version {version} · {today}<br><br>
    Developed by <strong>Chekuri Satyanarayana Raja Varma</strong><br>
    https://github.com/chsrajavarma8/AirBridge
  </div>
</section>
<section class="toc"><h1>Contents</h1><ol>
  <li>Cover</li>""" + "".join(f"<li>{html.escape(t)}</li>" for t, _ in CHAPTERS) + "</ol></section>"]
    for n, (title, files) in enumerate(CHAPTERS, start=2):
        chunk = [f'<section class="chapter"><h1><span class="chapter-num">Chapter {n}</span>{html.escape(title)}</h1>']
        for k, f in enumerate(files):
            md = open(os.path.join(SITE, f), encoding="utf-8").read()
            if len(files) == 1:
                md = re.sub(r"^# .*\n", "", md, count=1)  # chapter title replaces the page title
                chunk.append(md_to_html(md, 0))
            else:
                cls = ' class="legal-part"' if k > 0 else ""
                chunk.append(f"<div{cls}>" + md_to_html(md, 1) + "</div>")
        chunk.append("</section>")
        body.append("".join(chunk))
    return f"""<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>AirBridge – Complete Project Guide</title>
<style>{CSS}</style></head><body>{''.join(body)}</body></html>"""


def browser() -> str:
    candidates = [
        os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe"),
        os.path.expandvars(r"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"),
        os.path.expandvars(r"%ProgramFiles%\Google\Chrome\Application\chrome.exe"),
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    ]
    for c in candidates:
        if os.path.exists(c):
            return c
    for name in ("microsoft-edge", "google-chrome", "chromium", "chromium-browser"):
        if shutil.which(name):
            return shutil.which(name)
    sys.exit("Microsoft Edge or Google Chrome is needed to print the PDF")


def main():
    tmp = tempfile.mkdtemp(prefix="ab-guide-")
    page = os.path.join(tmp, "guide.html")
    with open(page, "w", encoding="utf-8") as f:
        f.write(build())
    profile = os.path.join(tmp, "profile")
    subprocess.run([browser(), "--headless=new", "--disable-gpu", "--no-pdf-header-footer", f"--user-data-dir={profile}",
                    f"--print-to-pdf={OUT}", "file:///" + page.replace("\\", "/")], check=True, timeout=180,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    shutil.rmtree(tmp, ignore_errors=True)
    print(OUT, os.path.getsize(OUT), "bytes")


if __name__ == "__main__":
    main()
