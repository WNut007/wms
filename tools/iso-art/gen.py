"""Ship Code WMS isometric illustration set - original artwork generator.
Coordinates: x -> screen down-right, y -> screen down-left, z -> up.
Visible faces of an axis-aligned box: top, +y face (left, "L"), +x face (right, "R").
"""
import math, os, sys

C30 = math.cos(math.radians(30))
OUT = "#5B5390"   # outline (deep navy-violet)
SW = 1.1

# --- palette (WMS theme + Ship Code family) ---
PUR = ("#F3F0FF", "#DDD6FE", "#C4B5FD")       # top, left, right
PUR_D = ("#E4DEFC", "#C4B5FD", "#A99BEA")
GREY = ("#FFFFFF", "#F1F5F9", "#DCE3ED")
SLATE = ("#E2E8F0", "#CBD5E1", "#B4C0D1")
NAVY = ("#B9C3D9", "#9AA6C2", "#8592B0")
CARD = ("#FBEBD3", "#F3D9B5", "#E6C597")
CARD_W = ("#FFFFFF", "#F6F8FB", "#E4E9F1")
WOOD = ("#F0DCC0", "#E2C6A2", "#D1B188")
ORANGE = ("#FFE3CC", "#FDBA8C", "#F7A06A")
GLASS = "#C7D2FE"
GLASS_HI = "#FFFFFF"
YEL = "#FDE68A"
TAPE = "#C9A06C"


def P(x, y, z):
    return ((x - y) * C30, (x + y) * 0.5 - z)


class Scene:
    def __init__(self):
        self.parts = []
        self.minx = self.miny = 1e9
        self.maxx = self.maxy = -1e9

    def _track(self, X, Y):
        self.minx = min(self.minx, X); self.maxx = max(self.maxx, X)
        self.miny = min(self.miny, Y); self.maxy = max(self.maxy, Y)

    def raw(self, s):
        self.parts.append(s)

    def poly(self, pts3, fill, stroke="__OUT__", sw=SW, extra=""):
        if stroke == "__OUT__": stroke = OUT
        pts = [P(*p) for p in pts3]
        for X, Y in pts:
            self._track(X, Y)
        d = " ".join(f"{X:.2f},{Y:.2f}" for X, Y in pts)
        st = f' stroke="{stroke}" stroke-width="{sw}" stroke-linejoin="round"' if stroke else ""
        self.parts.append(f'<polygon points="{d}" fill="{fill}"{st} {extra}/>')

    def line(self, a, b, stroke="__OUT__", sw=SW, extra=""):
        if stroke == "__OUT__": stroke = OUT
        (x1, y1), (x2, y2) = P(*a), P(*b)
        self._track(x1, y1); self._track(x2, y2)
        self.parts.append(f'<line x1="{x1:.2f}" y1="{y1:.2f}" x2="{x2:.2f}" y2="{y2:.2f}" stroke="{stroke}" stroke-width="{sw}" stroke-linecap="round" {extra}/>')

    def box(self, x, y, z, w, d, h, col, stroke="__OUT__", sw=SW, faces="tlr"):
        t, l, r = col
        if "t" in faces:
            self.poly([(x, y, z + h), (x + w, y, z + h), (x + w, y + d, z + h), (x, y + d, z + h)], t, stroke, sw)
        if "l" in faces:
            self.poly([(x, y + d, z + h), (x + w, y + d, z + h), (x + w, y + d, z), (x, y + d, z)], l, stroke, sw)
        if "r" in faces:
            self.poly([(x + w, y, z + h), (x + w, y + d, z + h), (x + w, y + d, z), (x + w, y, z)], r, stroke, sw)

    # face groups: draw flat 2D content (u right, v down) onto a plane
    def face_L(self, x0, y0, ztop, content):  # plane y=y0, u along +x, v = -z
        X, Y = P(x0, y0, ztop)
        self.parts.append(f'<g transform="matrix({C30:.5f},0.5,0,1,{X:.2f},{Y:.2f})">{content}</g>')

    def face_R(self, x0, ymax, ztop, content):  # plane x=x0, u along -y, v = -z
        X, Y = P(x0, ymax, ztop)
        self.parts.append(f'<g transform="matrix({C30:.5f},-0.5,0,1,{X:.2f},{Y:.2f})">{content}</g>')

    def face_T(self, x0, y0, z, content):  # plane z, u along +x, v along +y
        X, Y = P(x0, y0, z)
        self.parts.append(f'<g transform="matrix({C30:.5f},0.5,{-C30:.5f},0.5,{X:.2f},{Y:.2f})">{content}</g>')

    def svg(self, pad=14, title=""):
        w = self.maxx - self.minx + 2 * pad
        h = self.maxy - self.miny + 2 * pad
        vb = f"{self.minx - pad:.1f} {self.miny - pad:.1f} {w:.1f} {h:.1f}"
        t = f"<title>{title}</title>" if title else ""
        return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{vb}" width="{w:.0f}" height="{h:.0f}">{t}'
                + "".join(self.parts) + "</svg>")


# ---------------- reusable pieces ----------------
S_MARK = "M14 10 L54 10 L47 19 L23 19 L23 24 L50 35 L50 38.5 L34.5 54 L10 54 L17 45 L41 45 L41 40 L14 29 Z"
S_CUT = "M50 42.2 L50 54 L38.2 54 Z"


def mark(scale, fill="#FFFFFF", cut=NAVY[1]):
    # Ship Code "Harbor Cut" S, origin at its top-left (8,8 in kit viewBox)
    return (f'<g transform="scale({scale}) translate(-8,-8)"><path d="{S_MARK}" fill="{fill}"/>'
            f'<path d="{S_CUT}" fill="{cut}"/></g>')


def shadow(s, x, y, w, d, pad=6, op=0.18):
    s.poly([(x - pad, y - pad, 0), (x + w + pad, y - pad, 0), (x + w + pad, y + d + pad, 0), (x - pad, y + d + pad, 0)],
           "#8B7FD0", stroke=None, extra=f'opacity="{op*0.6:.2f}"')


def wheel_L(s, x, y, z, r=9):
    # wheel on a +y-facing side, centre at (x, y, z)
    s.face_L(x, y, z, f'<circle cx="0" cy="0" r="{r}" fill="#8592B0" stroke="{OUT}" stroke-width="{SW}"/>'
                      f'<circle cx="0" cy="0" r="{r*0.55:.1f}" fill="#CBD5E1" stroke="{OUT}" stroke-width="1"/>'
                      f'<circle cx="0" cy="0" r="{r*0.2:.1f}" fill="#64748B"/>')


def wheel_R(s, x, y, z, r=9):
    s.face_R(x, y, z, f'<circle cx="0" cy="0" r="{r}" fill="#8592B0" stroke="{OUT}" stroke-width="{SW}"/>'
                      f'<circle cx="0" cy="0" r="{r*0.55:.1f}" fill="#CBD5E1" stroke="{OUT}" stroke-width="1"/>'
                      f'<circle cx="0" cy="0" r="{r*0.2:.1f}" fill="#64748B"/>')


def parcel(s, x, y, z, w, d, h, col=CARD, tape=True, label=True):
    s.box(x, y, z, w, d, h, col)
    if tape:
        tw = max(3, min(w, d) * 0.16)
        # tape along x on top + down the +x face
        s.poly([(x, y + d / 2 - tw / 2, z + h), (x + w, y + d / 2 - tw / 2, z + h),
                (x + w, y + d / 2 + tw / 2, z + h), (x, y + d / 2 + tw / 2, z + h)], TAPE, stroke=None, extra='opacity="0.55"')
        s.poly([(x + w, y + d / 2 - tw / 2, z + h), (x + w, y + d / 2 + tw / 2, z + h),
                (x + w, y + d / 2 + tw / 2, z + h * 0.55), (x + w, y + d / 2 - tw / 2, z + h * 0.55)], TAPE, stroke=None,
               extra='opacity="0.55"')
    if label and w > 14 and h > 10:
        lw, lh = min(w * 0.38, 16), min(h * 0.32, 10)
        s.face_L(x + w * 0.12, y + d, z + h * 0.82,
                 f'<rect x="0" y="0" width="{lw:.1f}" height="{lh:.1f}" fill="#FFFFFF" stroke="{OUT}" stroke-width="0.8"/>'
                 f'<rect x="{lw*0.15:.1f}" y="{lh*0.25:.1f}" width="{lw*0.5:.1f}" height="1.4" fill="{OUT}"/>'
                 f'<rect x="{lw*0.15:.1f}" y="{lh*0.55:.1f}" width="{lw*0.7:.1f}" height="1.4" fill="{OUT}"/>')


def pallet(s, x, y, z, w, d, h=7):
    s.box(x, y, z, w, d, 2, WOOD)
    for i in range(3):
        bx = x + i * (w - 8) / 2
        s.box(bx, y, z + 2, 8, d, h - 4, WOOD)
    s.box(x, y, z + h - 2, w, d, 2, WOOD)


def pin(s, x, y, z, col=ORANGE[1], size=1.0):
    X, Y = P(x, y, z)
    s._track(X - 14 * size, Y - 40 * size); s._track(X + 14 * size, Y + 4)
    s.raw(f'<g transform="translate({X:.1f},{Y:.1f}) scale({size})">'
          f'<ellipse cx="0" cy="0" rx="9" ry="4.5" fill="#0B1F3A" opacity="0.25"/>'
          f'<path d="M0 0 C-4 -10 -13 -16 -13 -26 A13 13 0 1 1 13 -26 C13 -16 4 -10 0 0 Z" fill="{col}" stroke="{OUT}" stroke-width="{SW}"/>'
          f'<circle cx="0" cy="-26" r="5.2" fill="#FFFFFF"/></g>')


def arrow_2d(length, height, fill="#FFFFFF", reverse=False):
    # arrow pointing +u (or -u if reverse) in a face's 2D coords, origin at left-middle
    hw = height / 2
    head = height * 0.9
    pts = [(0, -hw * 0.45), (length - head, -hw * 0.45), (length - head, -hw), (length, 0),
           (length - head, hw), (length - head, hw * 0.45), (0, hw * 0.45)]
    if reverse:
        pts = [(length - px, py) for px, py in pts]
    d = " ".join(f"{a:.1f},{b:.1f}" for a, b in pts)
    return f'<polygon points="{d}" fill="{fill}" stroke="{OUT}" stroke-width="1"/>'


# ---------------- vehicles ----------------
def box_truck(s, x, y, L=150, D=52, H=62, cargo_col=PUR, arrow=None, big=False):
    """Truck along +x, cab at the +x end. Body on chassis."""
    cabL = 42 if not big else 46
    cz = 14                              # chassis height
    shadow(s, x, y, L + cabL, D)
    # chassis
    s.box(x + 6, y + 6, 8, L + cabL - 10, D - 12, 6, NAVY)
    # cargo box
    s.box(x, y, cz, L, D, H, cargo_col)
    # side livery on +y face: white swoosh band + S mark
    s.face_L(x, y + D, cz + H,
             f'<rect x="0" y="{H*0.62:.1f}" width="{L}" height="{H*0.1:.1f}" fill="#A78BFA"/>'
             f'<rect x="0" y="{H*0.75:.1f}" width="{L}" height="{H*0.05:.1f}" fill="#FDBA8C"/>'
             f'<g transform="translate({L*0.07:.1f},{H*0.12:.1f})">{mark(H*0.0095*0.95, fill='#7C3AED', cut='#F26B1D')}</g>')
    if arrow:
        s.face_L(x, y + D, cz + H,
                 f'<g transform="translate({L*0.45:.1f},{H*0.33:.1f})">{arrow_2d(L*0.42, H*0.26, fill='#A78BFA', reverse=(arrow=="in"))}</g>')
    # rear face hint (-x) not visible. Cab
    cx = x + L + 3
    cabH = H * 0.78
    s.box(cx, y + 2, cz, cabL - 14, D - 4, cabH, GREY)               # cab rear block
    # hood/front block
    s.box(cx + cabL - 14, y + 2, cz, 14, D - 4, cabH * 0.62, GREY)
    # windscreen: sloped plane from top of cab to top of hood
    fx0, fx1 = cx + cabL - 14, cx + cabL - 4
    s.poly([(fx0, y + 2, cz + cabH), (fx0, y + D - 2, cz + cabH), (fx1, y + D - 2, cz + cabH * 0.62), (fx1, y + 2, cz + cabH * 0.62)],
           GREY[2])
    s.poly([(fx0 + 1, y + 5, cz + cabH - 2), (fx0 + 1, y + D - 5, cz + cabH - 2),
            (fx1 - 1, y + D - 5, cz + cabH * 0.62 + 2), (fx1 - 1, y + 5, cz + cabH * 0.62 + 2)], GLASS, stroke=OUT, sw=1)
    s.poly([(fx0 + 2, y + D * 0.62, cz + cabH - 3), (fx0 + 2, y + D * 0.78, cz + cabH - 3),
            (fx1 - 2, y + D * 0.56, cz + cabH * 0.62 + 3), (fx1 - 2, y + D * 0.40, cz + cabH * 0.62 + 3)], GLASS_HI, stroke=None,
           extra='opacity="0.55"')
    # side window + door on cab (+y face)
    s.face_L(cx, y + D - 2, cz + cabH,
             f'<polygon points="4,5 {cabL-20},5 {cabL-17},{cabH*0.38:.1f} 4,{cabH*0.38:.1f}" fill="{GLASS}" stroke="{OUT}" stroke-width="1"/>'
             f'<rect x="3" y="3" width="{cabL-16}" height="{cabH*0.85:.1f}" fill="none" stroke="{OUT}" stroke-width="0.8" opacity="0.5"/>'
             f'<rect x="{cabL-24}" y="{cabH*0.47:.1f}" width="5" height="1.8" fill="{OUT}"/>')
    # front grille + lights on +x face of hood
    s.face_R(cx + cabL, y + D - 2, cz + cabH * 0.62,
             f'<rect x="{(D-4)*0.25:.1f}" y="4" width="{(D-4)*0.5:.1f}" height="{cabH*0.62*0.55:.1f}" fill="#E2E8F0" stroke="{OUT}" stroke-width="1"/>'
             + "".join(f'<rect x="{(D-4)*0.25+2:.1f}" y="{6+i*3.6:.1f}" width="{(D-4)*0.5-4:.1f}" height="1.4" fill="#CBD5E1"/>' for i in range(5))
             + f'<rect x="3" y="5" width="6" height="5" rx="1" fill="{YEL}" stroke="{OUT}" stroke-width="0.8"/>'
             f'<rect x="{D-13}" y="5" width="6" height="5" rx="1" fill="{YEL}" stroke="{OUT}" stroke-width="0.8"/>')
    s.box(cx + cabL - 1, y, cz - 4, 4, D, 5, SLATE)                   # bumper
    # mirror
    s.box(cx + cabL - 18, y + D + 1, cz + cabH * 0.75, 2, 3, 9, NAVY)
    # wheels (+y side)
    for wx in ([x + 22, x + 46, cx + cabL - 12] if not big else [x + 22, x + 46, x + 70, cx + cabL - 12]):
        wheel_L(s, wx, y + D - 2, 9, 10)


def van(s, x, y, L=118, D=50, H=58, col=GREY, stripe=PUR[1]):
    shadow(s, x, y, L, D)
    s.box(x + 4, y + 6, 6, L - 8, D - 12, 6, NAVY)
    bodyL = L - 24
    s.box(x, y, 10, bodyL, D, H, col)
    # livery on side
    s.face_L(x, y + D, 10 + H,
             f'<rect x="0" y="{H*0.52:.1f}" width="{bodyL}" height="{H*0.16:.1f}" fill="#C4B5FD"/>'
             f'<rect x="0" y="{H*0.70:.1f}" width="{bodyL}" height="{H*0.05:.1f}" fill="#FDBA8C"/>'
             f'<g transform="translate({bodyL*0.08:.1f},{H*0.1:.1f})">{mark(H*0.0095*0.95, fill='#A78BFA', cut='#F26B1D')}</g>'
             f'<rect x="{bodyL*0.62:.1f}" y="6" width="{bodyL*0.3:.1f}" height="{H*0.82:.1f}" fill="none" stroke="{OUT}" stroke-width="0.9" opacity="0.55"/>'
             f'<rect x="{bodyL*0.66:.1f}" y="{H*0.42:.1f}" width="6" height="1.8" fill="{OUT}"/>')
    # top ribs
    for i in range(5):
        rx = x + 8 + i * (bodyL - 20) / 4
        s.line((rx, y + 6, 10 + H), (rx, y + D - 6, 10 + H), stroke=GREY[2], sw=2)
    # sloped windscreen + nose
    noseH = H * 0.42
    s.poly([(x + bodyL, y, 10 + H), (x + bodyL, y + D, 10 + H), (x + bodyL + 14, y + D, 10 + noseH), (x + bodyL + 14, y, 10 + noseH)], GREY[2])
    s.poly([(x + bodyL + 1, y + 3, 10 + H - 2), (x + bodyL + 1, y + D - 3, 10 + H - 2),
            (x + bodyL + 13, y + D - 3, 10 + noseH + 2), (x + bodyL + 13, y + 3, 10 + noseH + 2)], GLASS, sw=1)
    s.poly([(x + bodyL + 3, y + D * 0.6, 10 + H - 3), (x + bodyL + 3, y + D * 0.75, 10 + H - 3),
            (x + bodyL + 11, y + D * 0.55, 10 + noseH + 3), (x + bodyL + 11, y + D * 0.40, 10 + noseH + 3)], GLASS_HI, stroke=None,
           extra='opacity="0.55"')
    # cab side window (side face continues) - triangle-ish window on +y plane of nose region
    s.poly([(x + bodyL, y + D, 10 + H), (x + bodyL + 14, y + D, 10 + noseH), (x + bodyL + 14, y + D, 10), (x + bodyL, y + D, 10)], col[1])
    s.box(x + bodyL + 14, y, 10, 10, D, noseH, col)
    s.poly([(x + bodyL + 1, y + D, 10 + H - 4), (x + bodyL + 12, y + D, 10 + noseH + 1), (x + bodyL + 1, y + D, 10 + noseH + 1)], GLASS, sw=1)
    s.face_R(x + L, y + D, 10 + noseH,
             f'<rect x="3" y="4" width="7" height="5" rx="1" fill="{YEL}" stroke="{OUT}" stroke-width="0.8"/>'
             f'<rect x="{D-10}" y="4" width="7" height="5" rx="1" fill="{YEL}" stroke="{OUT}" stroke-width="0.8"/>'
             f'<rect x="{D*0.3:.1f}" y="6" width="{D*0.4:.1f}" height="8" fill="{SLATE[1]}" stroke="{OUT}" stroke-width="0.8"/>')
    s.box(x + L - 1, y - 1, 6, 4, D + 2, 6, SLATE)
    for wx in (x + 20, x + L - 22):
        wheel_L(s, wx, y + D - 2, 9, 10)


# ---------------- equipment ----------------
def floor_scale(s, x, y, w=56, d=56):
    shadow(s, x, y, w, d, pad=3)
    s.box(x, y, 0, w, d, 6, NAVY)
    s.box(x + 3, y + 3, 6, w - 6, d - 6, 2, SLATE)
    # display pole at back-right corner
    pass

def scale_pole(s, x, y, w=56, d=56):
    s.box(x + w + 4, y + d - 8, 0, 4, 4, 56, SLATE)
    s.box(x + w + 2, y + d - 14, 52, 6, 18, 14, NAVY)
    s.face_R(x + w + 8, y + d + 4, 65, f'<rect x="2" y="2" width="14" height="7" fill="#BBF7D0" opacity="1"/>'
                              f'<text x="9" y="8" font-family="monospace" font-size="5.5" text-anchor="middle" fill="#052e16">25.0</text>')


def pallet_jack(s, x, y):
    shadow(s, x, y, 70, 34, pad=3)
    # forks along +x
    s.box(x, y + 4, 2, 50, 8, 4, ORANGE)
    s.box(x, y + 22, 2, 50, 8, 4, ORANGE)
    s.box(x + 50, y + 2, 0, 14, 30, 14, ORANGE)
    wheel_L(s, x + 58, y + 32, 6, 6)
    # handle
    s.line((x + 60, y + 17, 14), (x + 76, y + 17, 52), stroke=NAVY[1], sw=3.2)
    s.line((x + 76, y + 11, 52), (x + 76, y + 23, 52), stroke=NAVY[1], sw=3.6)


def forklift(s, x, y, cargo=True):
    """Forklift facing +x, mast + forks at the +x end, operator seated."""
    L, D = 70, 44
    shadow(s, x - 4, y, L + 40, D)
    # counterweight + body
    s.box(x, y, 8, 22, D, 26, PUR_D)
    s.box(x + 22, y + 2, 8, 40, D - 4, 16, PUR)
    # wheels
    wheel_L(s, x + 12, y + D, 9, 11)
    # seat
    s.box(x + 18, y + 12, 24, 14, 20, 6, NAVY)
    s.box(x + 14, y + 12, 24, 5, 20, 20, NAVY)
    # operator
    s.box(x + 20, y + 17, 30, 12, 12, 20, ("#DBEAFE", "#BFDBFE", "#93C5FD"))   # torso (blue shirt)
    s.box(x + 27, y + 17, 30, 14, 12, 5, ("#C7D2FE", "#A5B4FC", "#8B9CF0"))   # thighs
    s.box(x + 39, y + 18, 18, 5, 10, 14, ("#C7D2FE", "#A5B4FC", "#8B9CF0"))   # shins
    # arm to wheel
    s.line((x + 28, y + 29, 46), (x + 42, y + 29, 38), stroke="#BFDBFE", sw=4.5)
    s.line((x + 28, y + 29, 46), (x + 42, y + 29, 38), stroke=OUT, sw=0.8, extra='opacity="0.0"')
    # steering column + wheel
    s.line((x + 48, y + D / 2, 24), (x + 44, y + D / 2, 40), stroke=NAVY[1], sw=3)
    s.face_T(x + 44, y + D / 2, 40, f'<ellipse cx="0" cy="0" rx="6" ry="6" fill="none" stroke="{NAVY[1]}" stroke-width="2.6"/>')
    # head
    hx, hy = P(x + 26, y + 23, 58)
    s._track(hx, hy - 12)
    s.raw(f'<circle cx="{hx:.1f}" cy="{hy:.1f}" r="7" fill="#F2C49B" stroke="{OUT}" stroke-width="{SW}"/>'
          f'<path d="M{hx-7.3:.1f},{hy-1:.1f} A7.4 7.4 0 0 1 {hx+7.3:.1f},{hy-1:.1f} L{hx+10:.1f},{hy:.1f} L{hx-7.3:.1f},{hy-1:.1f} Z" fill="{ORANGE[1]}" stroke="{OUT}" stroke-width="1"/>')
    # overhead guard (posts + roof)
    for px_, py_ in [(x + 14, y + 4), (x + 14, y + D - 7), (x + 50, y + 4), (x + 50, y + D - 7)]:
        s.box(px_, py_, 24, 3, 3, 48, NAVY, sw=1)
    s.box(x + 12, y + 2, 72, 42, 3, 3, NAVY, sw=1)
    s.box(x + 12, y + 2, 72, 3, D - 4, 3, NAVY, sw=1)
    s.box(x + 51, y + 2, 72, 3, D - 4, 3, NAVY, sw=1)
    s.box(x + 12, y + D - 5, 72, 42, 3, 3, NAVY, sw=1)
    for i in range(3):
        gx = x + 22 + i * 10
        s.box(gx, y + 4, 73, 2, D - 8, 1.5, NAVY, sw=0.6)
    # front wheel
    wheel_L(s, x + 54, y + D, 9, 11)
    # mast
    s.box(x + 62, y + 4, 6, 5, 6, 86, SLATE)
    s.box(x + 62, y + D - 10, 6, 5, 6, 86, SLATE)
    s.box(x + 62, y + 4, 84, 5, D - 8, 4, SLATE)
    s.box(x + 62, y + 4, 40, 5, D - 8, 3, SLATE)
    # carriage + forks
    s.box(x + 67, y + 6, 10, 4, D - 12, 24, NAVY)
    s.box(x + 71, y + 9, 10, 36, 5, 3, SLATE)
    s.box(x + 71, y + D - 14, 10, 36, 5, 3, SLATE)
    if cargo:
        pallet(s, x + 72, y + 3, 13, 36, D - 6, 6)
        parcel(s, x + 74, y + 5, 19, 32, D - 10, 28)
    # orange beacon on roof
    s.box(x + 18, y + D / 2 - 2, 75, 4, 4, 4, ORANGE, sw=0.8)


def rack(s, x, y, w=120, d=40, levels=(0, 34, 68, 102), fill=True):
    H = levels[-1] + 4
    # back uprights
    for (ux, uy) in [(x, y), (x + w - 4, y)]:
        s.box(ux, uy, 0, 4, 4, H, PUR_D, sw=1)
    import random
    rnd = random.Random(7)
    for li, lz in enumerate(levels):
        s.box(x, y, lz, w, d, 3, GREY, sw=1)
        s.box(x, y + d - 3, lz - 2, w, 3, 5, ORANGE, sw=1)   # orange beam
        if fill and li < len(levels) - 1:
            cx = x + 4
            while cx < x + w - 20:
                bw = rnd.choice([22, 26, 30])
                bh = rnd.choice([18, 22, 26]) if li < 2 else rnd.choice([14, 18])
                bd = d - 8
                if cx + bw > x + w - 4:
                    break
                col = CARD if rnd.random() > 0.25 else CARD_W
                parcel(s, cx, y + 4, lz + 3, bw, bd, bh, col=col, label=rnd.random() > 0.3)
                cx += bw + 3
    for (ux, uy) in [(x, y + d - 4), (x + w - 4, y + d - 4)]:
        s.box(ux, uy, 0, 4, 4, H, PUR, sw=1)
        # punch holes
        for k in range(int(H // 8)):
            s.face_L(ux, uy + 4, H - 4 - k * 8, '<rect x="1.4" y="0" width="1.2" height="2.6" fill="#8B7FD0" opacity="0.5"/>')


def warehouse(s, x, y, L=230, D=150, Hw=70, Hr=46, wall=SLATE, roof=PUR):
    shadow(s, x, y, L, D, pad=10)
    s.box(x, y, 0, L, D, Hw, wall)
    # left (+y) wall: windows + 2 roller doors + dock canopy
    win = ""
    for i in range(6):
        wx = 14 + i * 34
        win += (f'<rect x="{wx}" y="10" width="22" height="13" fill="{YEL}" stroke="{OUT}" stroke-width="1"/>'
                f'<line x1="{wx+11}" y1="10" x2="{wx+11}" y2="23" stroke="{OUT}" stroke-width="0.8"/>')
    doors = ""
    for i, dx in enumerate((30, 110)):
        doors += f'<rect x="{dx}" y="{Hw-40}" width="46" height="40" fill="#E2E8F0" stroke="{OUT}" stroke-width="1.1"/>'
        doors += "".join(f'<line x1="{dx}" y1="{Hw-40+k*4}" x2="{dx+46}" y2="{Hw-40+k*4}" stroke="#94A3B8" stroke-width="0.8"/>' for k in range(1, 10))
        doors += f'<rect x="{dx-3}" y="{Hw-44}" width="52" height="4" fill="{ORANGE[1]}" stroke="{OUT}" stroke-width="0.8"/>'
    doors += f'<rect x="188" y="{Hw-30}" width="18" height="30" fill="#C4B5FD" stroke="{OUT}" stroke-width="1"/>'
    s.face_L(x, y + D, Hw, win + doors)
    # right (+x) gable wall windows + sign
    rw = ""
    for i in range(3):
        rw += f'<rect x="{18+i*42}" y="10" width="24" height="13" fill="{YEL}" stroke="{OUT}" stroke-width="1"/>'
    rw += f'<rect x="{D/2-16:.1f}" y="{Hw-36}" width="32" height="36" fill="#E2E8F0" stroke="{OUT}" stroke-width="1.1"/>'
    rw += "".join(f'<line x1="{D/2-16:.1f}" y1="{Hw-36+k*4}" x2="{D/2+16:.1f}" y2="{Hw-36+k*4}" stroke="#94A3B8" stroke-width="0.8"/>' for k in range(1, 9))
    s.face_R(x + L, y + D, Hw, rw)
    # roof: ridge along x at y + D/2, overhang o
    o = 8
    ox = 3
    ry = y + D / 2
    # back slope (visible partially)
    s.poly([(x - ox, y - o, Hw - 4), (x + L + ox, y - o, Hw - 4), (x + L + ox, ry, Hw + Hr), (x - ox, ry, Hw + Hr)], roof[2])
    # gable triangle on +x face
    s.poly([(x + L, y, Hw), (x + L, y + D, Hw), (x + L, ry, Hw + Hr)], wall[2])
    # sign + mark on gable
    s.face_R(x + L, ry + 15, Hw + 26, f'<rect x="0" y="0" width="30" height="20" rx="2" fill="#FFFFFF" stroke="{OUT}" stroke-width="1"/>'
                                     f'<g transform="translate(7,2)">{mark(0.33, fill='#A78BFA', cut='#F26B1D')}</g>')
    # front slope
    s.poly([(x - ox, ry, Hw + Hr), (x + L + ox, ry, Hw + Hr), (x + L + ox, y + D + o, Hw - 4), (x - ox, y + D + o, Hw - 4)], roof[1])
    # front slope: ribs + skylight / solar panel strip
    for i in range(1, 12):
        rx = x - ox + i * (L + 2 * ox) / 12
        s.line((rx, ry + 2, Hw + Hr - 2), (rx, y + D + o - 2, Hw - 2), stroke=roof[0], sw=1, extra='opacity="0.6"')
    # solar panels block (navy) on front slope
    def slope_z(yy):
        return Hw + Hr - (yy - ry) / (D / 2 + o) * (Hr + 4)
    for k in range(4):
        px0 = x + 30 + k * 44
        y0, y1 = ry + 14, ry + 48
        s.poly([(px0, y0, slope_z(y0)), (px0 + 36, y0, slope_z(y0)), (px0 + 36, y1, slope_z(y1)), (px0, y1, slope_z(y1))],
               "#BFDBFE", sw=1)
        s.line((px0 + 18, y0, slope_z(y0)), (px0 + 18, y1, slope_z(y1)), stroke="#FFFFFF", sw=0.8)
        ym = (y0 + y1) / 2
        s.line((px0, ym, slope_z(ym)), (px0 + 36, ym, slope_z(ym)), stroke="#FFFFFF", sw=0.8)
    # ridge cap
    s.line((x - ox, ry, Hw + Hr), (x + L + ox, ry, Hw + Hr), stroke=OUT, sw=2.2)
    # roof edge on gable
    s.poly([(x + L + ox, ry, Hw + Hr), (x + L + ox, y + D + o, Hw - 4), (x + L + ox, y + D + o, Hw - 8), (x + L + ox, ry, Hw + Hr - 4)], roof[2], sw=1)


# ---------------- icon compositions ----------------
def icon_inbound():
    s = Scene()
    box_truck(s, 0, 0, L=150, arrow="in")
    # unloading: pallet jack + boxes, scale with parcel in front
    pallet_jack(s, 70, 78)
    pallet(s, 70, 82, 6, 44, 24, 5)
    parcel(s, 72, 84, 11, 20, 20, 18)
    parcel(s, 94, 84, 11, 18, 20, 22, col=CARD_W)
    parcel(s, 74, 84, 29, 16, 18, 13)
    floor_scale(s, 140, 84)
    parcel(s, 148, 92, 8, 38, 38, 30)
    scale_pole(s, 140, 84)
    return s


def icon_outbound():
    s = Scene()
    # wrapped pallet waiting at back
    pallet(s, -64, 10, 0, 50, 46, 7)
    s.box(-62, 12, 7, 46, 42, 50, CARD_W)
    for k in range(1, 5):
        s.face_L(-62, 54, 7 + 50 - k * 10, '<line x1="0" y1="0" x2="46" y2="0" stroke="#94A3B8" stroke-width="0.9"/>')
    s.face_T(-62, 12, 57, f'<rect x="10" y="12" width="20" height="14" fill="#FFFFFF" stroke="{OUT}" stroke-width="0.8"/>')
    box_truck(s, 0, 0, L=140, H=60, arrow="out")
    return s


def icon_delivery():
    s = Scene()
    van(s, 0, 0)
    parcel(s, 30, 70, 0, 24, 22, 20)
    parcel(s, 56, 72, 0, 18, 18, 14, col=CARD_W)
    parcel(s, 33, 72, 20, 18, 18, 14)
    return s


def icon_warehouse():
    s = Scene()
    warehouse(s, 0, 0)
    return s


def icon_inventory():
    s = Scene()
    rack(s, 0, 0, w=124, d=40)
    forklift(s, 10, 86)
    return s



def open_box(s, x, y, z, w, d, h, col=None):
    col = col or CARD
    t, l, r = col
    inner = "#C9A06C"
    # floor + back walls (inside), seen through the open top
    s.poly([(x, y, z), (x + w, y, z), (x + w, y + d, z), (x, y + d, z)], inner)
    s.poly([(x, y, z), (x + w, y, z), (x + w, y, z + h), (x, y, z + h)], r)          # back wall (-y), inner side
    s.poly([(x, y, z), (x, y + d, z), (x, y + d, z + h), (x, y, z + h)], l)          # left wall (-x), inner side
    # item inside (white small box + bubble)
    s.box(x + 4, y + 4, z, w * 0.45, d * 0.5, h * 0.7, CARD_W, sw=0.8)
    # front walls
    s.box(x, y + d, z, w, 0.01, h, col, faces="l")
    s.box(x + w, y, z, 0.01, d, h, col, faces="r")
    # flaps: back flap leaning back, right flap folded out
    fz = z + h
    s.poly([(x, y, fz), (x + w, y, fz), (x + w, y - d * 0.35, fz + d * 0.45), (x, y - d * 0.35, fz + d * 0.45)], t)
    s.poly([(x + w, y, fz), (x + w, y + d, fz), (x + w + d * 0.45, y + d, fz + d * 0.15), (x + w + d * 0.45, y, fz + d * 0.15)], t)
    s.poly([(x, y + d, fz), (x + w, y + d, fz), (x + w, y + d + d * 0.4, fz - d * 0.2), (x, y + d + d * 0.4, fz - d * 0.2)], l)


def packing_station(s, x, y, L=150, D=62, H=48):
    shadow(s, x, y, L, D, pad=8)
    leg = 4
    # back legs
    s.box(x + 2, y + 2, 0, leg, leg, H, SLATE, sw=1)
    s.box(x + L - 6, y + 2, 0, leg, leg, H, SLATE, sw=1)
    # back upright frame + overhead shelf (tools / tape / film roll)
    s.box(x + 2, y, H, 4, 4, 56, SLATE, sw=1)
    s.box(x + L - 6, y, H, 4, 4, 56, SLATE, sw=1)
    s.box(x + 2, y, H + 30, L - 4, 3, 26, PUR_D, sw=1)                 # pegboard
    s.face_L(x + 2, y + 3, H + 56, "".join(
        f'<circle cx="{8+i*9}" cy="{5+j*7}" r="0.9" fill="#FFFFFF" opacity="0.7"/>' for i in range(16) for j in range(3)))
    s.box(x + 2, y, H + 56, L - 4, 18, 3, GREY, sw=1)                  # top shelf
    # rolls on top shelf (film + tape)
    s.face_L(x + 20, y + 12, H + 59, '')
    for i, cx_ in enumerate((x + 18, x + 34, x + 50)):
        X, Y = P(cx_, y + 9, H + 66)
        s._track(X, Y - 10)
        s.raw(f'<ellipse cx="{X:.1f}" cy="{Y:.1f}" rx="7" ry="7" fill="{CARD[1]}" stroke="{OUT}" stroke-width="1"/>'
              f'<ellipse cx="{X:.1f}" cy="{Y:.1f}" rx="2.6" ry="2.6" fill="{GREY[0]}" stroke="{OUT}" stroke-width="0.8"/>')
    s.box(x + L - 44, y + 3, H + 59, 30, 12, 12, CARD_W)               # label roll box
    # lower shelf with flat cartons
    s.box(x + 2, y + 2, 10, L - 4, D - 4, 2, GREY, sw=1)
    for k in range(4):
        s.box(x + 10, y + 8, 12 + k * 2.4, 56, D - 16, 2.4, CARD, sw=0.8)
    parcel(s, x + 80, y + 10, 12, 26, D - 20, 20, label=False)
    parcel(s, x + 108, y + 12, 12, 24, D - 24, 16, col=CARD_W, label=False)
    # front legs
    s.box(x + 2, y + D - 6, 0, leg, leg, H, SLATE, sw=1)
    s.box(x + L - 6, y + D - 6, 0, leg, leg, H, SLATE, sw=1)
    # table top (thick light wood) + front apron with Ship Code mark
    s.box(x, y, H, L, D, 5, WOOD)
    s.face_L(x, y + D, H + 5, f'<rect x="0" y="0" width="{L}" height="5" fill="{PUR[1]}" opacity="0.9"/>')
    # monitor on arm at back-left, screen facing +y
    s.box(x + 18, y + 6, H + 5, 4, 4, 20, SLATE, sw=1)
    s.box(x + 6, y + 8, H + 20, 34, 3, 24, NAVY, sw=1)
    s.face_L(x + 6, y + 11, H + 44,
             f'<rect x="2" y="2" width="30" height="20" fill="#F3F0FF"/>'
             f'<rect x="2" y="2" width="30" height="4" fill="{PUR[1]}"/>'
             f'<rect x="5" y="9" width="12" height="1.8" fill="{PUR[2]}"/><rect x="5" y="13" width="20" height="1.8" fill="#CBD5E1"/>'
             f'<rect x="5" y="17" width="16" height="1.8" fill="#CBD5E1"/><rect x="24" y="9" width="6" height="10" fill="#BBF7D0"/>')
    # scale with open box being packed
    s.box(x + 54, y + 10, H + 5, 50, 42, 3, NAVY, sw=1)
    s.box(x + 56, y + 12, H + 8, 46, 38, 1.5, SLATE, sw=0.8)
    open_box(s, x + 60, y + 16, H + 9.5, 34, 28, 22)
    # label printer at right
    s.box(x + L - 36, y + 10, H + 5, 26, 22, 14, GREY)
    s.face_L(x + L - 36, y + 32, H + 19, f'<rect x="4" y="4" width="10" height="2" fill="{OUT}"/>'
                                         f'<rect x="17" y="3" width="5" height="4" fill="#BBF7D0" stroke="{OUT}" stroke-width="0.6"/>')
    s.poly([(x + L - 30, y + 32, H + 13), (x + L - 16, y + 32, H + 13), (x + L - 16, y + 40, H + 7), (x + L - 30, y + 40, H + 7)], "#FFFFFF", sw=0.8)
    # tape gun + scanner on the table front
    s.box(x + 18, y + 40, H + 5, 18, 8, 5, ORANGE, sw=1)
    X, Y = P(x + 22, y + 44, H + 14)
    s._track(X, Y - 8)
    s.raw(f'<circle cx="{X:.1f}" cy="{Y:.1f}" r="5.5" fill="{CARD[1]}" stroke="{OUT}" stroke-width="1"/><circle cx="{X:.1f}" cy="{Y:.1f}" r="2" fill="#FFFFFF"/>')
    s.box(x + 112, y + 42, H + 5, 14, 6, 4, NAVY, sw=1)
    s.box(x + 122, y + 42, H + 9, 6, 6, 7, NAVY, sw=1)
    s.face_R(x + 128, y + 48, H + 16, f'<rect x="1" y="1" width="4" height="3" fill="#FCA5A5"/>')
    # Ship Code mark sticker on the front lower panel


def icon_packing():
    s = Scene()
    packing_station(s, 0, 0)
    return s


ICONS = {
    "inbound": (icon_inbound, "Inbound"),
    "outbound": (icon_outbound, "Outbound"),
    "delivery": (icon_delivery, "Delivery"),
    "warehouse": (icon_warehouse, "Warehouse"),
    "inventory": (icon_inventory, "Inventory"),
    "packing": (icon_packing, "Packing station"),
}

if __name__ == "__main__":
    out = sys.argv[1]
    os.makedirs(out, exist_ok=True)
    for k, (fn, t) in ICONS.items():
        with open(os.path.join(out, f"shipcode-wms-iso-{k}.svg"), "w") as f:
            f.write(fn().svg(title=f"Ship Code WMS - {t}"))
    print("ok")
