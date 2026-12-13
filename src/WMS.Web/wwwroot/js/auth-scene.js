/* Animated isometric scene for the shared login (2026-12-13). Original artwork drawn in SVG.
   WMS: racks, AMRs on routes, conveyor, pallets. OMS: order cards flowing from sales channels
   into a hub, packing stations, conveyor to a delivery van. One 8-second loop; redrawn ~24 fps
   while visible, a single still frame when the user prefers reduced motion. */
(function () {
'use strict';
var host = document.getElementById('sl-scene');
if (!host) return;
var K = (document.querySelector('.sl-page') || document.body).getAttribute('data-app') === 'oms' ? 'oms' : 'wms';
var P = K === 'oms' ? { c: '#DB2777', c2: '#F472B6' } : { c: '#6D28D9', c2: '#A78BFA' };
// ---------- isometric scene
const S=34, OX=405, OY=335;
const iso=(x,y,z=0)=>[OX+(x-y)*S*0.866, OY+(x+y)*S*0.5 - z*S];
const pts=a=>a.map(p=>iso(...p).map(v=>v.toFixed(1)).join(',')).join(' ');
const poly=(a,f,ex='')=>`<polygon points="${pts(a)}" fill="${f}" ${ex}/>`;
function cub(x,y,z,w,d,h,c,ex=''){return poly([[x,y+d,z],[x+w,y+d,z],[x+w,y+d,z+h],[x,y+d,z+h]],c[1],ex)+poly([[x+w,y,z],[x+w,y+d,z],[x+w,y+d,z+h],[x+w,y,z+h]],c[2],ex)+poly([[x,y,z+h],[x+w,y,z+h],[x+w,y+d,z+h],[x,y+d,z+h]],c[0],ex)}
const BOX=['#D5DDEB','#8F9CB5','#B0BCD1'], PAR=['#E4C9A0','#B08B5C','#CBA877'], DARK=['#2A3B5C','#16243D','#1E2E4B'], MET=['#5F6F8C','#3A4864','#4A5A78'], WHITE=['#F1F5FA','#B7C2D4','#D3DBE7'];
const lerp=(a,b,t)=>a+(b-a)*t;
function along(path,t){ // closed polyline path in floor coords, t 0..1 -> [x,y,dir]
 const seg=[];let L=0;for(let i=0;i<path.length;i++){const a=path[i],b=path[(i+1)%path.length];const l=Math.hypot(b[0]-a[0],b[1]-a[1]);seg.push([a,b,l]);L+=l}
 let d=((t%1)+1)%1*L;for(const [a,b,l] of seg){if(d<=l){const k=d/l;return [lerp(a[0],b[0],k),lerp(a[1],b[1],k),Math.abs(b[0]-a[0])>Math.abs(b[1]-a[1])?'x':'y']}d-=l}return [path[0][0],path[0][1],'x']}
function amr(x,y,dir,load,acc,t,ph){const w=dir=='x'?.8:.55,d=dir=='x'?.55:.8;let s=cub(x-w/2,y-d/2,0,w,d,.22,WHITE);
 const [lx,ly]=iso(x,y,.23);s+=`<ellipse cx="${lx}" cy="${ly}" rx="7" ry="3.5" fill="${acc}" opacity=".9"/>`;
 if(load)s+=cub(x-.25,y-.22,.22,.5,.44,.4,load);
 const [wx,wy]=iso(x,y,load?.95:.6);const q=((t*2+ph)%1);
 for(let i=0;i<2;i++){const r=5+i*5+q*4;s+=`<path d="M${wx-r} ${wy-r*.2} Q${wx} ${wy-r*1.1} ${wx+r} ${wy-r*.2}" stroke="${acc}" stroke-width="1.6" fill="none" opacity="${(1-q)*(1-i*.35)}"/>`}
 return s}
function scene(t){
 const A=P.c2;let back='',items=[];const W=13,D=11;
 // background grid + circuit
 let bg='';for(let i=-6;i<=24;i++){const a=iso(i,-6),b=iso(i,20);bg+=`<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="#2A4066" stroke-opacity=".25"/>`;const c=iso(-6,i),e=iso(24,i);bg+=`<line x1="${c[0]}" y1="${c[1]}" x2="${e[0]}" y2="${e[1]}" stroke="#2A4066" stroke-opacity=".25"/>`}
 const traces=[[[13.6,3],[17,3],[17,0],[21,0]],[[13.6,8],[16,8],[16,12],[20,12]],[[4,11.6],[4,14],[0,14],[0,18]],[[9,11.6],[9,16],[13,16]],[[-0.6,5],[-4,5],[-4,1]]];
 traces.forEach((tr,i)=>{bg+=`<polyline points="${pts(tr)}" fill="none" stroke="${A}" stroke-opacity=".35" stroke-width="1.3"/>`;const e=iso(...tr[tr.length-1]);bg+=`<circle cx="${e[0]}" cy="${e[1]}" r="3" fill="${A}" opacity=".7"/>`;
  const p=along([...tr,...tr.slice(1,-1).reverse()],(t+i*.21)%1);const q=iso(p[0],p[1]);bg+=`<circle cx="${q[0]}" cy="${q[1]}" r="2.6" fill="#fff"/><circle cx="${q[0]}" cy="${q[1]}" r="7" fill="${A}" opacity=".35"/>`});
 // slab
 back+=poly([[0,D,-.5],[W,D,-.5],[W,D,0],[0,D,0]],'#0E1B30')+poly([[W,0,-.5],[W,D,-.5],[W,D,0],[W,0,0]],'#13223B')+poly([[0,0,0],[W,0,0],[W,D,0],[0,D,0]],'#1A2A46');
 for(let i=1;i<W;i++){const a=iso(i,0),b=iso(i,D);back+=`<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="#2B3F63" stroke-opacity=".5"/>`}
 for(let i=1;i<D;i++){const a=iso(0,i),b=iso(W,i);back+=`<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="#2B3F63" stroke-opacity=".5"/>`}
 // walls (back)
 back+=poly([[0,0,0],[W,0,0],[W,0,3.4],[0,0,3.4]],'#14233D',`fill-opacity=".92"`)+poly([[0,0,0],[0,D,0],[0,D,3.4],[0,0,3.4]],'#101D33',`fill-opacity=".92"`);
 back+=`<polyline points="${pts([[0,D,3.4],[0,0,3.4],[W,0,3.4]])}" fill="none" stroke="${A}" stroke-width="2" stroke-opacity=".8"/>`;
 // wall lights + holo panel + dock door
 [[2.5],[6.5],[10.5]].forEach(([x])=>{back+=poly([[x,0,2.9],[x+1.4,0,2.9],[x+1.4,0,3.05],[x,0,3.05]],'#E0F2FE',`opacity=".9"`)});
 back+=poly([[0,7.2,0],[0,9.6,0],[0,9.6,2.2],[0,7.2,2.2]],'#0B1527')+[.5,1,1.5].map(z=>`<polyline points="${pts([[0,7.2,z],[0,9.6,z]])}" stroke="#2B3F63"/>`).join('');
 back+=poly([[0,7.2,2.3],[0,9.6,2.3],[0,9.6,2.45],[0,7.2,2.45]],A,`opacity="${.5+.5*Math.abs(Math.sin(t*Math.PI*2))}"`);
 const hp=[[8.3,0,1.3],[11.3,0,1.3],[11.3,0,2.6],[8.3,0,2.6]];back+=poly(hp,A,`fill-opacity=".14" stroke="${A}" stroke-opacity=".7"`);
 for(let i=0;i<6;i++){const h=.25+.75*Math.abs(Math.sin(i*1.7+t*Math.PI*2*(i%2?1:-1)))*.9;back+=poly([[8.6+i*.42,0,1.45],[8.9+i*.42,0,1.45],[8.9+i*.42,0,1.45+h*.95],[8.6+i*.42,0,1.45+h*.95]],A,`fill-opacity=".75"`)}
 // routes (dashed, flowing)
 const R1=[[1.2,1.3],[11.8,1.3],[11.8,4.4],[1.2,4.4]], R2=[[1.2,4.4],[9.6,4.4],[9.6,9.9],[1.2,9.9]], R3=[[3.6,6.4],[8.4,6.4],[8.4,8.4],[3.6,8.4]];
 [R1,R2].forEach((r,i)=>{back+=`<polygon points="${pts(r)}" fill="none" stroke="${A}" stroke-opacity=".55" stroke-width="2" stroke-dasharray="7 9" stroke-dashoffset="${-t*64*(i?1:-1)}"/>`});
 back+=`<polygon points="${pts(R3)}" fill="none" stroke="#38BDF8" stroke-opacity=".45" stroke-width="1.6" stroke-dasharray="4 8" stroke-dashoffset="${t*48}"/>`;
 // floor markers
 [[1.2,1.3],[11.8,1.3],[11.8,4.4],[1.2,4.4],[9.6,9.9],[1.2,9.9],[9.6,4.4]].forEach(p=>{const q=iso(...p);back+=`<circle cx="${q[0]}" cy="${q[1]}" r="4" fill="${A}"/><ellipse cx="${q[0]}" cy="${q[1]}" rx="${10+6*((t*2)%1)}" ry="${5+3*((t*2)%1)}" fill="none" stroke="${A}" opacity="${1-((t*2)%1)}"/>`});
 const add=(x,y,svg)=>items.push({k:x+y,svg});
 if(K=='wms'){
  // racks: rows at y=2.4 and y=5.5 (bays of 1)
  const rack=(x,y,seed)=>{let s='';const levels=[0,.85,1.7,2.55];
   levels.forEach((z,li)=>{s+=cub(x,y,z,1,.9,.06,MET);if(li<3)[0,.5].forEach((o,j)=>{if((seed*7+li*3+j)%5!=0)s+=cub(x+.07+o,y+.15,z+.06,.4,.6,.5+((seed+li+j)%3)*.08,BOX)})});
   [[x,y+.9],[x+1,y+.9]].forEach(([px,py])=>{const a=iso(px,py,0),b=iso(px,py,2.65);s+=`<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="#7B8BA8" stroke-width="2"/>`});return s};
  for(let i=0;i<4;i++)add(2+i,2.3+.9,rack(2+i,2.3,i));for(let i=0;i<3;i++)add(7+i,2.3+.9,rack(7+i,2.3,i+4));
  for(let i=0;i<4;i++)add(2+i,5.3+.9,rack(2+i,5.3,i+2));
  // conveyor along y at x=11
  for(let j=0;j<5;j++){const y=5.2+j;add(11.6,y+1,cub(11,y,0,.9,1,.45,MET)+cub(11,y,.45,.9,1,.06,DARK))}
  const cv=[];for(let j=0;j<4;j++){const yy=5.2+((j*1.25+t*5)%5);cv.push(yy)}
  cv.forEach(yy=>add(11.5,yy+.7,cub(11.2,yy,.51,.5,.5,.4,PAR)));
  add(11.9,5.2,cub(10.8,4.6,0,1.3,.8,1.6,WHITE)+poly([[10.8,5.4,.8],[11.5,5.4,.8],[11.5,5.4,1.4],[10.8,5.4,1.4]],'#0B1527')+poly([[10.9,5.4,1],[11.4,5.4,1],[11.4,5.4,1.25],[10.9,5.4,1.25]],A,`opacity="${.6+.4*Math.sin(t*Math.PI*4)}"`));
  // pallets front
  [[4.2,9.6],[5.6,9.6]].forEach(([x,y])=>{let s=cub(x,y,0,1.2,1,.15,PAR);for(let a=0;a<2;a++)for(let b=0;b<2;b++)for(let c=0;c<2;c++)s+=cub(x+.05+a*.55,y+.05+b*.45,.15+c*.42,.5,.42,.4,BOX);add(x+1.2,y+1,s)});
  add(7.8,10.6,cub(7,9.8,0,1.2,1,.15,PAR)+cub(7.1,9.9,.15,1,.8,.6,BOX));
  // AMRs
  [[R1,0,PAR,0],[R1,.5,null,.3],[R2,.15,BOX,.6],[R2,.65,PAR,.1],[R3,.3,null,.8]].forEach(([r,o,ld,ph],i)=>{const [x,y,dir]=along(r,(t+o)%1);add(x,y+.3,amr(x,y,dir,ld,A,t,ph))});
 } else {
  // OMS: order hub + packing stations + outbound
  // hub tower
  add(6.4,4.9,cub(5.4,3.9,0,1,1,2.6,DARK)+poly([[5.4,4.9,.4],[6.4,4.9,.4],[6.4,4.9,2.3],[5.4,4.9,2.3]],'#0B1527')+[0,1,2,3,4].map(i=>poly([[5.55,4.9,.6+i*.33],[6.25,4.9,.6+i*.33],[6.25,4.9,.75+i*.33],[5.55,4.9,.75+i*.33]],A,`opacity="${.35+.65*Math.abs(Math.sin(t*Math.PI*2+i))}"`)).join('')+`<polyline points="${pts([[5.4,3.9,2.6],[6.4,3.9,2.6],[6.4,4.9,2.6]])}" stroke="${A}" stroke-width="2" fill="none"/>`);
  // floating order cards flowing from channels into hub
  const chans=[[1.6,1.6],[5.9,0.9],[10.6,1.6]];
  chans.forEach(([x,y],i)=>{const [cx,cy]=iso(x,y,3.4);const col=['#F97316','#2563EB','#111827'][i];
   back+=`<g><rect x="${cx-26}" y="${cy-18}" width="52" height="36" rx="7" fill="#0F1C33" stroke="${A}" stroke-opacity=".7"/><rect x="${cx-18}" y="${cy-9}" width="14" height="14" rx="3" fill="${col}"/><rect x="${cx}" y="${cy-8}" width="16" height="4" rx="2" fill="#CBD5E1"/><rect x="${cx}" y="${cy}" width="11" height="4" rx="2" fill="#64748B"/></g>`;
   for(let k=0;k<2;k++){const q=((t+k*.5+i*.17)%1);const p0=iso(x,y,3.1),p1=iso(5.9,4.4,2.75);const px=lerp(p0[0],p1[0],q),py=lerp(p0[1],p1[1],q)-Math.sin(q*Math.PI)*24;
    back+=`<line x1="${p0[0]}" y1="${p0[1]}" x2="${p1[0]}" y2="${p1[1]}" stroke="${A}" stroke-opacity=".18" stroke-dasharray="3 5"/><g transform="translate(${px},${py})" opacity="${q<.9?1:(1-q)*10}"><rect x="-11" y="-7" width="22" height="14" rx="3" fill="#fff"/><rect x="-7" y="-3" width="9" height="2.4" rx="1" fill="${P.c}"/><rect x="-7" y="1" width="13" height="2.4" rx="1" fill="#94A3B8"/></g>`}});
  // packing stations
  [[2,6.6],[2,8.6],[8.6,6.6]].forEach(([x,y],i)=>{let s=cub(x,y,0,1.6,.9,.75,WHITE)+cub(x+.15,y+.1,.75,.5,.4,.35,PAR)+cub(x+.8,y+.15,.75,.4,.35,.25,PAR);
   const [sx,sy]=iso(x+1.3,y+.2,1.35);s+=`<rect x="${sx-12}" y="${sy-9}" width="24" height="17" rx="2" fill="#0B1527" stroke="${A}" stroke-opacity=".8"/><rect x="${sx-8}" y="${sy-4}" width="${6+10*Math.abs(Math.sin(t*Math.PI*2+i))}" height="3" fill="${A}"/>`;add(x+1.6,y+.9,s)});
  // conveyor to dock along y at x=11
  for(let j=0;j<6;j++){const y=3.6+j;add(11.6,y+1,cub(11,y,0,.9,1,.45,MET)+cub(11,y,.45,.9,1,.06,DARK))}
  for(let j=0;j<5;j++){const yy=3.6+((j*1.2+t*6)%6);add(11.5,yy+.7,cub(11.2,yy,.51,.5,.45,.32,PAR)+poly([[11.25,yy+.45,.6],[11.6,yy+.45,.6],[11.6,yy+.45,.7],[11.25,yy+.45,.7]],'#fff',`opacity=".8"`))}
  // delivery van at the front-right
  add(12.6,10.8,cub(10.6,9.8,0,2,1,.25,DARK)+cub(10.6,9.8,.25,1.4,1,1.1,WHITE)+cub(12,9.8,.25,.6,1,.75,WHITE)+poly([[12.6,9.85,.6],[12.6,10.75,.6],[12.6,10.75,.95],[12.6,9.85,.95]],'#1E293B')+poly([[10.7,10.8,.55],[11.9,10.8,.55],[11.9,10.8,.75],[10.7,10.8,.75]],A));
  // parcels stack
  add(5.4,10.6,cub(4.2,9.6,0,1.2,1,.15,PAR)+[0,1].map(a=>[0,1].map(b=>cub(4.25+a*.58,9.65+b*.47,.15,.52,.42,.38,PAR)).join('')).join(''));
  // AMRs carrying parcels
  [[R1,0,PAR,0],[R1,.5,PAR,.3],[R2,.2,PAR,.6],[R2,.7,null,.1]].forEach(([r,o,ld,ph])=>{const [x,y,dir]=along(r,(t+o)%1);add(x,y+.3,amr(x,y,dir,ld,A,t,ph))});
 }
 items.sort((a,b)=>a.k-b.k);
 return `<svg class="sl-scene" viewBox="0 0 880 810" preserveAspectRatio="xMidYMid meet" aria-hidden="true"><defs><radialGradient id="glow" cx="50%" cy="50%" r="50%"><stop offset="0" stop-color="${A}" stop-opacity=".22"/><stop offset="1" stop-color="${A}" stop-opacity="0"/></radialGradient></defs>
 <g><ellipse cx="${OX}" cy="${OY+170}" rx="430" ry="260" fill="url(#glow)"/>${bg}${back}${items.map(i=>i.svg).join('')}</g></svg>`}

var LOOP = 8000, FRAME = 1000 / 24, last = 0, t0 = performance.now();
function draw(t) { host.innerHTML = scene(t); }
var reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
if (reduce) { draw(0.12); return; }
function tick(now) {
  if (now - last >= FRAME) { last = now; draw(((now - t0) % LOOP) / LOOP); }
  requestAnimationFrame(tick);
}
requestAnimationFrame(tick);
})();
