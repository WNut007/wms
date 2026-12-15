// Scan-to-pack station (Alpine). Every action = one JSON call that returns the whole screen state.
// Keyboard first: the scan box keeps focus; F-keys / Alt / Ctrl for actions (letters belong to the scanner).
window.packApp = function (boot) {
  const csrf = document.querySelector('meta[name="csrf"]')?.content || '';
  let device = '';
  try { device = localStorage.getItem('wms.pack.device') || ''; if (!device) { device = crypto.randomUUID(); localStorage.setItem('wms.pack.device', device); } } catch (e) { }
  const CMD = { '#CMD:NEWBOX': 'newBox', '#CMD:CLOSEBOX': 'closeBox', '#CMD:CLOSEORDER': 'closeOrder', '#CMD:REPRINT': 'reprint', '#CMD:SHORT': 'shortClose' };

  return {
    station: boot.station, stations: boot.stations, canSettings: boot.canSettings,
    task: boot.task || null, st: null, viewCarton: null, cartons: [],
    scan: '', queue: [], busy: false, loading: false, slow: false, _lt: null, _st: null,
    showDone: localStorage.getItem('wms.pack.showDone') === '1',
    serialFor: null, serialForCode: '', pendingScan: null, lastHit: null, selRow: -1,
    dlg: '', boxMode: 'open', boxSel: 0, weight: '', p1: true, p2: true, closeErr: '',
    shortReason: '', react: { serial: null, kind: 'CustomerReturn', reason: '' }, ctl: { q: '', rows: [], k: 0, busy: false },
    paused: false, cam: { state: 'off', stream: null, rec: null, chunks: [], startedAt: 0, sec: 0, task: null, timer: null },
    toast: '', _tt: null,
    max: document.body.classList.contains('pk-max'), _fsTried: false,

    init() {
      window.addEventListener('keydown', e => this.onKey(e), true);
      // Remembered full-screen: the browser only allows fullscreen after a user gesture, so ask once on the first key/click.
      const fsOnce = e => { if (e.key === 'Escape') return; if (this.max && !this._fsTried) { this._fsTried = true; this.enterFs(); } };
      window.addEventListener('keydown', fsOnce, true); window.addEventListener('pointerdown', fsOnce, true);
      document.addEventListener('click', e => { if (!e.target.closest('input,select,textarea,button,a,.mdl-box,.cdd')) this.focus(); });
      if (this.task) this.call('GET', '/PackStation/State?task=' + this.task);
      this.$nextTick(() => this.focus());
      setInterval(() => { if (this.cam.rec) this.cam.sec = Math.floor((Date.now() - this.cam.startedAt) / 1000); }, 1000);
    },

    // ---------- helpers ----------
    focus() { if (!this.dlg && !this.paused) this.$nextTick(() => this.$refs.scan?.focus()); },
    n(v) { return (Math.round((+v || 0) * 100) / 100).toLocaleString('en-US', { maximumFractionDigits: 2 }); },
    fmtT(d) { if (!d) return ''; const x = new Date(d.endsWith?.('Z') ? d : d + 'Z'); return x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit', second: '2-digit' }); },
    mmss(s) { return String(Math.floor(s / 60)).padStart(2, '0') + ':' + String(s % 60).padStart(2, '0'); },
    say(m) { this.toast = m; clearTimeout(this._tt); this._tt = setTimeout(() => this.toast = '', 3500); },
    beep(ok) {
      try {
        const a = this._ac || (this._ac = new (window.AudioContext || window.webkitAudioContext)());
        const o = a.createOscillator(), g = a.createGain(); o.connect(g); g.connect(a.destination);
        o.frequency.value = ok ? 1250 : 220; o.type = ok ? 'sine' : 'square'; g.gain.value = .08;
        o.start(); o.stop(a.currentTime + (ok ? .07 : .35));
      } catch (e) { }
    },

    get order() { return this.st?.order || null; },
    get open() { return !!this.order && this.order.status === 'Pending'; },
    get carton() { return this.st?.carton || null; },
    get cartonOpen() { return this.carton?.status === 'Open'; },
    get fb() { return this.st?.feedback || { ok: true, kind: 'idle', message: '' }; },
    get lines() { return (this.st?.lines || []); },
    get visibleLines() { return this.lines.filter(l => this.showDone || l.remaining > 0 || l.productId === this.lastHit); },
    get hiddenCount() { return this.lines.length - this.visibleLines.length; },
    get pct() { const t = this.st?.totalPieces || 0; return t ? Math.min(100, Math.round(100 * (this.st.packedPieces || 0) / t)) : 0; },
    get remainingAll() { return Math.max(0, (this.st?.totalPieces || 0) - (this.st?.packedPieces || 0)); },
    get boxes() { return (this.st?.boxes || []).filter(b => b.allowed); },
    get settings() { return this.st?.settings || {}; },
    get wantVideo() { return this.open && this.settings.proofMode === 'Video'; },
    get navIdx() { return this.cartons.findIndex(c => c.id === this.carton?.id); },
    boxDims(b) { return [b.internalLengthCm, b.internalWidthCm, b.internalHeightCm].filter(x => x).map(x => +x).join('×'); },
    lineState(l) { return l.remaining <= 0 ? ['ok', 'ครบ'] : l.packedSoFar > 0 ? ['warn', 'ยังไม่ครบ'] : ['mute', 'รอแพ็ก']; },
    ownerAv() { return (this.order?.ownerCode || '—').slice(0, 3).toUpperCase(); },
    ch() { return this.order ? window.shipBadge.channel(this.order.channelCode, this.order.channelName) : ''; },
    cr() { return this.order?.carrierName ? window.shipBadge.carrier(this.order.carrierName) : '<span style="color:var(--text-muted)">—</span>'; },
    deadline() {
      const d = this.order?.shipByDeadline; if (!d) return '';
      const x = new Date(d.endsWith?.('Z') ? d : d + 'Z'), now = new Date();
      const same = x.toDateString() === now.toDateString();
      return (same ? 'วันนี้ ' : x.toLocaleDateString('th-TH', { day: 'numeric', month: 'short' }) + ' ') + x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' });
    },
    serialsOf(it) { return (it.serials || '').split(',').filter(Boolean); },
    fbClass() { const k = this.fb.kind; if (k === 'idle' || k === 'cartonView' || k === 'opened' || k === 'voided') return 'info'; if (k === 'needSerial' || k === 'needCarton' || k === 'short') return 'warn'; return this.fb.ok ? 'ok' : 'err'; },
    fbIcon() { const k = this.fb.kind; return { needSerial: 'ti-hash', needCarton: 'ti-package-import', orderClosed: 'ti-circle-check', short: 'ti-alert-triangle', cartonView: 'ti-package', opened: 'ti-package', voided: 'ti-trash' }[k] || (this.fb.ok ? 'ti-circle-check' : 'ti-alert-octagon'); },

    // ---------- server ----------
    async call(method, url, body) {
      this.busy = true; this.slow = false;
      clearTimeout(this._lt); clearTimeout(this._st);
      this._lt = setTimeout(() => this.loading = true, 150);
      this._st = setTimeout(() => this.slow = true, 10000);
      try {
        const r = await fetch(url, {
          method, headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf, 'X-Pack-Device': device },
          body: body ? JSON.stringify(body) : undefined,
        });
        if (r.status === 403) { this.say('ไม่มีสิทธิ์ทำรายการนี้'); this.beep(false); return null; }
        if (!r.ok) { this.say('ทำรายการไม่สำเร็จ (' + r.status + ') ลองใหม่อีกครั้ง'); this.beep(false); return null; }
        if (r.status === 204) return true;
        const s = await r.json();
        if (s && 'feedback' in s) this.apply(s);
        return s;
      } catch (e) {
        this.say('เชื่อมต่อเซิร์ฟเวอร์ไม่ได้ ลองใหม่อีกครั้ง'); this.beep(false); return null;
      } finally {
        clearTimeout(this._lt); clearTimeout(this._st);
        this.busy = false; this.loading = false; this.slow = false;
      }
    },
    apply(s) {
      const prevTask = this.task, prevCount = this.st?.cartonCount;
      this.st = s;
      this.task = s.order?.packTaskId || this.task;
      const f = s.feedback || {};
      if (f.kind !== 'idle') this.beep(f.ok);
      this.lastHit = f.ok && f.productId ? f.productId : (f.kind === 'cartonView' ? this.lastHit : null);
      if (f.kind === 'needSerial') { this.serialFor = f.productId; this.serialForCode = f.productCode || ''; }
      else if (f.kind !== 'error' || !this.serialFor) { this.serialFor = null; this.serialForCode = ''; }
      if (f.kind === 'needCarton') this.openBoxDlg('open');
      if (f.kind === 'serialShipped' && f.serial) { this.react = { serial: f.serial, kind: 'CustomerReturn', reason: '' }; this.dlg = 'react'; }
      if (f.kind === 'short') { this.shortReason = ''; this.dlg = 'short'; }
      if (f.kind === 'needBox') this.openBoxDlg('change');
      if (f.kind === 'needWeight') { this.closeErr = f.message; this.dlg = 'close'; }
      if (f.printCartonId && (f.printManifest || f.printCaseMark)) this.print(f.printCartonId, this._p1 ?? f.printManifest, this._p2 ?? f.printCaseMark);
      this._p1 = this._p2 = undefined;
      if (this.carton && this.carton.status === 'Open') this.viewCarton = null;
      if (prevTask !== this.task || prevCount !== s.cartonCount) this.loadCartons();
      if (s.order) this.updateCrumb(); else document.getElementById('crumbExtra').innerHTML = '';
      this.syncCamera(f);
      if (f.kind === 'orderClosed') this.selRow = -1;
      this.focus();
    },
    updateCrumb() { const el = document.getElementById('crumbExtra'); if (el) el.innerHTML = '<i class="ti ti-chevron-right"></i><span class="mono">' + this.order.soNumber + '</span>'; },
    async loadCartons(q) {
      if (!this.task) { this.cartons = []; return; }
      const r = await fetch('/PackStation/Cartons?task=' + this.task + (q ? '&q=' + encodeURIComponent(q) : ''));
      if (!r.ok) return;
      const rows = await r.json();
      if (q !== undefined) return rows;
      this.cartons = rows.slice().sort((a, b) => a.seq - b.seq);
    },

    // ---------- scanning ----------
    submitScan() {
      const v = this.scan.trim(); this.scan = '';
      if (!v) { if (this.dlg === '' && this.fb.kind === 'needCarton') this.openBoxDlg('open'); return; }
      const cmd = CMD[v.toUpperCase()];
      if (cmd) { this[cmd](); return; }
      this.queue.push(v); this.drain();
    },
    async drain() {
      if (this.busy) return;
      while (this.queue.length) {
        const v = this.queue.shift();
        if (this.paused) { this.paused = false; }
        const s = await this.call('POST', '/PackStation/Scan', { task: this.open ? this.task : (this.order ? this.task : null), carton: this.viewCarton, value: v, serialFor: this.serialFor });
        if (s?.feedback?.kind === 'needCarton') { this.pendingScan = v; this.queue = []; break; }
      }
    },

    // ---------- cartons ----------
    openBoxDlg(mode) {
      if (!this.open) return;
      this.boxMode = mode;
      const cur = this.boxes.findIndex(b => b.id === this.carton?.boxTypeId);
      this.boxSel = cur >= 0 ? cur : 0;
      this.dlg = 'box';
    },
    async pickBox(i) {
      const b = this.boxes[i]; if (!b) return;
      this.dlg = '';
      if (this.boxMode === 'change' && this.cartonOpen) {
        await this.call('POST', '/PackStation/ChangeBox', { carton: this.carton.id, box: b.id });
        if (this._closeAfterBox) { this._closeAfterBox = false; this.closeBox(); }
        return;
      }
      if (this.settings.proofMode === 'Video' && this.settings.proofRequired && this.cam.state !== 'ok' && this.cam.state !== 'rec') {
        this.say('ต้องมีกล้องก่อนเริ่มแพ็ก (ตั้งค่าบังคับวิดีโอ)'); this.beep(false); return;
      }
      const s = await this.call('POST', '/PackStation/OpenCarton', { task: this.task, box: b.id });
      if (s && this.pendingScan && this.cartonOpen) { const v = this.pendingScan; this.pendingScan = null; this.queue.push(v); this.drain(); }
    },
    newBox() { if (!this.open) return; if (this.cartonOpen && !(this.st.items || []).length) { this.say('กล่องปัจจุบันยังว่างอยู่'); return; } this.openBoxDlg('open'); },
    changeBox() { if (this.cartonOpen) this.openBoxDlg('change'); },
    closeBox() {
      if (!this.cartonOpen) return;
      this.weight = this.carton.weightKg ? String(+this.carton.weightKg) : '';
      this.p1 = this.settings.autoPrintManifest !== false; this.p2 = this.settings.autoPrintCaseMark !== false;
      this.closeErr = ''; this.dlg = 'close';
      this.$nextTick(() => this.$refs.wt?.focus());
    },
    async confirmClose() {
      const w = this.weight === '' ? null : +this.weight;
      if (w !== null && (isNaN(w) || w < 0)) { this.closeErr = 'น้ำหนักไม่ถูกต้อง'; return; }
      this.dlg = ''; this._p1 = this.p1; this._p2 = this.p2;
      const s = await this.call('POST', '/PackStation/CloseCarton', { carton: this.carton.id, weight: w });
      if (s?.feedback?.kind === 'needBox') this._closeAfterBox = true;
    },
    async reopen() {
      const c = this.carton; if (!c || c.status !== 'Closed' || !this.open) return;
      if (this.st.openCartonCount > 0 && !this.cartonOpen) { this.say('ปิดกล่องที่เปิดอยู่ก่อน แล้วค่อยเปิดกล่องนี้แก้'); this.beep(false); return; }
      await this.call('POST', '/PackStation/Reopen', { carton: c.id });
    },
    reprint() { if (this.carton && this.carton.status === 'Closed') this.print(this.carton.id, true, true); },
    async view(id) {
      if (!id || !this.task) return;
      this.dlg = '';
      const s = await this.call('GET', '/PackStation/State?task=' + this.task + '&carton=' + id);
      if (s && s.carton?.status !== 'Open') this.viewCarton = id;
    },
    nav(d) {
      if (!this.cartons.length) return;
      let i = this.navIdx; i = i < 0 ? (d > 0 ? 0 : this.cartons.length - 1) : i + d;
      if (i < 0 || i >= this.cartons.length) return;
      this.view(this.cartons[i].id);
    },
    backToOpen() { this.viewCarton = null; if (this.task) this.call('GET', '/PackStation/State?task=' + this.task); },
    async adjust(it, delta) {
      if (!this.cartonOpen) return;
      const serials = this.serialsOf(it);
      if (serials.length && delta < 0) { this.say('สินค้ามี Serial · ยิง - แล้วยิง Serial ที่จะเอาออก'); return; }
      await this.call('POST', '/PackStation/Adjust', { carton: this.carton.id, line: it.packTaskLineId, delta });
    },

    // ---------- order ----------
    async closeOrder() {
      if (!this.open) return;
      if (!this.st.isComplete) { this.shortReason = ''; this.dlg = 'short'; return; }
      await this.call('POST', '/PackStation/CloseOrder', { task: this.task });
    },
    shortClose() { if (this.open) { this.shortReason = ''; this.dlg = 'short'; this.$nextTick(() => this.$refs.sr?.focus()); } },
    async confirmShort() {
      if (this.shortReason.trim().length < 3) return;
      this.dlg = '';
      await this.call('POST', '/PackStation/CloseOrder', { task: this.task, reason: this.shortReason.trim() });
    },
    async confirmReact() {
      const r = this.react; if (!r.serial || r.reason.trim().length < 3) return;
      this.dlg = '';
      const s = await this.call('POST', '/PackStation/Reactivate', { task: this.task, serial: r.serial.id, kind: r.kind, reason: r.reason.trim() });
      if (s?.feedback?.ok && s.feedback.kind === 'reactivated') {
        this.serialFor = r.serial.productId;
        this.queue.push(r.serial.serialNo); this.drain();
      }
    },

    // ---------- carton list (Ctrl+G) ----------
    async openList() {
      if (!this.task) return;
      this.ctl = { q: '', rows: this.cartons.slice().reverse(), k: 0, busy: false };
      this.dlg = 'list';
      this.$nextTick(() => this.$refs.cq?.focus());
    },
    async searchList() {
      this.ctl.busy = true;
      const rows = await this.loadCartons(this.ctl.q.trim());
      this.ctl.rows = rows || []; this.ctl.k = 0; this.ctl.busy = false;
    },

    // ---------- printing ----------
    print(cartonId, manifest, casemark) {
      const jobs = []; if (manifest) jobs.push('manifest'); if (casemark) jobs.push('casemark');
      const run = () => {
        const what = jobs.shift(); if (!what) return;
        const f = document.createElement('iframe');
        f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
        f.src = '/PackStation/Print/' + what + '/' + cartonId + '?auto=1';
        f.onload = () => { setTimeout(() => { f.remove(); run(); }, 1500); };
        document.body.appendChild(f);
        fetch('/PackStation/Printed', { method: 'POST', headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf }, body: JSON.stringify({ carton: cartonId, delta: 0, what }) });
      };
      run();
    },

    // ---------- camera / video proof ----------
    async ensureCamera() {
      if (this.cam.stream || this.cam.state === 'bad') return !!this.cam.stream;
      if (!navigator.mediaDevices?.getUserMedia || !window.MediaRecorder) { this.cam.state = 'bad'; return false; }
      try {
        this.cam.stream = await navigator.mediaDevices.getUserMedia({ video: { width: { ideal: 1280 }, height: { ideal: 720 } }, audio: !!this.settings.recordAudio });
        this.cam.state = 'ok';
        this.$nextTick(() => document.querySelectorAll('video.pk-live').forEach(v => { v.srcObject = this.cam.stream; v.play().catch(() => { }); }));
        return true;
      } catch (e) { this.cam.state = 'bad'; return false; }
    },
    async syncCamera(f) {
      if (f.kind === 'orderClosed') { this.stopAndUpload(); return; }
      if (!this.wantVideo) return;
      const ok = await this.ensureCamera();
      if (ok && !this.cam.rec && (this.st.cartonCount || 0) > 0 && this.open) this.startRec();
    },
    startRec() {
      const mime = ['video/webm;codecs=vp9', 'video/webm;codecs=vp8', 'video/webm'].find(m => MediaRecorder.isTypeSupported(m)) || '';
      const rec = new MediaRecorder(this.cam.stream, mime ? { mimeType: mime, videoBitsPerSecond: 1200000 } : undefined);
      this.cam.chunks = []; this.cam.task = this.task;
      rec.ondataavailable = e => { if (e.data.size) this.cam.chunks.push(e.data); };
      rec.start(5000);
      this.cam.rec = rec; this.cam.startedAt = Date.now(); this.cam.sec = 0; this.cam.state = 'rec';
    },
    stopAndUpload() {
      const rec = this.cam.rec; if (!rec) return;
      const task = this.cam.task, sec = Math.round((Date.now() - this.cam.startedAt) / 1000);
      rec.onstop = async () => {
        const blob = new Blob(this.cam.chunks, { type: 'video/webm' });
        this.cam.chunks = [];
        const fd = new FormData(); fd.append('file', blob, 'pack-' + task + '.webm'); fd.append('durationSec', sec);
        try {
          const r = await fetch('/PackTasks/UploadVideo/' + task, { method: 'POST', headers: { 'RequestVerificationToken': csrf }, body: fd });
          this.say(r.ok ? 'บันทึกวิดีโอแนบออเดอร์แล้ว' : 'อัปโหลดวิดีโอไม่สำเร็จ (' + r.status + ')');
        } catch (e) { this.say('อัปโหลดวิดีโอไม่สำเร็จ'); }
      };
      rec.stop(); this.cam.rec = null; this.cam.state = 'ok';
    },
    camLed() { return { rec: 'rec', ok: 'ok', bad: 'bad', off: 'off' }[this.cam.state] || 'off'; },
    camText() { return { rec: 'REC ' + this.mmss(this.cam.sec), ok: 'กล้องพร้อม', bad: 'กล้องใช้ไม่ได้', off: this.wantVideo ? 'รอกล้อง' : 'ไม่ใช้กล้อง' }[this.cam.state]; },

    // ---------- full screen (hide menu + top bar, browser fullscreen), remembered per station ----------
    maxKey() { return 'wms.pack.max.' + (this.station?.code || '-'); },
    enterFs() { try { const d = document.documentElement; if (!document.fullscreenElement && d.requestFullscreen) d.requestFullscreen({ navigationUI: 'hide' }).catch(() => { }); } catch (e) { } },
    toggleMax() {
      this.max = !this.max; this._fsTried = true;
      document.body.classList.toggle('pk-max', this.max);
      try { localStorage.setItem(this.maxKey(), this.max ? '1' : '0'); } catch (e) { }
      if (this.max) this.enterFs();
      else if (document.fullscreenElement) document.exitFullscreen?.().catch(() => { });
      this.focus();
    },

    // ---------- keyboard ----------
    onKey(e) {
      const k = e.key;
      if (e.target?.closest?.('.pkc')) return; // the station combo handles its own keys
      if (this.paused) { if (k === 'Enter' || k === 'Escape') { this.paused = false; this.focus(); e.preventDefault(); } return; }
      if (k === 'F1') { e.preventDefault(); this.dlg = this.dlg === 'help' ? '' : 'help'; if (!this.dlg) this.focus(); return; }
      if (this.dlg) return this.dlgKey(e);
      const inScan = document.activeElement === this.$refs.scan;
      if (e.altKey && (k === 'ArrowLeft' || k === 'ArrowRight')) { e.preventDefault(); this.nav(k === 'ArrowLeft' ? -1 : 1); return; }
      if (e.altKey && (k === 'p' || k === 'P')) { e.preventDefault(); this.paused = true; return; }
      if (e.ctrlKey && (k === 'g' || k === 'G')) { e.preventDefault(); this.openList(); return; }
      if (k === 'F4' && !e.altKey) { e.preventDefault(); this.toggleMax(); return; }
      const fn = { F2: 'changeBox', F3: 'toggleDone', F6: 'reopen', F7: 'reprint', F8: 'newBox', F9: 'closeBox' }[k];
      if (fn) { e.preventDefault(); this[fn](); return; }
      if (k === 'F10') { e.preventDefault(); e.shiftKey ? this.shortClose() : this.closeOrder(); return; }
      if (k === 'Escape') {
        e.preventDefault();
        if (this.serialFor) { this.serialFor = null; this.serialForCode = ''; this.say('ยกเลิกการรอ Serial'); }
        else if (this.viewCarton) this.backToOpen();
        this.scan = ''; this.selRow = -1; this.focus(); return;
      }
      const items = this.st?.items || [];
      if (inScan && this.scan === '' && items.length && this.cartonOpen) {
        if (k === 'ArrowDown' || k === 'ArrowUp') { e.preventDefault(); this.selRow = Math.max(0, Math.min(items.length - 1, this.selRow + (k === 'ArrowDown' ? 1 : -1))); return; }
        if (this.selRow >= 0 && (k === '+' || k === '=')) { e.preventDefault(); this.adjust(items[this.selRow], 1); return; }
        if (this.selRow >= 0 && k === '-') { e.preventDefault(); this.adjust(items[this.selRow], -1); return; }
        if (this.selRow >= 0 && k === 'Delete') { e.preventDefault(); this.adjust(items[this.selRow], -items[this.selRow].quantity); return; }
      }
      if (!inScan && !e.ctrlKey && !e.altKey && !e.metaKey && k.length === 1 && !/INPUT|TEXTAREA|SELECT/.test(document.activeElement?.tagName)) this.focus();
    },
    toggleDone() { this.showDone = !this.showDone; try { localStorage.setItem('wms.pack.showDone', this.showDone ? '1' : '0'); } catch (e) { } },
    dlgKey(e) {
      const k = e.key;
      if (k === 'Escape') { e.preventDefault(); this.dlg = ''; this._closeAfterBox = false; this.focus(); return; }
      if (this.dlg === 'box') {
        if (/^[1-9]$/.test(k)) { const i = this.boxes.findIndex(b => b.hotkey === +k); e.preventDefault(); this.pickBox(i >= 0 ? i : +k - 1); return; }
        if (k === 'ArrowRight' || k === 'ArrowDown') { e.preventDefault(); this.boxSel = Math.min(this.boxes.length - 1, this.boxSel + 1); return; }
        if (k === 'ArrowLeft' || k === 'ArrowUp') { e.preventDefault(); this.boxSel = Math.max(0, this.boxSel - 1); return; }
        if (k === 'Enter' && document.activeElement?.id !== 'boxScan') { e.preventDefault(); this.pickBox(this.boxSel); }
        return;
      }
      if (this.dlg === 'close') {
        const inWt = document.activeElement === this.$refs.wt;
        if (!inWt && k === '1') { e.preventDefault(); this.p1 = !this.p1; return; }
        if (!inWt && k === '2') { e.preventDefault(); this.p2 = !this.p2; return; }
        if (k === 'Enter' || k === 'F9') { e.preventDefault(); this.confirmClose(); }
        return;
      }
      if (this.dlg === 'list') {
        if (k === 'ArrowDown') { e.preventDefault(); this.ctl.k = Math.min(this.ctl.rows.length - 1, this.ctl.k + 1); return; }
        if (k === 'ArrowUp') { e.preventDefault(); this.ctl.k = Math.max(0, this.ctl.k - 1); return; }
        if (k === 'Enter') {
          e.preventDefault();
          const q = this.ctl.q.trim();
          const row = this.ctl.rows[this.ctl.k];
          if (q && (!row || (String(row.seq) !== q && row.cartonNumber.toUpperCase() !== q.toUpperCase()))) { this.searchList(); return; }
          if (row) this.view(row.id);
        }
        return;
      }
      if (this.dlg === 'short' && k === 'Enter' && !e.shiftKey) { e.preventDefault(); this.confirmShort(); return; }
      if (this.dlg === 'react' && k === 'Enter' && document.activeElement?.tagName !== 'TEXTAREA') { e.preventDefault(); this.confirmReact(); return; }
    },
    boxScan(ev) {
      const v = ev.target.value.trim().toUpperCase(); ev.target.value = '';
      const i = this.boxes.findIndex(b => (b.barcode || '').toUpperCase() === v || b.code.toUpperCase() === v);
      if (i >= 0) this.pickBox(i); else { this.beep(false); this.say('ไม่พบกล่อง ' + v + ' ในกล่องที่เจ้านี้ใช้ได้'); }
    },
  };
};

// OMS-style single-select combo (station picker). Keyboard: Enter/Space/↓ open, ↑↓ move, Enter pick, Esc close, type to jump.
window.pkCombo = function (opts) {
  return {
    opts: opts || [], sel: 0, hi: 0, open: false, _q: '', _qt: null,
    toggle() { this.open = !this.open; this.hi = this.sel; },
    pick(i) { this.sel = i; this.open = false; this.$refs.t.focus(); },
    key(e) {
      const k = e.key, n = this.opts.length; if (!n) return;
      if (!this.open) { if (k === 'ArrowDown' || k === 'Enter' || k === ' ') { e.preventDefault(); this.toggle(); } return; }
      if (k === 'ArrowDown' || k === 'ArrowUp') { e.preventDefault(); this.hi = (this.hi + (k === 'ArrowDown' ? 1 : -1) + n) % n; this.$nextTick(() => this.$el.querySelectorAll('.pkc-o')[this.hi]?.scrollIntoView({ block: 'nearest' })); return; }
      if (k === 'Enter' || k === ' ') { e.preventDefault(); this.pick(this.hi); return; }
      if (k === 'Escape' || k === 'Tab') { if (k === 'Escape') e.preventDefault(); this.open = false; return; }
      if (k.length === 1) {
        clearTimeout(this._qt); this._q += k.toLowerCase(); this._qt = setTimeout(() => this._q = '', 700);
        const i = this.opts.findIndex(o => (o.code + ' ' + o.name).toLowerCase().includes(this._q)); if (i >= 0) this.hi = i;
      }
    },
  };
};
