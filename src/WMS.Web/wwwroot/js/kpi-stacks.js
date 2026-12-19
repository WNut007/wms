// Shared with Ship Code QMS (wwwroot/js/kpi-stacks.js): isometric stack illustrations for big-kpi tiles.
// Data-driven isometric stack illustrations for the dashboard KPI cards.
// The stack height follows the percentage; a dashed "ghost" outline shows what 100% would look like.
// Usage: <svg class="illus stack" data-stack="doc|ncr|capa|training" data-pct="72" data-tone="good|warn|bad" data-extra="2"></svg>
(function () {
  const W = 120, H = 100, CX = 60, BASE = 84;
  const kinds = {
    doc:      { max: 10, t: 4.4, hw: 34, hd: 13 },   // sheets of paper
    ncr:      { max: 4,  t: 13,  hw: 27, hd: 11 },   // cartons (NCR closed on time)
    capa:     { max: 7,  t: 6.6, hw: 30, hd: 12 },   // binders with a coloured spine
    training: { max: 7,  t: 6.4, hw: 31, hd: 12 }    // books, cap on top when on target
  };
  const f = n => Math.round(n * 10) / 10;
  const rh = (x, y, hw, hd) => `M${f(x - hw)} ${f(y)} L${f(x)} ${f(y - hd)} L${f(x + hw)} ${f(y)} L${f(x)} ${f(y + hd)} Z`;
  const left = (x, y, hw, hd, t) => `M${f(x - hw)} ${f(y)} L${f(x)} ${f(y + hd)} L${f(x)} ${f(y + hd + t)} L${f(x - hw)} ${f(y + t)} Z`;
  const right = (x, y, hw, hd, t) => `M${f(x)} ${f(y + hd)} L${f(x + hw)} ${f(y)} L${f(x + hw)} ${f(y + t)} L${f(x)} ${f(y + hd + t)} Z`;
  // a point on the top face: u,v in [-1..1] along the two rhombus axes
  const onTop = (x, y, hw, hd, u, v) => [x + (u - v) * hw / 2, y + (u + v) * hd / 2];

  function layer(k, i, x, y, hw, hd, t, top) {
    let s = `<path class="sl" d="${left(x, y, hw, hd, t)}"/><path class="sr" d="${right(x, y, hw, hd, t)}"/>`;
    if (k === 'capa') s += `<path class="spine" d="M${f(x)} ${f(y + hd)} L${f(x + hw * .32)} ${f(y + hd - hd * .32)} L${f(x + hw * .32)} ${f(y + hd - hd * .32 + t)} L${f(x)} ${f(y + hd + t)} Z"/>`;
    if (k === 'training') s += `<path class="${i % 2 ? 'spine alt' : 'spine'}" d="${left(x, y, hw, hd, t)}"/>`;
    if (k === 'doc' && !top) s += `<path class="edge" d="M${f(x - hw)} ${f(y + t * .5)} L${f(x)} ${f(y + hd + t * .5)} L${f(x + hw)} ${f(y + t * .5)}"/>`;
    if (top) s += `<path class="st" d="${rh(x, y, hw, hd)}"/>`;
    return s;
  }

  function topDecor(k, x, y, hw, hd, tone, extra) {
    let s = '';
    if (k === 'doc') {        // text lines on the top sheet
      for (const [v, len] of [[-.45, .9], [-.15, .9], [.15, .9], [.45, .55]]) {
        const a = onTop(x, y, hw, hd, -.7, v), b = onTop(x, y, hw, hd, -.7 + len * 1.4, v);
        s += `<line class="ln" x1="${f(a[0])}" y1="${f(a[1])}" x2="${f(b[0])}" y2="${f(b[1])}"/>`;
      }
    } else if (k === 'ncr') { // tape across the carton
      const a = onTop(x, y, hw, hd, -1, 0), b = onTop(x, y, hw, hd, 1, 0);
      s += `<line class="tape" x1="${f(a[0])}" y1="${f(a[1])}" x2="${f(b[0])}" y2="${f(b[1])}"/>`;
    } else if (k === 'capa') { // check badge
      s += `<path class="tick ${tone}" d="M${f(x - 7)} ${f(y - 1)} l5 5 l10 -9"/>`;
    } else if (k === 'training' && tone === 'good') { // graduation cap on target
      s += `<path class="st" d="${rh(x, y - 9, 18, 7)}"/><path class="sl" d="M${f(x - 9)} ${f(y - 5)} v5 c4 4 14 4 18 0 v-5 l-9 4 z"/>`;
    }
    if (k === 'ncr' && extra > 0) { // overdue NCRs: warning cone beside the stack
      const cx = x + hw + 10, cy = BASE + 6;
      s += `<path class="cone" d="M${cx - 6} ${cy} l6 -18 l6 18 z"/><path class="cone-base" d="M${cx - 9} ${cy} h18 v3 h-18 z"/>`;
    }
    return s;
  }

  function svg(k, pct, tone, extra) {
    const c = kinds[k]; if (!c) return '';
    const p = pct == null || isNaN(pct) ? null : Math.max(0, Math.min(100, +pct));
    const n = p == null ? 0 : Math.max(p > 0 ? 1 : 0, Math.round(p / 100 * c.max));
    const full = c.max * c.t;
    let s = '';
    // ghost of a full (100%) stack
    const gy = BASE - full;
    s += `<path class="ghost" d="M${f(CX - c.hw)} ${f(gy)} L${CX} ${f(gy - c.hd)} L${f(CX + c.hw)} ${f(gy)} L${f(CX + c.hw)} ${BASE} L${CX} ${f(BASE + c.hd)} L${f(CX - c.hw)} ${BASE} Z M${f(CX - c.hw)} ${f(gy)} L${CX} ${f(gy + c.hd)} L${f(CX + c.hw)} ${f(gy)} M${CX} ${f(gy + c.hd)} L${CX} ${f(BASE + c.hd)}"/>`;
    // floor shadow
    s += `<path class="floor" d="${rh(CX, BASE + c.hd * .15 + 2, c.hw + 6, c.hd + 3)}"/>`;
    for (let i = 0; i < n; i++) {
      const y = BASE - (i + 1) * c.t;
      const jx = k === 'doc' ? [0, 1.5, -1, 2, -1.5, .5, -2, 1, -.5, 1.5][i % 10] : k === 'training' ? [0, 3, -2, 2, -3, 1, -1][i % 7] : 0;
      const hw = k === 'training' ? c.hw - (i % 3) * 2 : c.hw;
      s += layer(k, i, CX + jx, y, hw, c.hd, c.t, i === n - 1);
      if (i === n - 1) s += topDecor(k, CX + jx, y, hw, c.hd, tone, extra);
    }
    if (n === 0) s += topDecor(k, CX, BASE, c.hw, c.hd, tone, extra).replace(/class="(ln|tape|tick[^"]*)"/g, 'class="$1" opacity="0"');
    return s;
  }

  function render(root) {
    (root || document).querySelectorAll('svg[data-stack]').forEach(el => {
      el.setAttribute('viewBox', `0 0 ${W} ${H}`);
      el.classList.add('tone-' + (el.dataset.tone || 'good'));
      el.innerHTML = svg(el.dataset.stack, el.dataset.pct === '' ? null : el.dataset.pct, el.dataset.tone || 'good', +(el.dataset.extra || 0));
    });
  }
  window.QmsStacks = { svg, render };
  if (document.readyState !== 'loading') render(); else document.addEventListener('DOMContentLoaded', () => render());
})();
