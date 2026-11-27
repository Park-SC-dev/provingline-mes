#!/usr/bin/env python3
"""Join factory3d/src into public/factory3d/index.html for ops-web.

The scene is the earlier 3D blockout, now served by ops-web at /factory3d/
and embedded in the 3D page. three.js 0.147 is copied from node_modules so the page works offline."""
import pathlib, shutil
HERE = pathlib.Path(__file__).parent
SRC = HERE / "src"
OUT = HERE.parent / "public" / "factory3d"
JS = ["data.js", "core.js", "building.js", "electrode.js", "assembly.js", "formation.js", "background.js", "facility.js",
      "logistics.js", "ui.js", "main.js", "bridge.js"]
OUT.mkdir(parents=True, exist_ok=True)
three = HERE.parent / "node_modules" / "three"
shutil.copy(three / "build" / "three.min.js", OUT / "three.min.js")
shutil.copy(three / "examples" / "js" / "controls" / "OrbitControls.js", OUT / "OrbitControls.js")
shutil.copy(three / "LICENSE", OUT / "THREE-LICENSE.txt")
page = f"""<!doctype html><html lang="ko"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover"><link rel="icon" href="/favicon.svg">
<style>*{{box-sizing:border-box}}html,body{{margin:0;padding:0}}</style>
{(SRC / "head.html").read_text()}
<style>
{(SRC / "style.css").read_text()}
</style>
</head><body>
{(SRC / "body.html").read_text()}
<script>
{(SRC / "poster.js").read_text()}
</script>
<script src="three.min.js"></script>
<script src="OrbitControls.js"></script>
<script>
(function(){{
'use strict';
{chr(10).join((SRC / f).read_text() for f in JS)}
}})();
</script>
</body></html>
"""
(OUT / "index.html").write_text(page)
print("factory3d/index.html", len(page), "bytes")
