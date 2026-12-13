/* QMS-style login extras: Ship Code lockup + globe language menu for the phone compact bar,
   and the TH/EN control moved to the top of the form column. Needs #sl-page (Login + SelectWarehouse). */
(function(){var p=document.getElementById('sl-page');if(!p)return;var app=p.getAttribute('data-app');var oms=app==='oms';
var c=oms?'#DB2777':'#6D28D9',c2=oms?'#F472B6':'#A78BFA';
var right=p.querySelector('.sl-right'),brand=p.querySelector('.sl-brand'),left=p.querySelector('.sl-left'),lang=p.querySelector('.sl-lang');
// lockup: S mark + "Ship Code" + product under it (same as the QMS logo lockup)
var lk=document.createElement('div');lk.className='sl-lockup';
lk.innerHTML='<div style="display:flex;align-items:center;gap:8px"><svg viewBox="8 8 48 48" width="30" height="30"><path d="M14 10 L54 10 L47 19 L23 19 L23 24 L50 35 L50 38.5 L34.5 54 L10 54 L17 45 L41 45 L41 40 L14 29 Z" fill="#fff"/><path d="M50 42.2 L50 54 L38.2 54 Z" fill="'+c2+'"/></svg><div style="line-height:1"><div style="font:800 19px \'Plus Jakarta Sans\',sans-serif;color:#fff;letter-spacing:-.4px">Ship Code</div><div style="font:700 8.5px \'JetBrains Mono\',monospace;letter-spacing:.3em;color:'+c2+';text-align:right;margin-top:2px">'+(oms?'OMS':'WMS')+'</div></div></div>';
brand.insertBefore(lk,brand.firstChild);
// globe button + menu in the bar
var g=document.createElement('button');g.type='button';g.className='sl-gbtn';g.innerHTML='<i class="ti ti-world" style="font-size:19px"></i>';right.appendChild(g);
var m=document.createElement('div');m.className='sl-gmenu';function paint(){var en=lang.querySelector('[data-lang=en]').classList.contains('on');
 m.innerHTML='<button data-l="th" class="'+(en?'':'on')+'"><b>TH</b>ภาษาไทย'+(en?'':'<i class="ti ti-check"></i>')+'</button><button data-l="en" class="'+(en?'on':'')+'"><b>EN</b>English'+(en?'<i class="ti ti-check"></i>':'')+'</button>'}
paint();p.appendChild(m);
g.addEventListener('pointerdown',function(e){e.preventDefault()});
g.addEventListener('click',function(e){e.stopPropagation();paint();m.classList.toggle('open')});
m.addEventListener('pointerdown',function(e){e.preventDefault()});
m.addEventListener('click',function(e){var b=e.target.closest('button');if(!b)return;lang.querySelector('[data-lang='+b.dataset.l+']').click();paint();setTimeout(function(){m.classList.remove('open')},350)});
document.addEventListener('click',function(e){if(!m.contains(e.target)&&e.target!==g)m.classList.remove('open')});
// move lang control under the banner (top of the form column)
left.insertBefore(lang,left.firstChild);
})();
