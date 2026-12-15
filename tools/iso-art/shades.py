import sys, os, re, types
SH = {
 "A": dict(OUT='"#4A4180"', PUR='("#E9E3FF","#C9BDFB","#AE9CF5")', PUR_D='("#D6CCFB","#AE9CF5","#9583E6")',
           NAVY='("#A3AECB","#8390B3","#6F7CA0")', SLATE='("#D3DBE6","#B6C2D3","#9DAABF")',
           CARD='("#F6DDB8","#E9C495","#D7AD78")', WOOD='("#E8CDA8","#D6B288","#C29A6C")',
           ORANGE='("#FFD3B0","#FB9F66","#EE8748")', GLASS='"#B4BFF5"', YEL='"#FCD970"', TAPE='"#B98C55"'),
 "B": dict(OUT='"#3A3170"', PUR='("#D8CCFC","#AF97F7","#9077E6")', PUR_D='("#C1B1F8","#9077E6","#7660CF")',
           NAVY='("#8592B5","#66749C","#55628A")', SLATE='("#C2CCDA","#A0AEC2","#8796AD")',
           CARD='("#F1CF9F","#E2B37A","#CC9A5E")', WOOD='("#E0C29A","#C9A275","#B08658")',
           ORANGE='("#FDBE8E","#F8853F","#E06C27")', GLASS='"#8E9BE8"', YEL='"#FBCB4A"', TAPE='"#A87A45"'),
 "C": dict(OUT='"#2C2460"', PUR='("#C4B2FA","#9A7BF3","#7B5DD6")', PUR_D='("#AB95F5","#7B5DD6","#6449BD")',
           NAVY='("#5F6E94","#46557D","#38466C")', SLATE='("#A3B0C4","#8392AA","#6B7A94")',
           CARD='("#EECB97","#DDA96B","#C48F52")', WOOD='("#DABA8E","#C29A68","#A57D4C")',
           ORANGE='("#FCA867","#F47328","#D65E16")', GLASS='"#6D74C9"', YEL='"#F9C23C"', TAPE='"#9A6A35"'),
}
k, out = sys.argv[1], sys.argv[2]
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "gen.py")).read()
for n, v in SH[k].items():
    src, c = re.subn(rf'^{n} = .*$', f'{n} = {v}', src, count=1, flags=re.M); assert c == 1, n
m = types.ModuleType("g"); exec(compile(src, "gen", "exec"), m.__dict__)
os.makedirs(out, exist_ok=True)
for name, (fn, t) in m.ICONS.items():
    open(os.path.join(out, f"shipcode-wms-iso-{name}.svg"), "w").write(fn().svg(title=f"Ship Code WMS - {t}"))
