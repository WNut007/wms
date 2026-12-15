import re,sys
d=sys.argv[1]
def load(k):
    t=open(f"{d}/shipcode-wms-iso-{k}.svg").read()
    vb=re.search(r'viewBox="([^"]+)"',t).group(1)
    inner=re.sub(r'^<svg[^>]*>','',t).replace('</svg>','')
    inner=re.sub(r'<title>.*?</title>','',inner)
    return vb,inner
# (key, x, y, width) placement on 1600x900 canvas ; label pos
place={'inbound':(70,60,430),'warehouse':(560,250,470),'inventory':(1130,40,360),'outbound':(90,520,430),'delivery':(1120,520,340)}
lab={'inbound':(500,110,'Inbound','รับเข้า'),'warehouse':(700,660,'Warehouse','คลังสินค้า'),'inventory':(1270,420,'Inventory','สต็อก'),
     'outbound':(330,860,'Outbound','ส่งออก'),'delivery':(1400,560,'Delivery','จัดส่ง')}
def scene(bg, labcol, sub, dash):
    out=[f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1600 900" width="1600" height="900">']
    if bg: out.append(f'<rect width="1600" height="900" fill="{bg}"/>')
    out.append(f'<path d="M330 410 C 430 470, 520 440, 600 480 M 1000 420 C 1100 380, 1150 420, 1230 360 M 860 610 C 920 700, 1050 700, 1140 660 M 610 540 C 520 600, 450 580, 380 610" fill="none" stroke="{dash}" stroke-width="3" stroke-dasharray="10 9" stroke-linecap="round"/>')
    for k,(x,y,w) in place.items():
        vb,inner=load(k); vx,vy,vw,vh=map(float,vb.split())
        h=w*vh/vw
        out.append(f'<svg x="{x}" y="{y}" width="{w}" height="{h:.0f}" viewBox="{vb}">{inner}</svg>')
    for k,(lx,ly,en,th) in lab.items():
        out.append(f'<g transform="translate({lx},{ly})"><ellipse cx="0" cy="2" rx="11" ry="5" fill="#0B1F3A" opacity="0.25"/>'
          f'<path d="M0 0 C-5 -12 -16 -19 -16 -31 A16 16 0 1 1 16 -31 C16 -19 5 -12 0 0 Z" fill="#F47328" stroke="#2C2460" stroke-width="1.3"/><circle cx="0" cy="-31" r="6.5" fill="#fff"/>'
          f'<text x="24" y="-26" font-family="Anuphan, Inter, sans-serif" font-size="30" font-weight="800" fill="{labcol}">{en}</text>'
          f'<text x="25" y="0" font-family="Anuphan, Inter, sans-serif" font-size="18" font-weight="600" fill="{sub}">{th}</text></g>')
    out.append('</svg>')
    return ''.join(out)
open(f"{d}/shipcode-wms-iso-scene-dark.svg","w").write(scene('#0B1F3A','#FFFFFF','#C4B5FD','#7B6FC4'))
open(f"{d}/shipcode-wms-iso-scene-light.svg","w").write(scene(None,'#5D4FA0','#64748B','#B8AEE6'))
