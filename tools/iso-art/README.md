# Ship Code WMS isometric illustrations

Generator for `src/WMS.Web/wwwroot/img/iso/*.svg` (original artwork, approved shade C).

```
python3 shades.py C out      # 5 icons with shade C palette
python3 scene.py out         # combined scene (light + dark); labels use the app font Anuphan
cp out/*.svg ../../src/WMS.Web/wwwroot/img/iso/
```

`gen.py` holds the geometry and the base palette; `shades.py` swaps the palette lines (A/B/C).
