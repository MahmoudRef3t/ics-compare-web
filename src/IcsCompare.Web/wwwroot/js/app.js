(() => {
  const $ = (id) => document.getElementById(id);
  // the simplified shell has no separate dots, labels or progress blocks: keep those updates harmless
  const soft = (id) => $(id) || { classList: { add() { }, remove() { }, toggle() { }, contains() { return false; } }, style: {}, textContent: '', innerHTML: '', value: '', dataset: {}, addEventListener() { }, focus() { } };
  const STORED = '__stored__';
  const fmt = (n) => (n ?? 0).toLocaleString('en-US');
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const stripOrder = (s) => String(s).replace(/^\d{5}\|/, '');
  const label = (s) => ({ all: 'All', same: 'Same', different: 'Different', formatting: 'Formatting only', onlysource: 'Only source', onlytarget: 'Only target', failed: 'Failed' }[s] || s);
  const chipClass = (s) => ({ same: 'same', different: 'diff', formatting: 'fmt', onlysource: 'src', onlytarget: 'tgt', failed: 'fail' }[s] || 'same');
  const facetClass = (s) => ({ same: 'same', changed: 'diff', added: 'src', removed: 'tgt' }[s] || 'same');
  const facetLabel = (s) => ({ same: 'Same', changed: 'Changed', added: 'Added', removed: 'Removed' }[s] || s);

  const state = { jobId: null, kind: null, status: 'differences', q: '', selected: null, selectedObj: null, showAll: false, script: null, scriptGroup: null, compared: {}, rows: [], readAt: null, lastRun: null };

  const sides = {
    src: { name: 'Source', server: '', auth: 'sql', user: '', pass: '', storedPass: false, passFrom: null, dbs: [], db: '', connected: false, busy: false, own: false, edition: '' },
    tgt: { name: 'Target', server: '', auth: 'sql', user: '', pass: '', storedPass: false, passFrom: null, dbs: [], db: '', connected: false, busy: false, own: false, edition: '' }
  };

  // theme -----------------------------------------------------------------------------------
  const pageQuery = new URLSearchParams(location.search);
  setTheme(pageQuery.get('theme') || localStorage.getItem('theme') || 'dark');
  $('themeToggle').addEventListener('click', (e) => {
    const t = e.target.closest('[data-theme]');
    if (t) setTheme(t.dataset.theme);
  });
  function setTheme(t) {
    document.documentElement.dataset.theme = t;
    localStorage.setItem('theme', t);
    [...$('themeToggle').children].forEach((el) => el.classList.toggle('on', el.dataset.theme === t));
  }

  const cap = (s) => sides[s].name;
  const pre = (k) => (k === 'src' ? 'Src' : 'Tgt');
  // one save-password control per card, each bound to its own side
  const saveBox = (k) => $(k === 'src' ? 'savePwSource' : 'savePwTarget');

  // remember --------------------------------------------------------------------------------
  async function loadRemembered() {
    try {
      const r = await fetch('api/connection');
      if (!r.ok) return;
      const j = await r.json();
      if (j.writable === false) {
        for (const k of ['src', 'tgt']) {
          const box = saveBox(k);
          if (box) { box.disabled = true; box.checked = false; }
        }
        const note = $('credNote');
        if (note) {
          note.textContent = 'The password cannot be saved: the app is not allowed to write in ' +
            (j.folder || 'its data folder') + '. You can still connect; the password just will not be kept.';
          note.classList.remove('hide');
        }
        return;
      }
      if (j.protection) $('credNote').textContent =
        'A saved password lives on the computer that runs this app, encrypted with ASP.NET Core Data Protection (' + j.protection +
        '), not in the browser, and it is never sent back to this page. The server, login and last database of each side are ' +
        'remembered beside it, without a password, so the picker opens where you left it.';
      for (const k of ['src', 'tgt']) {
        if (!(k === 'src' ? j.hasSource : j.hasTarget)) continue;
        sides[k].storedPass = true;
        const p = $(k + 'Pass');
        p.value = '';
        p.placeholder = 'saved password in use';
        p.dataset.stored = '1';
        const box = saveBox(k);
        if (box) box.checked = true;
      }
      // the server, login and database each side was left on, and when each database was last compared
      state.compared = j.compared || {};
      if (j.source) applyProfile('src', j.source);
      if (j.target) applyProfile('tgt', j.target);
      // the target normally sits on the same server as the source, so it borrows the source's saved
      // password instead of asking for the same password twice
      if (!j.hasTarget && j.hasSource && sides.src.server && sides.tgt.server &&
          sides.src.server.toLowerCase() === sides.tgt.server.toLowerCase() &&
          (sides.src.user || '').toLowerCase() === (sides.tgt.user || '').toLowerCase()) {
        sides.tgt.storedPass = true;
        sides.tgt.passFrom = 'src';
        const tp = $('tgtPass');
        tp.value = '';
        tp.placeholder = 'saved password in use';
        tp.dataset.stored = '1';
        const tb = saveBox('tgt');
        if (tb) tb.checked = true;
      }
    } catch { /* the page still works without it */ }
    autoConnect();
  }
  loadRemembered();

  // Put a remembered side back into the card without pretending the person typed it.
  function applyProfile(k, p) {
    const s = sides[k];
    if (p.server) { $(k + 'Server').value = p.server; s.server = p.server; }
    if (p.auth) setAuth(k, p.auth);
    if (p.user) { $(k + 'User').value = p.user; s.user = p.user; }
    if (p.database) s.db = p.database;
  }

  // Opening the app with a remembered server must not cost a Connect press: each side that has
  // everything it needs lists its databases by itself, and its last database stays picked.
  async function autoConnect() {
    for (const k of ['src', 'tgt']) {
      if (sides[k].connected || sides[k].busy) continue;
      if (firstProblem(k)) continue;
      await loadDatabases(k, { quiet: true });
    }
  }

  // side wiring -----------------------------------------------------------------------------
  for (const k of ['src', 'tgt']) {
    const s = sides[k];
    // typing anything into the target card means this side is his to set, not the source's to copy
    const mine = () => { if (k === 'tgt' && !s.own) { s.own = true; paintMirror(); } };
    // a different server or login is a different list: the old one must not be shown as if it still
    // belonged to what is in the field now
    const forget = () => { s.connected = false; s.dbs = []; s.db = ''; };
    $(k + 'Server').addEventListener('input', (e) => {
      mine(); forget(); s.server = e.target.value; refreshPicked(k); updateCompareState(); scheduleProbe(k);
    });
    $(k + 'User').addEventListener('input', (e) => { mine(); forget(); s.user = e.target.value; refreshPicked(k); });
    $(k + 'Pass').addEventListener('input', (e) => {
      mine(); forget();
      s.pass = e.target.value; s.storedPass = false; s.passFrom = null; delete e.target.dataset.stored; e.target.placeholder = '';
      const chip = $('stored' + cap(k)); if (chip) chip.classList.add('hide');
    });
    $(k + 'AuthPick').addEventListener('click', (e) => {
      const b = e.target.closest('[data-auth]');
      if (b) { mine(); forget(); setAuth(k, b.dataset.auth); refreshPicked(k); scheduleProbe(k); }
    });
    $('load' + cap(k)).addEventListener('click', () => loadDatabases(k));
    const chg = $('chg' + cap(k));
    if (chg) chg.addEventListener('click', () => {
      const open = $('card' + cap(k)).classList.toggle('open');
      // changing the database must not cost the comparison that is already on screen
      if (open) { ''; soft('prog' + cap(k)).classList.add('hide'); }
    });
    const tb = $('test' + cap(k));
    if (tb) tb.addEventListener('click', () => test(k));
    const flt = $('dbFilter' + cap(k));
    if (flt) flt.addEventListener('input', (e) => renderDbList(k, e.target.value));
  }

  soft('testBoth').addEventListener('click', async () => {
    soft('testBoth').disabled = true;
    try { await test('src'); await test('tgt'); } finally { soft('testBoth').disabled = false; }
  });

  function setAuth(k, auth) {
    const s = sides[k];
    s.auth = auth;
    [...$(k + 'AuthPick').children].forEach((b) => b.classList.toggle('on', b.dataset.auth === auth));
    const windows = auth === 'windows';
    const creds = $('creds' + cap(k));
    if (creds) creds.classList.toggle('win', windows);
  }

  function readSide(k, probe) {
    const s = sides[k];
    return {
      server: $(k + 'Server').value.trim(),
      // a test or a database listing only needs a server to talk to; master is the catalog the
      // probe opens. A real comparison always carries the database the person picked.
      database: s.db || (probe ? 'master' : ''),
      useWindowsAuth: s.auth === 'windows',
      userName: $(k + 'User').value.trim(),
      password: s.storedPass && !$(k + 'Pass').value ? STORED : $(k + 'Pass').value,
      // a borrowed saved password comes from the side it was saved on
      passwordSide: s.passFrom || k,
      trustServerCertificate: true,
      encrypt: true,
      remember: saveBox(k).checked,
      side: k
    };
  }

  function clearErrors(k) {
    ['Server', 'Auth', 'User', 'Pass', 'Db', 'Server2'].forEach((f) => { const el = $('err' + pre(k) + f); if (el) el.textContent = ''; });
    $('msg' + cap(k)).textContent = '';
  }

  function showError(k, field, error, exceptionName) {
    const map = { server: 'Server', password: 'Pass', auth: 'Auth', user: 'User', database: 'Db' };
    const el = $('err' + pre(k) + (map[field] || 'Server'));
    const reason = (error && error.message) ? error.message
      : 'The connection failed and the server gave no reason' + (exceptionName ? ' (' + exceptionName + ')' : '') + '.';
    if (!el) return;
    el.innerHTML = '';
    el.appendChild(document.createTextNode(reason));
    if (error && error.serverMessage && error.serverMessage !== error.message) {
      const d = document.createElement('span');
      d.className = 'srvmsg';
      d.textContent = error.serverMessage;
      el.appendChild(d);
    }
  }

  // the first thing missing from the card, named with its own field, in the order a person
  // fills it: server, then the SQL login, then its password. Windows auth needs neither.
  function firstProblem(k) {
    const server = $(k + 'Server').value.trim();
    if (!server) return { field: 'server', el: 'Server', message: 'Enter the server name.' };
    if (sides[k].auth !== 'windows') {
      if (!$(k + 'User').value.trim()) return { field: 'user', el: 'User', message: 'Enter the SQL login.' };
      const pw = $(k + 'Pass').value;
      if (!pw && !sides[k].storedPass) return { field: 'password', el: 'Pass', message: 'Enter the password.' };
    }
    return null;
  }

  async function loadDatabases(k, opts) {
    const quiet = !!(opts && opts.quiet);
    clearErrors(k);
    const missing = firstProblem(k);
    if (missing) {
      if (!quiet) {
        showError(k, missing.field, { message: missing.message }, null);
        const f = $(k + missing.el);
        if (f) f.focus();
      }
      return false;
    }
    const btn = $('load' + cap(k));
    if (btn) btn.disabled = true;
    sides[k].busy = true;
    const msgEl = $('msg' + cap(k));
    if (msgEl) { msgEl.className = 'conn-msg'; msgEl.textContent = 'connecting...'; }
    paintSide(k);
    try {
      const r = await fetch('api/databases', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(readSide(k, true)) });
      const j = await r.json();
      if (!j.ok) {
        $('msg' + cap(k)).textContent = '';
        $('msg' + cap(k)).className = 'conn-msg bad';
        showError(k, j.error && j.error.field, j.error, j.exception);
        return;
      }
      sides[k].dbs = j.databases || [];
      sides[k].connected = true;
      sides[k].server = $(k + 'Server').value.trim();
      sides[k].user = $(k + 'User').value.trim();
      sides[k].edition = editionLabel(j);
      if (j.savedPassword) {
        sides[k].storedPass = true;
        const box = saveBox(k);
        if (box) box.checked = true;
      }
      if (j.saveError) {
        const box = saveBox(k);
        if (box) box.checked = false;
        const msg = $('msg' + cap(k));
        if (msg) { msg.textContent = 'Password not saved: ' + j.saveError; msg.classList.add('bad'); }
      }
      $('msg' + cap(k)).textContent = '';
      // the database this side was left on stays picked; only when it is gone does the first one win
      if (!sides[k].db || !sides[k].dbs.some((d) => d.name === sides[k].db))
        sides[k].db = sides[k].dbs.length ? sides[k].dbs[0].name : '';
      paintSide(k);
      paintStatus();
      invalidatePlan('A connection was changed.');
      saveProfile(k);
      // sizes come after the list is on screen, so the list never waits for them
      fetchSizes(k);
      if (k === 'src' && !sides.tgt.own) await mirrorFromSource();
      focusFilter(k);
      return true;
    } catch (e) {
      if (quiet) {
        const m = $('msg' + cap(k));
        if (m) { m.className = 'conn-msg bad'; m.textContent = 'The app could not reach the server: ' + e; }
      } else {
        showError(k, 'server', { message: 'The request to the app failed: ' + e, serverMessage: '' }, 'ClientError');
      }
      return false;
    } finally {
      if (btn) btn.disabled = false;
      sides[k].busy = false;
      paintSide(k);
    }
  }

  // When a password is already remembered, changing the server can connect by itself: there is
  // nothing to guess. A card with no password never probes on its own, so a wrong password is never
  // tried behind his back - the Connect button stays the only thing that sends one.
  const probeTimers = {};
  function scheduleProbe(k) {
    clearTimeout(probeTimers[k]);
    probeTimers[k] = setTimeout(() => {
      const s = sides[k];
      if (s.connected || s.busy) return;
      if (!s.storedPass && s.auth !== 'windows') return;
      const server = ($(k + 'Server').value || '').trim();
      if (!server || server.endsWith('\\')) return;
      if (firstProblem(k)) return;
      loadDatabases(k, { quiet: true });
    }, 900);
  }

  // remembers where this side was left, so the next visit opens on it
  function saveProfile(k) {
    const s = sides[k];
    if (!s.server) return;
    fetch('api/profile', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ side: k, server: s.server, auth: s.auth, user: s.user, database: s.db || '' })
    }).catch(() => { /* remembering is a convenience, never a requirement */ });
  }

  // the size of each database, filled in under the list
  async function fetchSizes(k) {
    const s = sides[k];
    if (!s.connected) return;
    try {
      const r = await fetch('api/database-sizes', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(readSide(k, true))
      });
      const j = await r.json();
      if (!j.ok || !j.sizes) return;
      s.dbs.forEach((d) => { d.sizeMb = j.sizes[d.name] != null ? Number(j.sizes[d.name]) : null; });
      renderDbList(k, ($('dbFilter' + cap(k)) || {}).value || '');
    } catch { /* the list is still usable without sizes */ }
  }

  // The two sides almost always sit on the same server with the same login, so the target takes the
  // source's server, login and password by itself and lists its databases straight away. The moment
  // he types in the target card it stops following and keeps what he typed.
  async function mirrorFromSource() {
    const a = sides.src, b = sides.tgt;
    if (b.own || !a.connected) return;
    $('tgtServer').value = a.server; b.server = a.server;
    $('tgtUser').value = a.user; b.user = a.user;
    setAuth('tgt', a.auth);
    const tp = $('tgtPass');
    if (a.storedPass) {
      b.storedPass = true; b.passFrom = 'src'; b.pass = '';
      tp.value = ''; tp.placeholder = 'saved password in use'; tp.dataset.stored = '1';
    } else {
      b.storedPass = false; b.passFrom = null; b.pass = a.pass;
      tp.value = a.pass; delete tp.dataset.stored; tp.placeholder = '';
    }
    const ab = saveBox('src'), tb = saveBox('tgt');
    if (ab && tb) tb.checked = ab.checked;
    paintMirror();
    await loadDatabases('tgt', { quiet: true });
  }

  // the line in the target picker that says which of the two it is
  function paintMirror() {
    const el = $('mirrorTgt');
    if (!el) return;
    if (sides.tgt.own) {
      el.innerHTML = '<span class="mtxt">This side has its own server and login.</span>' +
        '<button type="button" class="link" id="mirrorReset">Use the source server</button>';
      const rs = $('mirrorReset');
      if (rs) rs.addEventListener('click', () => {
        sides.tgt.own = false;
        sides.tgt.connected = false;
        mirrorFromSource();
      });
    } else {
      el.innerHTML = '<span class="mtxt">Same server, login and password as the source. Change them here for a different server.</span>';
    }
  }

  // the caret belongs in the database filter, but never while he is typing somewhere else
  function focusFilter(k) {
    const p = $('pick' + cap(k));
    const f = $('dbFilter' + cap(k));
    if (!p || !f || p.classList.contains('hidden')) return;
    const a = document.activeElement;
    const typing = a && a.tagName && (a.tagName === 'INPUT' || a.tagName === 'TEXTAREA');
    if (typing && a !== f) return;
    f.focus();
  }

  // A local instance reports its machine name as ".", which is not a name and has no business in
  // front of a version, a database or a connection line. Nothing is printed for it, anywhere.
  function isLocalServer(name) {
    const s = String(name || '').trim().toLowerCase();
    return s === '' || s === '.' || s === '(local)' || s === 'localhost' || s === '.\\' || s === '127.0.0.1' || s === '::1';
  }

  function editionLabel(j) {
    const map = { 11: 'SQL Server 2012', 12: 'SQL Server 2014', 13: 'SQL Server 2016', 14: 'SQL Server 2017', 15: 'SQL Server 2019', 16: 'SQL Server 2022', 17: 'SQL Server 2025' };
    if (j.major && map[j.major]) return map[j.major];
    return j.version ? 'SQL ' + j.version : '';
  }

  // A database row says what the server actually reported. The compatibility level comes back as
  // `compatibility`; an older payload called it `compat`. When neither is present the row says
  // nothing about it instead of printing the word undefined.
  function meta(d) {
    if (d.system) return 'system';
    const level = d.compatibility != null ? d.compatibility : d.compat;
    const bits = [];
    // "online" is the normal state and says nothing; anything else has to be said
    if (d.state && String(d.state).toUpperCase() !== 'ONLINE') bits.push(String(d.state).toLowerCase());
    if (level != null && level !== '') bits.push('c' + level);
    return bits.join(' \u00b7 ');
  }

  // everything the server said about this database, for the row's tooltip
  function metaFull(d) {
    const level = d.compatibility != null ? d.compatibility : d.compat;
    const bits = [];
    if (d.state) bits.push(String(d.state).toLowerCase());
    if (level != null && level !== '') bits.push('compat ' + level);
    if (d.recovery) bits.push(String(d.recovery).toLowerCase());
    return bits.join(' \u00b7 ');
  }

  function sizeLabel(mb) {
    if (mb == null || !isFinite(mb)) return '';
    if (mb >= 1024) return (mb / 1024).toFixed(mb >= 10240 ? 0 : 1) + ' GB';
    if (mb < 1) return '<1 MB';
    return fmt(mb) + ' MB';
  }

  // how long ago a database was last compared, said the way a person says it
  function agoLabel(iso) {
    const t = Date.parse(iso || '');
    if (!t) return '';
    const mins = Math.max(0, Math.round((Date.now() - t) / 60000));
    if (mins < 2) return 'just now';
    if (mins < 60) return mins + 'm ago';
    const hrs = Math.round(mins / 60);
    if (hrs < 24) return hrs + 'h ago';
    const days = Math.round(hrs / 24);
    if (days < 30) return days + 'd ago';
    return Math.round(days / 30) + 'mo ago';
  }

  function comparedAt(k, name) {
    const cmp = state.compared || {};
    return cmp[((sides[k].server || '').trim().toLowerCase() + '|' + String(name).toLowerCase())] || null;
  }

  function renderDbList(k, filter) {
    const s = sides[k];
    const list = $('list' + cap(k));
    const f = (filter || '').toLowerCase();
    if (!s.connected) { list.innerHTML = s.busy ? busyState() : emptyState(); return; }
    const items = s.dbs.filter((d) => !f || d.name.toLowerCase().includes(f));
    if (!items.length) { list.innerHTML = '<div class="db hint"><span class="nm">No database matches that filter.</span></div>'; return; }
    // the databases he has compared before come first, most recent first; the rest by name
    const sorted = [...items].sort((a, b) => {
      const wa = comparedAt(k, a.name), wb = comparedAt(k, b.name);
      if (wa && !wb) return -1;
      if (!wa && wb) return 1;
      if (wa && wb && wa !== wb) return wa < wb ? 1 : -1;
      return a.name.localeCompare(b.name);
    });
    list.innerHTML = sorted.map((d) => {
      const when = comparedAt(k, d.name);
      const tip = [d.name, metaFull(d), sizeLabel(d.sizeMb),
        when ? 'last compared ' + new Date(when).toLocaleString() : 'never compared'].filter(Boolean).join(' \u00b7 ');
      return '<div class="pr ' + (s.db === d.name ? 'on ' : '') + '" data-name="' + d.name.replace(/"/g, '&quot;') + '" title="' + esc(tip) + '">' +
        '<svg class="ck" viewBox="0 0 12 12" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M2 6.4l2.6 2.6L10 3.4"/></svg>' +
        '<span class="nm">' + d.name + '</span>' +
        '<span class="ct">' + meta(d) + '</span>' +
        '<span class="sz">' + sizeLabel(d.sizeMb) + '</span>' +
        '<span class="lc">' + (when ? agoLabel(when) : 'never') + '</span></div>';
    }).join('');
    [...list.querySelectorAll('.pr')].forEach((row) => row.addEventListener('click', () => {
      if (!row.dataset.name) return;
      const before = s.db;
      s.db = row.dataset.name;
      saveProfile(k);
      paintSide(k);
      closePickers();
      invalidatePlan('A database was picked.');
      if (before !== s.db) resetResults('The comparison was cleared when the ' + (k === 'src' ? 'source' : 'target') + ' database changed.');
    }));
  }

  function paintDockTarget() {
    const t = sides.tgt;
    const el = $('syncTargetLabel');
    if (!el) return;
    el.textContent = t.db ? 'target: ' + (isLocalServer(t.server) ? '' : t.server + ' / ') + t.db : 'no target chosen';
  }

  function emptyState() {
    return '<div class="empty"><span class="ic"><svg width="18" height="18" viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"><ellipse cx="10" cy="4.6" rx="6.2" ry="2.6"/><path d="M3.8 4.6v10.8c0 1.44 2.78 2.6 6.2 2.6s6.2-1.16 6.2-2.6V4.6"/><path d="M3.8 10c0 1.44 2.78 2.6 6.2 2.6s6.2-1.16 6.2-2.6"/></svg></span>' +
      '<span class="t">No databases yet</span><span class="d">Fill the server, login and password once. They are remembered, and this side connects and lists its databases by itself next time.</span></div>';
  }

  function busyState() {
    return '<div class="empty"><span class="t">Connecting</span>' +
      '<span class="d">Reading the database list from the server. It is remembered next time, so this is the last time you wait for it.</span></div>';
  }

  // one side of the surface: a connected chip with the server, edition, login and Change,
  // or the connect form while it is not connected.
  // one shared row height per list, measured so the rows divide the space exactly and the
  // last row lands flush on the edge instead of being sliced through its text
  function fitRows(el, sel, prefer) {
    if (!el) return;
    const cs = getComputedStyle(el);
    const pad = (parseFloat(cs.paddingTop) || 0) + (parseFloat(cs.paddingBottom) || 0);
    const h = el.clientHeight - pad;
    if (h <= 0) return;
    const kids = [...el.children];
    const rows = kids.filter((c) => c.matches(sel) && c.offsetHeight > 0);
    if (rows.length < 2) { el.style.removeProperty('--rowh'); return; }
    const gap = Math.max(0, parseFloat(cs.rowGap) || 0);
    let used = 0;
    kids.forEach((c) => { if (!c.matches(sel) && c.offsetHeight > 0) used += c.offsetHeight + gap; });
    const avail = h - used - 2;
    if (avail <= 0) return;
    const r0 = rows[0].getBoundingClientRect(), r1 = rows[1].getBoundingClientRect();
    const base = r0.height;
    const g = Math.max(0, Math.max(base, r1.top - r0.top) - base);
    const unit = prefer || base;
    let n = Math.floor((avail + g) / (unit + g));
    n = Math.min(Math.max(2, n), rows.length);
    // a short list must not turn into a few giant rows: rows stay list-sized and the band
    // keeps the leftover space at the bottom
    const cap = Math.max(unit, 32);
    const rowh = Math.min(cap, (avail - (n - 1) * g) / n);
    if (!isFinite(rowh) || rowh < 18) return;
    el.style.setProperty('--rowh', rowh.toFixed(2) + 'px');
  }
  // a code surface is trimmed to a whole number of 19px rows, so the bottom line is never
  // sliced through its text: the leftover pixels stay as white space above the hairline
  function fitCode(el) {
    if (!el) return;
    const band = el.parentElement;
    if (!band) return;
    const head = band.querySelector('.bh');
    const avail = band.clientHeight - (head ? head.offsetHeight : 0) - 1;
    if (avail < 60) return;
    const cs2 = getComputedStyle(el);
    const padY = (parseFloat(cs2.paddingTop) || 0) + (parseFloat(cs2.paddingBottom) || 0);
    // the height is fixed to whole rows; the width stays the pane's, so a long line scrolls
    // inside the code box instead of running past the pane edge
    const n = Math.max(3, Math.floor((avail - padY - 18) / 19));
    el.style.flex = '0 1 auto';
    el.style.minWidth = '0';
    // the 7px left for the horizontal scrollbar keeps the last row whole: the bar sits under it
    // instead of slicing through its text
    el.style.height = (n * 19 + padY + 18) + 'px';
  }
  function sizeRows() {
    fitRows($('rows'), '.r', 24);
    fitRows($('listSource'), '.pr');
    fitRows($('listTarget'), '.pr');
    fitCode($('paneSrc'));
    fitCode($('paneTgt'));
    fitCode($('syncList'));
  }

  // the panel drops from the header band but stops above the stats row, so the three
  // numbers and the primary button stay visible while a list is open
  function placePicker(p) {
    if (!p || p.classList.contains('hidden')) return;
    const one = document.querySelector('.one');
    if (!one) return;
    const oneR = one.getBoundingClientRect();
    const head = one.querySelector('.ohead'), foot = one.querySelector('.ofoot');
    if (!head || !foot) return;
    const headR = head.getBoundingClientRect(), footR = foot.getBoundingClientRect();
    const sb = document.querySelector('.statusbar');
    const sbTop = sb ? sb.getBoundingClientRect().top : window.innerHeight;
    let top = footR.bottom - oneR.top + 8;
    let maxH = sbTop - footR.bottom - 18;
    if (maxH < 260) {
      top = headR.bottom - oneR.top + 8;
      maxH = Math.max(150, footR.top - headR.bottom - 16);
    }
    p.style.top = Math.round(top) + 'px';
    p.style.maxHeight = Math.round(Math.min(maxH, 420)) + 'px';
  }
  window.addEventListener('resize', () => {
    sizeRows();
    ['pickSource', 'pickTarget'].forEach((id) => placePicker($(id)));
  });

  // T-SQL colouring for the code surfaces: keywords, types, strings, comments
  const TS_KW = new Set(('add all alter and as asc begin break by case check clustered column commit constraint create ' +
    'cursor database declare default delete desc distinct drop else end exec execute exists fetch for foreign from full ' +
    'function grant group having if in index inner insert instead into is join key left like merge no not null off on ' +
    'option or order outer output over primary procedure references return returns right rollback schema select set ' +
    'table top tran transaction trigger truncate union unique update use user values view when where while with').split(' '));
  const TS_TY = new Set(('bigint binary bit char date datetime datetime2 datetimeoffset decimal float image int money ' +
    'nchar ntext numeric nvarchar real smalldatetime smallint smallmoney sql_variant text time timestamp tinyint ' +
    'uniqueidentifier varbinary varchar xml').split(' '));
  function hl(text) {
    const src = String(text == null ? '' : text);
    let out = '', i = 0;
    while (i < src.length) {
      const c = src[i];
      if (c === '-' && src[i + 1] === '-') { out += '<span class="cm">' + esc(src.slice(i)) + '</span>'; break; }
      if (c === '/' && src[i + 1] === '*') {
        const e = src.indexOf('*/', i + 2); const j = e < 0 ? src.length : e + 2;
        out += '<span class="cm">' + esc(src.slice(i, j)) + '</span>'; i = j; continue;
      }
      if (c === "'") {
        let j = i + 1;
        while (j < src.length) { if (src[j] === "'" && src[j + 1] === "'") { j += 2; continue; } if (src[j] === "'") { j++; break; } j++; }
        out += '<span class="st">' + esc(src.slice(i, j)) + '</span>'; i = j; continue;
      }
      if (/[A-Za-z_@#]/.test(c)) {
        let j = i;
        while (j < src.length && /[A-Za-z0-9_@#$]/.test(src[j])) j++;
        if (j === i) j = i + 1;
        const w = src.slice(i, j), lw = w.toLowerCase();
        if (TS_KW.has(lw)) out += '<span class="kw">' + esc(w) + '</span>';
        else if (TS_TY.has(lw)) out += '<span class="ty2">' + esc(w) + '</span>';
        else out += esc(w);
        i = j; continue;
      }
      out += esc(c); i++;
    }
    return out;
  }
  const ST_DOT = { different: 'ch', formatting: 'fm', onlysource: 'mi', onlytarget: 'ex', same: 'sm' };
  const ST_BDG = { different: 'ch', formatting: 'fm', onlysource: 'mi', onlytarget: 'ex', same: 'sm' };
  function shortType(k) {
    const t = String(k || '').toUpperCase();
    if (t.indexOf('TABLE') === 0) return 'TBL';
    if (t.indexOf('PROCEDURE') === 0) return 'PROC';
    if (t.indexOf('VIEW') === 0) return 'VIEW';
    if (t.indexOf('FUNCTION') === 0) return 'FN';
    if (t.indexOf('TRIGGER') === 0) return 'TRG';
    if (t.indexOf('SEQUENCE') === 0) return 'SEQ';
    if (t.indexOf('SYNONYM') === 0) return 'SYN';
    return t.slice(0, 4);
  }

  function paintSide(k) {
    const s = sides[k], c = cap(k);
    const chip = $('chipIn' + c), creds = $('creds' + c), cnt = $('cnt-' + k);
    const frow = $('filterRow' + c), btn = $('chip' + c), srvEl = $('pickSrv' + c);
    const caret = '<svg class="cv" viewBox="0 0 10 6" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"><path d="M1 1l4 4 4-4"/></svg>';
    if (s.connected) {
      // the database on top, the connection it came from underneath, the way the reference has it
      const login = s.auth === 'windows' ? 'Windows login' : ('SQL login' + (s.user ? ' \u00b7 ' + s.user : ''));
      // one line each: the database, the connection it came from, the version it reported. A local
      // server (".") contributes nothing to the connection line - it is not a name.
      const where = isLocalServer(s.server) ? '' : esc(s.server);
      const conn = (where ? where + ' \u00b7 ' : '') + esc(login);
      const ver = s.edition ? esc(s.edition) : '';
      chip.innerHTML = '<span class="cnm">' + esc(s.db || 'choose a database') + '</span>' +
        '<span class="ccx">' + conn + '</span>' +
        (ver ? '<span class="cvr">' + ver + '</span>' : '');
      if (btn) btn.classList.remove('off');
      if (creds && !creds.dataset.keep) creds.classList.add('hidden');
      if (frow) frow.classList.remove('hidden');
      if (srvEl) srvEl.textContent = (isLocalServer(s.server) ? '' : s.server + (s.edition ? ' \u00b7 ' : '')) + (s.edition || '');
      if (cnt) cnt.textContent = s.dbs.length + ' database' + (s.dbs.length === 1 ? '' : 's');
    } else {
      chip.innerHTML = '<span class="cnm">Not connected</span>' +
        '<span class="ccx">' + (s.busy ? 'connecting\u2026' : 'choose a server and database') + '</span>' +
        '<span class="cvr"></span>';
      if (btn) btn.classList.add('off');
      if (creds) creds.classList.remove('hidden');
      if (frow) frow.classList.add('hidden');
      if (srvEl) srvEl.textContent = '';
      if (cnt) cnt.textContent = '';
    }
    renderDbList(k, ($('dbFilter' + c) ? $('dbFilter' + c).value : '') || '');
    sizeRows();
    paintStatus();
    paintDockTarget();
    paintFooter();
    paintPrimary();
  }

  // one picker at a time, opened from its chip
  function closePickers() {
    for (const k of ['src', 'tgt']) {
      const p = $('pick' + cap(k));
      if (p) p.classList.add('hidden');
      const b = $('chip' + cap(k));
      if (b) { b.setAttribute('aria-expanded', 'false'); b.classList.remove('open'); }
      const cr = $('creds' + cap(k));
      if (cr) { cr.classList.add('hidden'); delete cr.dataset.keep; }
    }
    const sc = $('scrim'); if (sc) sc.classList.add('hidden');
  }
  function openPicker(k) {
    closePickers();
    const p = $('pick' + cap(k));
    if (!p) return;
    p.classList.remove('hidden');
    const b = $('chip' + cap(k));
    if (b) { b.setAttribute('aria-expanded', 'true'); b.classList.add('open'); }
    const sc = $('scrim'); if (sc) sc.classList.remove('hidden');
    if (k === 'tgt') paintMirror();
    paintSide(k);
    sizeRows();
    // the caret goes straight into the database filter: the list is what he came for
    if (sides[k].connected) focusFilter(k);
    else {
      const f = $(k + 'Server');
      if (f) f.focus();
      // the connection starts itself; the credentials are already remembered
      if (!sides[k].busy && !firstProblem(k)) loadDatabases(k, { quiet: true });
    }
  }
  for (const k of ['src', 'tgt']) {
    $('chip' + cap(k)).addEventListener('click', (e) => {
      e.stopPropagation();
      const p = $('pick' + cap(k));
      if (p.classList.contains('hidden')) openPicker(k); else closePickers();
    });
  }
  document.addEventListener('click', (e) => {
    if (!e.target.closest || !e.target.closest('.pick, .chipbtn, .execbar, .scrim')) closePickers();
  });

  function refreshPicked(k) { paintSide(k); }

  for (const k of ['src', 'tgt']) {
    const chg = $('pickChg' + cap(k));
    if (chg) chg.addEventListener('click', (e) => {
      e.stopPropagation();
      const cr = $('creds' + cap(k));
      if (!cr) return;
      const open = cr.classList.contains('hidden');
      cr.classList.toggle('hidden', !open);
      if (open) cr.dataset.keep = '1'; else delete cr.dataset.keep;
      const first = $(k + 'Server');
      if (open && first) first.focus();
    });
  }
  const scrimEl = $('scrim');
  if (scrimEl) scrimEl.addEventListener('click', () => closePickers());

  // the overflow menu: the theme, and forgetting what is saved
  const moreBtn = $('moreBtn'), moreMenu = $('moreMenu');
  if (moreBtn && moreMenu) {
    moreBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      const open = moreMenu.classList.contains('hidden');
      moreMenu.classList.toggle('hidden', !open);
      moreBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
    });
    document.addEventListener('click', (e) => {
      if (!e.target.closest || !e.target.closest('.overflow')) moreMenu.classList.add('hidden');
    });
  }
  const forgetBtn = $('forgetBtn');
  if (forgetBtn) forgetBtn.addEventListener('click', async () => {
    moreMenu.classList.add('hidden');
    try { await fetch('api/connection/forget', { method: 'POST' }); } catch { }
    for (const k of ['src', 'tgt']) {
      sides[k].storedPass = false;
      sides[k].passFrom = null;
      const p = $(k + 'Pass');
      p.value = ''; p.placeholder = ''; delete p.dataset.stored;
      const b = saveBox(k);
      if (b) b.checked = false;
    }
    const note = $('credNote');
    if (note) { note.textContent = 'The saved passwords are gone. The servers, logins and databases are still remembered.'; note.classList.remove('hide'); }
  });

  // list the databases of both sides again
  const refreshBtn = $('refreshDbs');
  if (refreshBtn) refreshBtn.addEventListener('click', async () => {
    refreshBtn.disabled = true;
    try {
      for (const k of ['src', 'tgt']) {
        if (!sides[k].busy) await loadDatabases(k, { quiet: true });
      }
    } finally { refreshBtn.disabled = false; }
  });

  // The hero carries the one number that matters - objects changed - and everything around it is
  // derived from the same result: the split, the changes inside those objects, and the strip.
  function paintFooter() {
    const sum = state.summary;
    const dash = '\u2014';
    const c = sum ? sum.counts : null;
    // the headline number comes from the server (counts.changed = different + only in source +
    // only in target + could not be read). It is never added up here, and formatting only is
    // not part of it.
    const diffTotal = c ? (c.changed ?? (c.different + c.onlySource + c.onlyTarget + (c.failed || 0))) : 0;

    const num = $('sDiff'); if (num) num.textContent = c ? fmt(diffTotal) : dash;

    // of N read, the two databases, and how long the whole thing took
    const sub = $('sObjSub');
    if (sub) {
      if (!c && state.lost) {
        // a compare that died keeps saying so; the empty prompt would read as if nothing had happened
        sub.textContent = 'Lost contact with the app \u2014 the comparison stopped before it finished.';
      } else {
        sub.textContent = c
          ? 'of ' + fmt(c.total) + ' read \u00b7 ' + ((sides.src && sides.src.db) || 'source') + ' to ' +
            ((sides.tgt && sides.tgt.db) || 'target') + ' \u00b7 ' +
            (((sum.readMs || 0) + (sum.compareMs || 0)) / 1000).toFixed(1) + ' s'
          : ((sides.src && sides.src.db) && (sides.tgt && sides.tgt.db)
              ? 'Press Compare to compare ' + sides.src.db + ' with ' + sides.tgt.db + '.'
              : (sides.src && sides.src.db)
                ? 'Pick the target database, then press Compare.'
                : (sides.tgt && sides.tgt.db)
                  ? 'Pick the source database, then press Compare.'
                  : 'Pick a database on each side, then press Compare.');
      }
    }

    // the changes inside those objects: its own number, on its own line, never called a difference
    const chg = $('sDiffChg');
    if (chg) {
      const k = sum && sum.changes ? sum.changes : null;
      // the object count named here is the headline count, never a second, smaller one
      chg.textContent = k && k.count
        ? fmt(k.count) + ' change' + (k.count === 1 ? '' : 's') + ' inside ' +
          (diffTotal === 1 ? 'this object' : 'these ' + fmt(diffTotal) + ' objects')
        : '';
    }

    const setNum = (id, v) => { const el = $(id); if (el) el.textContent = c ? fmt(v) : dash; };
    setNum('hDiff', c ? c.different : 0);
    setNum('hSrc', c ? c.onlySource : 0);
    setNum('hTgt', c ? c.onlyTarget : 0);
    setNum('hFail', c ? (c.failed || 0) : 0);
    const fw = $('hFailWrap'); if (fw) fw.classList.toggle('hide', !(c && c.failed));
    // formatting only: its own labelled number, never added to the changed total and never called
    // a difference. It is here so layout drift is visible without polluting the real count.
    setNum('hFmt', c ? (c.formattingOnly || 0) : 0);
    // the line is always there once there is a comparison: a zero is a fact, and hiding it would
    // make the next non-zero look like a new thing
    const fmw = $('hFmtWrap'); if (fmw) fmw.classList.toggle('hide', !c);
    const ot = $('oreadTotal'); if (ot) ot.textContent = c ? fmt(c.total) : dash;
    const crumb = $('crumb');
    if (crumb) {
      const a = (sides.src && sides.src.db) || '', b2 = (sides.tgt && sides.tgt.db) || '';
      crumb.textContent = a && b2 ? a + ' \u2192 ' + b2 : '';
    }

    const ar = $('ar-n'); if (ar) ar.textContent = c ? fmt(diffTotal) : dash;

    // the strip is sized by objects, one segment per part of the split
    const strip = $('strip');
    if (strip) {
      const a1 = c ? c.different : 0, a2 = c ? c.onlySource : 0, a3 = c ? c.onlyTarget : 0, a4 = c ? (c.failed || 0) : 0;
      const tot = a1 + a2 + a3 + a4;
      if (c && tot > 0) {
        const p1 = (a1 * 100 / tot).toFixed(2), p2 = ((a1 + a2) * 100 / tot).toFixed(2), p3 = ((a1 + a2 + a3) * 100 / tot).toFixed(2);
        strip.style.background = 'linear-gradient(90deg,#7c5cff 0 ' + p1 + '%,#f97316 ' + p1 + '% ' + p2 +
          '%,#94a3b8 ' + p2 + '% ' + p3 + '%,#dc2626 ' + p3 + '% 100%)';
      } else {
        strip.style.background = 'rgba(120,132,150,.18)';
      }
    }

    // the bottom bar: what is ticked, how long it took, and the machine it runs on
    const picked = pickSummary();
    const sel = $('selCount');
    if (sel) {
      sel.textContent = c
        ? fmt(picked.objects) + ' of ' + fmt(diffTotal) + ' selected' +
          (picked.statements ? ' \u00b7 ' + fmt(picked.statements) + ' statement' + (picked.statements === 1 ? '' : 's') : '')
        : 'nothing selected';
    }
    const ht = $('heroTime');
    if (ht) ht.textContent = c ? (((sum.readMs || 0) + (sum.compareMs || 0)) / 1000).toFixed(1) + ' s' : dash;
    const mc = $('machine');
    if (mc) mc.textContent = (sum && sum.machine) ? sum.machine : dash;

    // when the two databases were read, so nothing on this screen can be mistaken for live
    const ra = $('readAt');
    if (ra) {
      ra.textContent = c && state.readAt
        ? 'Read at ' + state.readAt.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false })
        : 'Not compared yet';
    }

    // the quiet line: what starts unticked, what is hidden, and whether anything has been run
    const note = $('footNote');
    if (note) {
      // whether anything was run comes first: on a narrow window the line shortens from the end,
      // and that sentence is the one that must survive
      const bits = [state.lastRun || 'Nothing has been run.'];
      if (c && c.onlyTarget) bits.push(fmt(c.onlyTarget) + ' removal' + (c.onlyTarget === 1 ? '' : 's') + ' from the target start unticked.');
      if (c && c.same) bits.push(fmt(c.same) + ' identical object' + (c.same === 1 ? ' is' : 's are') + ' hidden.');
      note.textContent = bits.join(' ');
    }

    const run = $('runBtn');
    if (run) {
      run.disabled = !c || picked.statements === 0;
      run.title = picked.statements
        ? 'Run ' + fmt(picked.statements) + ' statement' + (picked.statements === 1 ? '' : 's') + ' on the target database'
        : 'Tick at least one object in the list first';
    }
  }

  // what the bar counts: the objects ticked, and the statements those objects bring with them
  function pickSummary() {
    const names = new Set();
    let statements = 0;
    syncState.items.forEach((st) => {
      if (!syncState.selected.has(st.index)) return;
      statements++;
      if (st.objectName) names.add(String(st.objectName).toLowerCase());
    });
    return { objects: names.size, statements: statements };
  }

  // One compare control, on the rail between the two sides: it runs the comparison, it carries the
  // difference count, and it is the only way to compare again. The footer keeps Run.
  function paintPrimary() {
    const ready = sides.src.connected && sides.tgt.connected && sides.src.db && sides.tgt.db;
    const cmp = $('cmpBtn');
    if (cmp) {
      const label = cmp.querySelector('.vsl') || cmp;
      label.textContent = state.summary ? 'Compare again' : 'Compare';
      cmp.disabled = !ready || state.comparing === true;
      cmp.dataset.act = 'compare';
    }
    const run = $('runBtn');
    if (run) {
      const n = pickSummary().statements;
      run.textContent = 'Run on target\u2026';
      run.disabled = !state.summary || n === 0;
    }
  }

  function swapSides() {
    const a = sides.src, b = sides.tgt;
    for (const key of ['server', 'auth', 'user', 'pass', 'db']) { const t = a[key]; a[key] = b[key]; b[key] = t; }
    const stored = a.storedPass; a.storedPass = b.storedPass; b.storedPass = stored;
    const conn = a.connected; a.connected = b.connected; b.connected = conn;
    const ed = a.edition; a.edition = b.edition; b.edition = ed;
    const dbs = a.dbs; a.dbs = b.dbs; b.dbs = dbs;
    for (const k of ['src', 'tgt']) {
      $(k + 'Server').value = sides[k].server;
      $(k + 'User').value = sides[k].user;
      setAuth(k, sides[k].auth);
      const p = $(k + 'Pass');
      p.value = ''; p.placeholder = sides[k].storedPass ? 'saved password in use' : '';
      refreshPicked(k);
      renderDbList(k, '');
    }
    paintSide('src'); paintSide('tgt');
    paintStatus();
    invalidatePlan('The two sides were swapped.');
  }

  paintStatus();

  function updateCompareState() { paintPrimary(); }

  async function test(k) {
    clearErrors(k);
    $('msg' + cap(k)).textContent = 'testing...';
    try {
      const r = await fetch('api/test', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(readSide(k, true)) });
      const j = await r.json();
      if (j.ok) {
        $('msg' + cap(k)).textContent = 'connected: ' + j.database + ' on SQL ' + j.version + ' (' + j.edition + ')';
        $('msg' + cap(k)).className = 'conn-msg ok';
        soft('dot' + cap(k)).className = 'dot';
      } else {
        // the reason itself goes under the field that caused it, once; this line only marks state
        $('msg' + cap(k)).textContent = '';
        $('msg' + cap(k)).className = 'conn-msg bad';
        soft('dot' + cap(k)).className = 'dot idle';
        showError(k, j.error.field, j.error, j.exception);
      }
    } catch (e) {
      $('msg' + cap(k)).textContent = '';
      showError(k, 'server', { message: 'The request to the app failed: ' + e, serverMessage: '' }, 'ClientError');
    }
  }

  // compare ---------------------------------------------------------------------------------
  $('cmpBtn').addEventListener('click', () => runCompare());
  $('runBtn').addEventListener('click', () => askRun());

  async function runCompare() {
    state.comparing = true;
    state.lost = false;
    $('cmpBtn').disabled = true;
    clearErrors('src'); clearErrors('tgt');
    $('rows').innerHTML = '<div class="empty"><b>Reading both databases</b><span>The counts come from the catalogs first, then the code in batches.</span></div>';
    try {
      const r = await fetch('api/compare', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source: readSide('src'), target: readSide('tgt'), batchSize: 100, maxParallel: 4, ignoreFormatting: true })
      });
      const j = await r.json();
      if (!j.ok) {
        state.comparing = false;
        $('rows').innerHTML = '<div class="empty"><b>Could not start</b><span>' + (j.error && j.error.message ? j.error.message : j.error || '') + '</span></div>';
        paintPrimary();
        return;
      }
      state.jobId = j.jobId;
      closePops(null);
      soft('dotSource').classList.add('busy'); soft('dotTarget').classList.add('busy');
      soft('stateSource').textContent = 'reading'; soft('stateTarget').textContent = 'reading';
      poll();
    } catch (e) {
      state.comparing = false;
      $('rows').innerHTML = '<div class="empty"><b>Could not start</b><span>' + e + '</span></div>';
      paintPrimary();
    }
  }

  let pollFails = 0;
  async function poll() {
    let r;
    try {
      r = await fetch('api/progress/' + state.jobId);
    } catch {
      return pollLost();
    }
    if (!r.ok) { if (r.status >= 500) return pollLost(); return; }
    pollFails = 0;
    const p = await r.json();
    paintProgress(p);
    if (p.phase === 'done') { await loadSummary(); return; }
    if (p.phase === 'error') { showRunError(p.error || 'The comparison failed.'); return; }
    setTimeout(poll, 350);
  }

  // The app can stop answering mid-compare. The page used to sit on "reading" for ever, which reads as
  // a hang. Say what happened, say that nothing ran, and give the one useful next step.
  function pollLost() {
    pollFails++;
    if (pollFails < 3) { setTimeout(poll, 600); return; }
    state.comparing = false;
    state.lost = true;
    // named once, in the hero line; the list says what to do about it
    $('statusLast').textContent = '';
    const sub = $('sObjSub');
    if (sub) sub.textContent = 'Lost contact with the app \u2014 the comparison stopped before it finished.';
    const dc = $('dcount');
    if (dc) dc.textContent = '\u2014';
    $('rows').innerHTML = '<div class="empty"><b>Nothing was applied</b><span>Nothing has been run on either database. Reload the page and compare again.</span></div>';
    paintFooter(); paintPrimary();
  }

  function paintProgress(p) {
    [['source', 'src'], ['target', 'tgt']].forEach(([side, k]) => {
      const s = p[side];
      soft('state' + cap(k)).textContent = p.phase;
      soft('dot' + cap(k)).className = 'dot ' + (p.phase === 'done' ? '' : 'busy');
      soft(k + 'Label').textContent = s.label || '';
      const pct = s.total ? Math.round((s.read / s.total) * 100) : 0;
      const verb = p.phase === 'done' ? 'Read' : 'Reading';
      soft(k + 'ProgLine').innerHTML = verb + ' <b>' + fmt(s.read) + '</b> / ' + fmt(s.total) + (s.failed ? ' &middot; <span class="failnote">' + s.failed + ' failed</span>' : '');
      soft(k + 'Pct').textContent = pct + '%';
      soft(k + 'Bar').style.width = pct + '%';
      if (p.phase !== 'done' && s.kinds && s.kinds.length) renderLiveRail(s.kinds);
    });
  }

  function showRunError(msg) {
    state.comparing = false;
    const bar = document.createElement('div');
    bar.className = 'errorbar';
    bar.textContent = msg;
    $('rows').innerHTML = '';
    $('rows').appendChild(bar);
    paintPrimary();
  }

  async function loadSummary() {
    const r = await fetch('api/summary/' + state.jobId);
    const s = await r.json();
    state.summary = s;
    state.comparing = false;
    state.readAt = new Date();

    soft('progSource').classList.add('hide');
    soft('progTarget').classList.add('hide');
    syncState.loaded = false;
    const midEl = $('midSection'); if (midEl) midEl.classList.remove('hide');
    document.querySelector('.app').classList.add('has-result');
    // One bar, one place for each fact. The timing, the counts and the split live in the hero and
    // the bottom bar; the status line carries only which database each side is on.
    soft('stateSource').textContent = '';
    soft('stateTarget').textContent = '';
    $('statusLast').textContent = '';
    renderCounts(s.kinds);
    if (!syncState.loaded) loadSync();
    updateCompareState();
    requestAnimationFrame(() => { sizeRows(); setTimeout(sizeRows, 80); });
    if (!pageQuery.get('demo')) loadObjects();
  }

  function renderLiveRail(kinds) {
    const total = kinds.reduce((n, k) => n + (k.read || 0), 0);
    // the figure lives in one place, the hero; the status bar states the state only
    // the reading state is said where the eye is: the hero line and the list's own empty state.
    // The bar below is left to say only that nothing has been run.
    $('statusLast').textContent = '';
    const sub = $('sObjSub');
    if (sub) sub.textContent = 'Reading the schema \u2014 ' + fmt(total) + ' objects so far';
    const num = $('sDiff');
    if (num && !state.summary) num.textContent = '\u2014';
    const dc = $('dcount');
    if (dc && !state.summary) dc.textContent = '\u2014';
    const body = $('rows');
    if (body && !state.summary) {
      body.innerHTML = '<div class="empty"><b>Reading both databases</b><span>The objects appear here as soon as the read finishes.</span></div>';
    }
  }

  const KIND_ORDER = ['Table', 'View', 'Procedure', 'Function', 'Trigger', 'Sequence', 'Synonym', 'Permission'];

  // How many objects of one kind the current view shows. The dropdown used to print every object of
  // that kind, so "Table (580)" narrowed the list to three rows; the label is now the number of rows
  // that choosing it gives.
  function kindCount(k, status) {
    const c = k || {};
    const diffs = (c.different || 0) + (c.onlySource || 0) + (c.onlyTarget || 0) + (c.failed || 0);
    switch (status) {
      case 'differences': return diffs;
      case 'different': return c.different || 0;
      case 'formatting': return c.formattingOnly || 0;
      case 'same': return c.same || 0;
      case 'onlysource': return c.onlySource || 0;
      case 'onlytarget': return c.onlyTarget || 0;
      case 'failed': return c.failed || 0;
      default: return (c.same || 0) + diffs;
    }
  }

  const KIND_LABEL = {
    Table: 'Tables', View: 'Views', Procedure: 'Procedures', Function: 'Functions',
    Trigger: 'Triggers', Sequence: 'Sequences', Synonym: 'Synonyms', Permission: 'Permissions'
  };

  // The type chips: one per kind with the number of objects the current view shows for it, and an
  // "All" chip. Every number on them is objects, and they are the only type filter.
  function renderCounts(kinds) {
    const box = $('kinds');
    if (!box) return;
    const rows = (kinds || []).map((k) => ({ kind: k.kind, n: kindCount(k, state.status) }))
      .sort((a, b) => KIND_ORDER.indexOf(a.kind) - KIND_ORDER.indexOf(b.kind));
    const all = rows.reduce((n, k) => n + k.n, 0);
    const chip = (k) => '<button type="button" class="kchip' + (state.kind === (k ? k.kind : null) || (!k && !state.kind) ? ' on' : '') +
      '" data-kind="' + esc(k ? k.kind : '') + '">' +
      esc(k ? (KIND_LABEL[k.kind] || k.kind) : 'All') + ' <b>' + fmt(k ? k.n : all) + '</b></button>';
    // spread, not .concat: the 2008 guard scans this file for SQL keywords and "concat" trips it
    const chips = [chip(null), ...rows.map(chip)];
    // Every kind is always on screen with its number: the band is full width, so all of them fit on
    // one row and there is nothing to open and nothing to fold away.
    box.innerHTML = chips.join('');
    [...box.querySelectorAll('.kchip')].forEach((b) => b.addEventListener('click', (e) => {
      e.stopPropagation();
      state.kind = b.dataset.kind || null;
      state.selected = null;
      renderCounts(state.summary ? state.summary.kinds : []);
      loadObjects();
    }));
    const cs = $('counts');
    if (cs) [...cs.querySelectorAll('.cnt')].forEach((b) => b.classList.toggle('on', b.dataset.status === state.status));
  }



  let listToken = 0;
  ['DOMContentLoaded', 'load', 'pageshow'].forEach((ev) => window.addEventListener(ev, () => {
    setTimeout(clearUnaskedSearch, 0);
    setTimeout(clearUnaskedSearch, 400);
    setTimeout(clearUnaskedSearch, 1500);
  }));

  async function loadObjects() {
    const token = ++listToken;
    const params = new URLSearchParams({ kind: state.kind || '', status: state.status, q: state.q });
    const r = await fetch('api/objects/' + state.jobId + '?' + params);
    const j = await r.json();
    if (token !== listToken) return;
    state.rows = j.items || [];
    // when a filter is narrowing the list, say so: "3 of 265", never a bare 3
    const dc = $('dcount');
    if (dc) {
      const c = state.summary ? state.summary.counts : null;
      const changed = c ? (c.changed ?? (c.different + c.onlySource + c.onlyTarget + (c.failed || 0))) : 0;
      const shown = j.count || 0;
      // the formatting-only view has its own name: these objects are not changes and are never
      // added to the changed count, so the list must not call them changed either
      if (state.status === 'formatting') {
        const all = c ? (c.formattingOnly || 0) : 0;
        dc.textContent = shown === all ? fmt(shown) + ' formatting only' : fmt(shown) + ' of ' + fmt(all) + ' formatting only';
      } else {
        dc.textContent = shown === changed ? fmt(shown) + ' changed' : fmt(shown) + ' of ' + fmt(changed) + ' changed';
      }
      paintFilterClear();
    }
    renderRows();
  }

  // The statements one object brings, additive only: a destructive statement is never picked up by a
  // tick on a row, it stays held back until he asks for it.
  function statementsFor(o) {
    const full = (o.schema + '.' + o.name).toLowerCase();
    return syncState.items.filter((st) => !st.destructive && !st.manual && String(st.objectName || '').toLowerCase() === full);
  }

  // A statement the plan says cannot be run as generated: the reason is shown on the row, and the row
  // starts unticked. It is not hidden - he can still tick it and read the server's answer.
  function manualFor(o) {
    const full = (o.schema + '.' + o.name).toLowerCase();
    const m = syncState.items.filter((st) => st.manual && String(st.objectName || '').toLowerCase() === full);
    return m.length ? (m[0].manualWhy || 'this one needs a hand on the server first') : '';
  }

  function rowPicked(o) {
    const st = statementsFor(o);
    return st.length > 0 && st.every((st2) => syncState.selected.has(st2.index));
  }

  function rowHtml(o) {
    const st = statementsFor(o);
    const on = st.length > 0 && st.every((x) => syncState.selected.has(x.index));
    const cls = 'st-' + ({ different: 'diff', formatting: 'fmt', onlysource: 'src', onlytarget: 'tgt', failed: 'fail', same: 'same' }[o.status] || 'diff');
    const manual = manualFor(o);
    const right = manual
      ? '<span class="why man" title="' + esc(manual) + '">needs a hand</span>'
      : ((o.status === 'failed' && o.error)
        ? '<span class="why" title="' + esc(o.error) + '">' + esc(o.error) + '</span>'
        : (o.changes ? fmt(o.changes) : (o.status === 'onlysource' ? '+' : (o.status === 'onlytarget' ? '\u2013' : ''))));
    const tip = manual ? manual : (o.status === 'failed' && o.error) ? o.error
      : (o.changes ? fmt(o.changes) + ' ' + o.unit + (o.changes === 1 ? '' : 's') + ' changed inside this object'
                   : (o.summary || ''));
    return '<div class="r ' + cls + '" data-key="' + esc(o.key) + '" title="' + esc(tip) + '">' +
      '<label class="cbx"' + (st.length ? ' title="Tick this object to include it in the run"' : ' title="' + esc(manual || 'Nothing to run for this object') + '"') + '>' +
      '<input type="checkbox" data-key="' + esc(o.key) + '"' + (on ? ' checked' : '') + (st.length ? '' : ' disabled') + ' /><span></span></label>' +
      '<span class="nm">' + (String(o.schema).toLowerCase() === 'dbo' ? '' : '<span class="sch">' + esc(o.schema) + '.</span>') + esc(o.name) + '</span>' +
      '<span class="ch">' + right + '</span></div>';
  }

  // One group per type, a sticky header per group carrying its count, then its rows.
  function renderRows() {
    const rows = state.rows || [];
    const box = $('rows');
    if (!box) return;
    if (!rows.length) {
      box.innerHTML = '<div class="empty"><b>Nothing here</b><span>No object of this type matches the filter.</span></div>';
      syncPickAll();
      paintFooter();
      return;
    }
    // grouped by what happened to the object: the type is already the chip row above
    const GROUPS = [
      ['different', 'Different', 'diff'],
      ['formatting', 'Formatting only', 'fmt'],
      ['onlysource', 'Only in source', 'src'],
      ['onlytarget', 'Only in target', 'tgt'],
      ['failed', 'Could not be read', 'fail']
    ];
    const html = [];
    GROUPS.forEach(([status, label, cls]) => {
      const items = rows.filter((o) => o.status === status);
      if (!items.length) return;
      const c = state.summary ? state.summary.counts : null;
      const whole = c ? ({ different: c.different, formatting: c.formattingOnly || 0, onlysource: c.onlySource, onlytarget: c.onlyTarget, failed: c.failed || 0 }[status] || 0) : 0;
      const count = items.length === whole ? fmt(items.length) : fmt(items.length) + ' of ' + fmt(whole);
      html.push('<div class="grp"><i class="gd ' + cls + '"></i><span class="gn">' + esc(label) + '</span>' +
        '<span class="gc">' + count + '</span></div>');
      items.forEach((o) => html.push(rowHtml(o)));
    });
    // anything the five groups do not cover still has to appear
    const known = new Set(GROUPS.map((g) => g[0]));
    rows.filter((o) => !known.has(o.status)).forEach((o) => html.push(rowHtml(o)));
    box.innerHTML = html.join('');
    [...box.querySelectorAll('.r')].forEach((el) => el.addEventListener('click', (e) => {
      if (e.target.closest('.cbx')) return;   // a tick is not a selection of the object
      select(el.dataset.key, el);
    }));
    [...box.querySelectorAll('.cbx input')].forEach((el) => el.addEventListener('change', () => {
      const o = rows.find((x) => x.key === el.dataset.key);
      if (o) toggleObject(o);
    }));
    [...box.querySelectorAll('.r')].forEach((el) => el.classList.toggle('on', el.dataset.key === state.selected));
    syncPickAll();
    paintFooter();
    sizeRows();
  }

  // A tick on a row selects that object's additive statements, or clears them.
  function toggleObject(o) {
    const st = statementsFor(o);
    if (!st.length) return;
    const on = st.every((x) => syncState.selected.has(x.index));
    st.forEach((x) => { if (on) syncState.selected.delete(x.index); else syncState.selected.add(x.index); });
    renderSyncScript();
    renderRows();
    markSelectedStatement();
  }

  // the header tick: every object in the list, or none of them
  function syncPickAll() {
    const box = $('pickAll');
    if (!box) return;
    const rows = state.rows || [];
    let ticked = 0, withWork = 0;
    rows.forEach((o) => {
      const st = statementsFor(o);
      if (!st.length) return;
      withWork++;
      if (st.every((x) => syncState.selected.has(x.index))) ticked++;
    });
    box.checked = withWork > 0 && ticked === withWork;
    box.indeterminate = ticked > 0 && ticked < withWork;
    box.disabled = withWork === 0;
  }

  const pickAllBox = $('pickAll');
  if (pickAllBox) pickAllBox.addEventListener('change', () => {
    const want = pickAllBox.checked;
    (state.rows || []).forEach((o) => {
      const st = statementsFor(o);
      if (!st.length) return;
      st.forEach((x) => { if (want) syncState.selected.add(x.index); else syncState.selected.delete(x.index); });
    });
    renderSyncScript();
    renderRows();
    markSelectedStatement();
  });

  const countsEl = $('counts');
  if (countsEl) [...countsEl.querySelectorAll('.cnt')].forEach((el) => el.addEventListener('click', () => {
    state.status = el.dataset.status;
    renderCounts(state.summary ? state.summary.kinds : []);
    loadObjects();
  }));

  const showAllBtn = $('showAll');
  if (showAllBtn) showAllBtn.addEventListener('click', async () => {
    state.showAll = !state.showAll;
    if (state.selected) await select(state.selected, $('rows').querySelector('.row.on'));
  });

  // The browser's own autofill writes the SQL login into the first text box it finds next to the
  // password field, and back-navigation restores what was there. The search box must only ever hold
  // what he typed, so a value that arrived without a keystroke is cleared.
  let searchTyped = false;
  function clearUnaskedSearch() {
    const el = $('search');
    if (!el || searchTyped || !el.value) return;
    el.value = '';
    if (state.q) { state.q = ''; if (state.jobId) loadObjects(); }
  }

  // The box starts read-only, so no browser or password manager can write into it: the attribute
  // is dropped only when he focuses it himself. Nothing from the connection ever lands here.
  (() => {
    const el = $('search');
    if (!el) return;
    const open = () => el.removeAttribute('readonly');
    el.addEventListener('focus', open);
    el.addEventListener('mousedown', open);
    el.addEventListener('touchstart', open, { passive: true });
    el.addEventListener('blur', () => { if (!el.value) el.setAttribute('readonly', 'readonly'); });
    setTimeout(clearUnaskedSearch, 2500);
  })();

  $('search').addEventListener('input', (e) => {
    searchTyped = true;
    clearTimeout(window.__q);
    window.__q = setTimeout(() => { state.q = e.target.value.trim(); if (state.jobId) loadObjects(); }, 220);
  });

  // A filtered list must say so, and must be one click away from showing everything again.
  function paintFilterClear() {
    const b = $('clearFilter');
    if (!b) return;
    const active = !!state.q || (state.status && state.status !== 'differences');
    b.classList.toggle('hidden', !active);
  }
  const clearAll = () => {
    state.q = '';
    state.status = 'differences';
    const s2 = $('search'); if (s2) { s2.value = ''; if (!s2.value) s2.setAttribute('readonly', 'readonly'); }
    const f = $('filterStatus'); if (f) f.value = 'differences';
    renderCounts(state.summary ? state.summary.kinds : []);
    if (state.jobId) loadObjects();
    paintFilterClear();
  };
  const cf = $('clearFilter'); if (cf) cf.addEventListener('click', clearAll);

  async function select(key, el) {
    state.selected = key;
    [...$('rows').querySelectorAll('.r')].forEach((r) => r.classList.toggle('on', r === el));
    const r = await fetch('api/object/' + state.jobId + '?key=' + encodeURIComponent(key) + (state.showAll ? '&all=true' : ''));
    const d = await r.json();
    state.selectedObj = d.name;
    renderDetail(d);
    markSelectedStatement();
    requestAnimationFrame(sizeRows);
  }

  // the statement for the selected object, tinted and scrolled into view
  function markSelectedStatement() {
    const list = $('syncList');
    if (!list) return;
    const nm = (state.selectedObj || '').split('.').pop().toLowerCase();
    let hit = null;
    [...list.querySelectorAll('.st')].forEach((el) => {
      const objLast = (el.dataset.obj || '').split('.').pop().toLowerCase();
      const on = !!nm && objLast === nm;
      el.classList.toggle('on', on);
      if (on && !hit) hit = el;
    });
    const pill = $('syncKind');
    if (pill) pill.textContent = hit ? (hit.dataset.kind || 'T-SQL') : 'T-SQL';
    if (hit) {
      // the selected block's own first line sits at the top of the panel, never above it
      const lr = list.getBoundingClientRect(), hr = hit.getBoundingClientRect();
      list.scrollTop = Math.max(0, list.scrollTop + (hr.top - lr.top));
    }
  }

  // the two panes: the same object from both databases, one row per aligned diff line, the
  // differing lines carrying the amber wash and the inset bar on the side they belong to
  function renderDetail(d) {
    const srcDb = (sides.src && sides.src.db) || 'source';
    const tgtDb = (sides.tgt && sides.tgt.db) || 'target';
    const srcSrv = (sides.src && sides.src.server) || '';
    const tgtSrv = (sides.tgt && sides.tgt.server) || '';
    const setT = (id, v) => { const el = $(id); if (el) el.textContent = v; };
    // each pane says which connection it is showing, and the bar above them names the object
    // plain "SOURCE  ACCOUNT": the database name only. A local server reports itself as ".", which
    // has no business in front of a database name; the full connection is on the pane's tooltip.
    const local = isLocalServer;
    setT('psrcConn', srcDb);
    setT('ptgtConn', tgtDb);
    const sc = $('psrcConn'); if (sc) sc.title = (local(srcSrv) ? '' : srcSrv + ' / ') + srcDb;
    const tc = $('ptgtConn'); if (tc) tc.title = (local(tgtSrv) ? '' : tgtSrv + ' / ') + tgtDb;
    setT('psrcDb', '');
    setT('ptgtDb', '');
    setT('objName', d.name || '');
    setT('objKind', d.kind || '');
    const ob = document.querySelector('.objbar');
    if (ob) ob.classList.toggle('hide', !d.name);
    const changeRows = (d.groups || []).reduce((n, g) => n + g.rows.filter((r) => r.status !== 'same').length, 0);
    // a formatting-only object says so on the bar above the panes: the panes show the real layout,
    // and nothing here is a change or will be run
    setT('objMeta', d.status === 'formatting'
      ? 'formatting only \u00b7 nothing to run'
      : (d.code ? '' : (changeRows ? fmt(changeRows) + ' change' + (changeRows === 1 ? '' : 's') : '')));

    const src = $('paneSrc'), tgt = $('paneTgt');
    const note = (t) => '<div class="empty-note"><span class="t">' + t + '</span><span class="d">Nothing to show for this object.</span></div>';
    // a read that failed says so in the pane, with the message the reader got, never "No properties"
    const failure = (why) => '<div class="empty-note bad"><span class="t">This object could not be read</span>' +
      '<span class="d">' + esc(why) + '</span></div>';
    const sa = $('showAll');
    if (sa) { sa.classList.toggle('hidden', !d.code); sa.textContent = state.showAll ? 'Changes only' : 'Show all'; }

    // the strip of change marks down the right edge of a pane: where the differences sit
    const paintMap = (id, rows2) => {
      const el = $(id);
      if (!el) return;
      const n = rows2.length || 1;
      const marks = [];
      rows2.forEach((l, i) => {
        if (l.gap || l.status === 'same') return;
        const top = (i * 100 / n).toFixed(2);
        const gone = (l.sourceText == null || l.targetText == null) ? ' class="del"' : '';
        marks.push('<i style="top:' + top + '%"' + gone + '></i>');
      });
      el.innerHTML = marks.join('');
    };

    if (d.status === 'failed') {
      setT('psrcMeta', ''); setT('ptgtMeta', '');
      src.innerHTML = d.errorSource ? failure(d.errorSource) : note('Not read from source');
      tgt.innerHTML = d.errorTarget ? failure(d.errorTarget) : note('Not read from target');
      paintMap('mmapSrc', []); paintMap('mmapTgt', []);
      fitCode(src); fitCode(tgt);
      return;
    }

    if (d.code) {
      const changed = d.lines.filter((l) => l.status !== 'same' && !l.gap).length;
      const total = d.lines.filter((l) => !l.gap).length;
      const fmtOnly = d.status === 'formatting';
      setT('psrcMeta', fmtOnly ? 'formatting only \u00b7 nothing to run' : changed + ' of ' + total + ' lines differ');
      setT('ptgtMeta', fmtOnly ? 'formatting only \u00b7 nothing to run' : changed + ' of ' + total + ' lines differ');
      const a = [], b = [];
      d.lines.forEach((l) => {
        if (l.gap) {
          const h = '<div class="cl hunk"><span class="ln"></span><span class="tx">' + l.gapCount + (l.gapCount === 1 ? ' line' : ' lines') + ' \u2304</span></div>';
          a.push(h); b.push(h); return;
        }
        const sCls = l.status === 'same' ? '' : (l.sourceText == null ? 'dph' : (fmtOnly ? 'dfm' : 'dch'));
        const tCls = l.status === 'same' ? '' : (l.targetText == null ? 'dph' : (fmtOnly ? 'dfm' : 'dch'));
        a.push('<div class="cl ' + sCls + '"><span class="ln">' + (l.sourceLine == null ? '' : l.sourceLine) + '</span>' +
          '<span class="tx">' + (l.sourceText == null ? '' : hl(l.sourceText)) + '</span></div>');
        b.push('<div class="cl ' + tCls + '"><span class="ln">' + (l.targetLine == null ? '' : l.targetLine) + '</span>' +
          '<span class="tx">' + (l.targetText == null ? '' : hl(l.targetText)) + '</span></div>');
      });
      src.innerHTML = a.join('') || note('Empty definition');
      tgt.innerHTML = b.join('') || note('Empty definition');
      const ms = $('mmapSrc'), mt = $('mmapTgt');
      if (ms) ms.classList.toggle('fmt', fmtOnly);
      if (mt) mt.classList.toggle('fmt', fmtOnly);
      paintMap('mmapSrc', d.lines);
      paintMap('mmapTgt', d.lines);
      fitCode(src); fitCode(tgt);
    } else {
      const a = [], b = [], flat = [];
      (d.groups || []).forEach((g) => {
        const h = '<div class="cl hunk"><span class="ln"></span><span class="tx">' + esc(g.group.toUpperCase()) + '</span></div>';
        a.push(h); b.push(h);
        g.rows.forEach((row) => {
          flat.push(row);
          const cls = row.status === 'same' ? '' : 'dch';
          const label2 = esc(row.name.split(':').pop()) + ': ';
          a.push('<div class="cl ' + (row.source ? cls : 'dph') + '"><span class="ln"></span><span class="tx">' + label2 +
            (row.source ? esc(stripOrder(row.source)) : 'not in source') + '</span></div>');
          b.push('<div class="cl ' + (row.target ? cls : 'dph') + '"><span class="ln"></span><span class="tx">' + label2 +
            (row.target ? esc(stripOrder(row.target)) : 'not in target') + '</span></div>');
        });
      });
      src.innerHTML = a.join('') || note('No properties');
      tgt.innerHTML = b.join('') || note('No properties');
      paintMap('mmapSrc', flat);
      paintMap('mmapTgt', flat);
      fitCode(src); fitCode(tgt);
    }
  }

  // The panes' shipped empty state, kept so a reset can put it back exactly as designed.
  const PANE_EMPTY = { src: '', tgt: '' };
  (function snapPaneEmpties() {
    const a = $('paneSrc'), b = $('paneTgt');
    if (a && a.querySelector('.empty')) PANE_EMPTY.src = a.innerHTML;
    if (b && b.querySelector('.empty')) PANE_EMPTY.tgt = b.innerHTML;
  })();

  // A comparison belongs to one pair of databases. When a side is switched to another database the
  // numbers, the list and the two panes describe something that is no longer selected, so they go.
  function resetResults(why) {
    if (!state.summary && !state.jobId && !(state.rows && state.rows.length)) return;
    state.summary = null;
    state.rows = [];
    state.jobId = null;
    state.kind = null;
    state.selected = null;
    state.lost = false;
    state.comparing = false;
    const kinds = $('kinds'); if (kinds) kinds.innerHTML = '';
    const dc = $('dcount'); if (dc) dc.textContent = '0 of 0';
    const rows = $('rows');
    if (rows) rows.innerHTML = '<div class="empty"><b>Not compared yet</b><span>' + esc(why) + '</span></div>';
    const on = $('objName'); if (on) on.textContent = '\u2014';
    const ok = $('objKind'); if (ok) ok.textContent = '';
    const ob = document.querySelector('.objbar'); if (ob) ob.classList.add('hide');
    // the panes go back to the empty state they shipped with, not a copy of it
    const ps = $('paneSrc');
    if (ps && PANE_EMPTY.src) ps.innerHTML = PANE_EMPTY.src;
    const pt = $('paneTgt');
    if (pt && PANE_EMPTY.tgt) pt.innerHTML = PANE_EMPTY.tgt;
    [['hDiff'], ['hSrc'], ['hTgt'], ['hFail']].forEach(([id]) => { const el = $(id); if (el) el.textContent = '\u2014'; });
    const chg = $('sDiffChg'); if (chg) chg.textContent = '';
    paintFooter();
    paintPrimary();
  }

  // sync stage ------------------------------------------------------------------------------
  const syncState = { items: [], selected: new Set(), loaded: false, warnings: [], recompare: true };

  // A script built for one pair of databases must never be applied to another. Any change to a
  // server, login, auth mode, password or picked database clears the plan: the list, the selected
  // statements, the open confirmation and the result all go, and a fresh compare plus a fresh
  // confirmation are needed before anything can execute.
  function invalidatePlan(why) {
    const had = syncState.loaded || syncState.items.length > 0;
    syncState.items = [];
    syncState.selected = new Set();
    syncState.loaded = false;
    const script = $('syncScript'); if (script) script.textContent = '';
    const counts = $('syncCounts'); if (counts) counts.innerHTML = '<b>0</b> statements';
    paintFooter();
    paintPrimary();
    const exec = $('syncExecute'); if (exec) exec.disabled = true;
    const cf = $('execBar'); if (cf) { cf.classList.add('hidden'); cf.innerHTML = ''; }
    const cf2 = $('syncConfirm'); if (cf2) { cf2.classList.add('hide'); cf2.innerHTML = ''; }
    const res = $('syncResult'); if (res) { res.classList.add('hide'); res.innerHTML = ''; }
    if (had) {
      // the plan panel is gone from this layout, so the note goes where the eye is: the status line
      // and the list's own empty state. Writing to a missing element here is what crashed the page.
      $('statusLast').textContent = 'Connection changed: the pending plan was cleared.';
      const res2 = $('rows');
      if (res2 && !state.summary) {
        res2.innerHTML = '<div class="empty"><b>Plan cleared</b><span>' + esc(why) +
          ' Compare the two databases again; the script and its confirmation are rebuilt from the new comparison.</span></div>';
      }
    }
    paintDockTarget();
  }

  const connControls = '.dbrow, .authbtn, #srcServer, #tgtServer, #srcUser, #tgtUser, #srcPass, #tgtPass';
  document.addEventListener('input', (e) => {
    if (e.target && e.target.closest && e.target.closest(connControls)) invalidatePlan('A connection field changed.');
  }, true);
  document.addEventListener('click', (e) => {
    const el = e.target && e.target.closest ? e.target.closest(connControls) : null;
    if (!el) return;
    if (el.id === 'srcPass' || el.id === 'tgtPass') return; // typing is handled by the input listener
    invalidatePlan('A connection was changed.');
  }, true);

  async function loadSync() {
    if (!state.jobId) return;
    const r = await fetch('api/sync/' + state.jobId);
    if (!r.ok) return;
    const j = await r.json();
    syncState.items = j.statements || [];
    syncState.warnings = j.warnings || [];
    // destructive statements start unchecked: he has to tick them himself
    syncState.selected = new Set(syncState.items.filter((s) => !s.destructive && !s.manual).map((s) => s.index));
    syncState.loaded = true;
    renderSyncList();
    // the tick on every row comes from the plan, so the list is painted again once it is here
    if (state.rows && state.rows.length) renderRows();
  }

  function renderSyncList() {
    const list = $('syncList');
    if (!list) { renderSyncScript(); return; }
    const items = syncState.items;
    if (!items.length) {
      list.innerHTML = '<div class="empty-note"><span class="t">' +
        (state.jobId ? 'Nothing to sync' : 'No script yet') + '</span><span class="d">' +
        (state.jobId ? 'The two databases already match.' : 'The statements to sync appear here after a compare.') +
        '</span></div>';
      renderSyncScript();
      return;
    }
    list.innerHTML = items.map((s) => {
      const on = syncState.selected.has(s.index);
      const lines = String(s.text || '').replace(/\r/g, '').split('\n');
      const shown = lines.slice(0, 40);
      const more = lines.length - shown.length;
      const body = shown.map((ln, i) => '<div class="cl"><span class="ln">' + (i + 1) + '</span><span class="tx">' + hl(ln) + '</span></div>').join('') +
        (more > 0 ? '<div class="cl hunk"><span class="ln"></span><span class="tx">\u22ef ' + more + ' more lines</span></div>' : '');
      return '<div class="st ' + (s.destructive ? 'dstr' : '') + '" data-i="' + s.index + '" data-obj="' + esc(s.objectName || '') + '" data-kind="' + esc(s.kind || '') + '">' +
        '<div class="cl shdr"><input type="checkbox" data-i="' + s.index + '"' + (on ? ' checked' : '') + ' />' +
        '<span class="cm">-- ' + esc(s.objectName || '') + ' \u00b7 ' + esc(s.kind || '') + '</span>' +
        '<span class="flag ' + (s.destructive ? 'd' : '') + '">' + (s.destructive ? 'destructive' : 'additive') + '</span></div>' + body + '</div>';
    }).join('');
    [...list.querySelectorAll('input[type=checkbox]')].forEach((el) => el.addEventListener('change', () => {
      const i = +el.dataset.i;
      if (el.checked) syncState.selected.add(i); else syncState.selected.delete(i);
      renderSyncList();
      markSelectedStatement();
      renderSyncScript();
    }));
    markSelectedStatement();
    fitCode(list);
    renderSyncScript();
  }

  function renderSyncScript() {
    const chosen = syncState.items.filter((s) => syncState.selected.has(s.index));
    const dest = chosen.filter((s) => s.destructive).length;
    const counts = $('syncCounts');
    if (counts) counts.innerHTML = syncState.items.length + ' statement' + (syncState.items.length === 1 ? '' : 's') +
      ' &middot; ' + syncState.items.filter((x) => x.destructive).length + ' destructive';
    const ex = $('syncExecute'); if (ex) ex.disabled = chosen.length === 0;
    paintFooter();
    paintPrimary();
    $('syncScript').textContent = chosen.length
      ? '-- Schema Compare sync script\n-- target only\n\n' + chosen.map((s) =>
          '-- ' + s.kind + ': ' + s.objectName + (s.destructive ? '  [destructive]' : '') + '\n' +
          s.text.replace(/^\s*GO\s*;?\s*$/gim, '').trim() + '\nGO').join('\n\n')
      : '-- nothing selected';
  }

  const copyBtn = $('syncCopy');
  if (copyBtn) copyBtn.addEventListener('click', async () => {
    try { await navigator.clipboard.writeText($('syncScript').textContent); copyBtn.textContent = 'Copied'; setTimeout(() => copyBtn.textContent = 'Copy', 1200); } catch { }
  });
  $('syncDownload').addEventListener('click', () => {
    const blob = new Blob([$('syncScript').textContent], { type: 'text/plain;charset=utf-8' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = 'sync-script.sql';
    a.click();
    URL.revokeObjectURL(a.href);
  });

  // The review step, in the order SQL Compare puts it: what the script does, then what could go wrong.
  function summaryLine(chosen) {
    const order = ['Create', 'Alter', 'Drop', 'Index and keys', 'Permissions'];
    const bits = [];
    order.forEach((g) => {
      const n = chosen.filter((x) => (x.group || '') === g).length;
      if (n) bits.push(n + ' ' + g.toLowerCase());
    });
    chosen.forEach((x) => {
      if (order.indexOf(x.group || '') < 0) bits.push('1 ' + String(x.group || 'other').toLowerCase());
    });
    return 'In this script: ' + (bits.length ? bits.join(' \u00b7 ') : 'no statements') + '.';
  }

  function warningsHtml(chosen, dest, skipped, removals, manualCount) {
    const items = [];
    (syncState.warnings || []).forEach((w) => items.push(esc(w)));
    if (dest) items.push(dest + ' destructive statement' + (dest === 1 ? '' : 's') + ' is included: it removes something from the target.');
    if (skipped) items.push(skipped + ' statement' + (skipped === 1 ? '' : 's') + ' the plan marks destructive stay unticked (' + removals + ' of them are removals from the target).');
    if (manualCount) items.push(manualCount + ' statement' + (manualCount === 1 ? '' : 's') + ' need' + (manualCount === 1 ? 's' : '') + ' a hand on the server first and stay unticked.');
    if (!items.length) return '<span class="note warn"><b>Warnings</b> None: every statement in this run is additive.</span>';
    return '<span class="note warn"><b>Warnings</b> ' + items.map((x) => '\u2022 ' + x).join(' ') + '</span>';
  }

  function askRun() {
    const chosen = syncState.items.filter((s) => syncState.selected.has(s.index));
    if (!chosen.length) return;
    const dest = chosen.filter((s) => s.destructive).length;
    const skipped = syncState.items.filter((x) => x.destructive).length;
    const removals = (state.summary && state.summary.counts ? state.summary.counts.onlyTarget : 0) || 0;
    const t = sides.tgt;
    const names = [];
    chosen.forEach((st) => { const n = st.objectName || '(unnamed)'; if (names.indexOf(n) < 0) names.push(n); });
    const preview = names.slice(0, 6).join(', ') + (names.length > 6 ? ' and ' + (names.length - 6) + ' more' : '');
    const manualCount = syncState.items.filter((s) => s.manual).length;
    const bar = $('execBar');
    bar.classList.remove('hidden');
    bar.innerHTML = '<b>Run ' + chosen.length + ' statement' + (chosen.length === 1 ? '' : 's') + ' on ' +
      (isLocalServer(t.server) ? 'this server / ' : esc(t.server) + ' / ') + esc(t.db || 'no database') + '?</b>' +
      '<span class="note">' + esc(preview) + '</span>' +
      '<span class="note">' + summaryLine(chosen) + '</span>' +
      warningsHtml(chosen, dest, skipped, removals, manualCount) +
      '<span class="note opt"><label><input type="checkbox" id="cfRecompare"' + (syncState.recompare ? ' checked' : '') +
      ' /> Recompare after the run</label> A statement that fails does not stop the run; the report names it and why. ' +
      'Applied statements stay applied until you run the undo script.</span>' +
      '<span class="rt"><button type="button" class="primary" id="cfRun" style="height:28px;padding:0 12px">Run on target</button>' +
      '<button type="button" class="ghost" id="cfCancel">Cancel</button></span>';
    const rc = $('cfRecompare');
    if (rc) rc.addEventListener('change', () => { syncState.recompare = !!rc.checked; });
    $('cfCancel').addEventListener('click', () => { bar.classList.add('hidden'); bar.innerHTML = ''; });
    $('cfRun').addEventListener('click', () => { bar.classList.add('hidden'); bar.innerHTML = ''; runPlan(); });
  }
  const exBtn = $('syncExecute');
  if (exBtn) exBtn.addEventListener('click', askRun);

  async function runPlan() {
    const indices = [...syncState.selected].sort((a, b) => a - b);
    if (!indices.length) return;
    $('syncExecute').disabled = true;
    $('syncResult').classList.remove('hide');
    $('syncResult').innerHTML = '<div class="rh">Running ' + indices.length + ' statements on the target&hellip;</div>';
    try {
      const r = await fetch('api/sync/' + state.jobId + '/execute', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ indices, target: readSide('tgt'), simulateFailure: new URLSearchParams(location.search).get('faildemo') === '1' })
      });
      const j = await r.json();
      renderSyncResult(j);
      if ((j.ok || (j.applied || 0) > 0) && syncState.recompare) {
        // a successful run is followed by a fresh compare, so the counts above are never stale
        let how = 'the same databases were compared again';
        if (!j.simulated && sides.src.db && sides.tgt.db) { runCompare(); how = 'a new compare of the two databases started'; }
        else if (state.jobId) { await loadSummary(); how = 'the sample snapshot was read again'; }
        const note = document.createElement('div');
        note.className = 'paths';
        note.innerHTML = '<span class="good">Comparison refreshed</span> &mdash; ' + how + ' after the run.';
        $('syncResult').appendChild(note);
      } else if (j.ok || (j.applied || 0) > 0) {
        const note = document.createElement('div');
        note.className = 'paths';
        note.innerHTML = 'Not re-compared: you turned that option off. Press Compare to refresh the counts above.';
        $('syncResult').appendChild(note);
      }
    } catch (e) {
      $('syncResult').innerHTML = '<div class="rh"><span class="bad">The run could not start</span></div><div class="paths">' + esc(String(e)) + '</div>';
    } finally {
      const ex = $('syncExecute'); if (ex) ex.disabled = syncState.selected.size === 0;
      paintFooter(); paintPrimary();
    }
  }

  // The report after a run: what applied, what did not, and the server's own reason for each one.
  // A failing statement never stops the run, so the report is a list, not a single error.
  function renderSyncResult(j) {
    const el = $('syncResult');
    el.classList.remove('hide');
    if (!j.statements) {
      el.innerHTML = '<div class="rh"><span class="bad">Not executed</span></div><div class="paths">' + esc(j.error || 'The server gave no reason.') + '</div>';
      return;
    }
    const all = j.statements;
    const failed = all.filter((x) => !x.ok && !x.skipped);
    const skipped = all.filter((x) => x.skipped);
    const applied = all.filter((x) => x.ok);
    const ok = failed.length === 0;
    const head = '<div class="rh"><span class="' + (ok ? 'good' : 'bad') + '">' +
      (ok ? 'Applied' : 'Applied with failures') + '</span>' +
      '<span class="sub">' + applied.length + ' of ' + all.length + ' statement' +
      (all.length === 1 ? '' : 's') + ' applied in ' + (j.elapsedMs || 0) + ' ms' +
      (j.simulated ? ' \u00b7 sample run, nothing was executed' : '') + '</span>' +
      '<button type="button" class="x" id="closeSync" title="Close the report">&#10005;</button></div>';
    const why = failed.length
      ? '<div class="rrows">' + failed.map((x) =>
          '<div class="rrow fail"><span class="ko">&#10005;</span><span class="nm">' + esc(x.kind) + ' ' + esc(x.objectName) + '</span>' +
          '<span class="why">' + esc(x.error || 'the server gave no reason') + '</span></div>').join('') + '</div>'
      : '';
    const notRun = skipped.length
      ? '<div class="paths">' + skipped.length + ' statement' + (skipped.length === 1 ? '' : 's') + ' did not run:' +
        skipped.slice(0, 8).map((x) => '<br>' + esc(x.kind) + ' ' + esc(x.objectName) + ' - ' + esc(x.error || 'no reason given')).join('') +
        (skipped.length > 8 ? '<br>and ' + (skipped.length - 8) + ' more, listed in the log' : '') + '</div>'
      : '';
    const rows = applied.slice(0, 60).map((x) =>
      '<div class="rrow"><span class="ok">&#10003;</span><span class="nm">' + esc(x.kind) + ' ' + esc(x.objectName) +
      (x.rewritten ? ' <span class="rw">' + esc(x.rewritten) + '</span>' : '') + '</span>' +
      '<span class="ms">' + (x.elapsedMs || 0) + ' ms</span></div>').join('');
    const paths = '<div class="paths">script: ' + esc(j.rollbackFile || 'not written') +
      (j.undoFile ? '<br>undo: ' + esc(j.undoFile) : '') +
      (j.logFile ? '<br>log: ' + esc(j.logFile) : '') + '</div>';
    el.innerHTML = head + why + notRun + (rows ? '<div class="rrows">' + rows + '</div>' : '') + paths;
    const close = $('closeSync');
    if (close) close.addEventListener('click', () => { el.classList.add('hide'); el.innerHTML = ''; });
    // the bottom bar says what happened, so "Nothing has been run" is never left standing after a run
    const when = new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    state.lastRun = 'Last run at ' + when + ': ' + applied.length + ' applied' +
      (failed.length ? ', ' + failed.length + ' failed' : '') +
      (skipped.length ? ', ' + skipped.length + ' not attempted' : '') +
      (j.simulated ? ' (sample run, nothing was executed).' : '.');
    paintFooter();
  }

  async function startDemo(kind) {
    $('sampleTag').classList.remove('hide');
    const r = await fetch('api/demo' + (kind === 'midread' ? '?freeze=true' : ''), { method: 'POST' });
    if (!r.ok) return;
    const j = await r.json();
    state.jobId = j.jobId;
    ['src', 'tgt'].forEach((k) => { closePops(null); soft('prog' + cap(k)).classList.remove('hide'); });
    soft('dotSource').classList.add('busy'); soft('dotTarget').classList.add('busy');
    if (kind === 'midread') {
      // a running compare shows the two databases it is reading, not an empty picker
      sides.src.server = 'SRV-SQL01'; sides.src.db = 'ICS_ZOOM_PROD'; sides.src.connected = true;
      sides.src.edition = 'SQL Server 2019'; sides.src.user = 'sa';
      sides.tgt.server = 'SRV-SQL02\\ICS'; sides.tgt.db = 'ICS_ZOOM_TEST'; sides.tgt.connected = true;
      sides.tgt.edition = 'SQL Server 2016'; sides.tgt.user = 'sa';
      state.comparing = true;
      paintSide('src'); paintSide('tgt'); paintStatus(); paintPrimary();
      await new Promise((res) => setTimeout(res, 700));
      paintProgress(await (await fetch('api/progress/' + state.jobId)).json());
      poll();   // a running compare keeps asking, so a dead app is noticed instead of left as a hang
      return;
    }
    paintProgress(await (await fetch('api/progress/' + state.jobId)).json());
    await loadSummary();
    // demo picks so the persistent database switcher has something to show (SAMPLE DATA)
    sides.src.server = 'SRV-SQL01'; sides.src.db = 'ICS_ZOOM_PROD';
    sides.tgt.server = 'SRV-SQL02\\ICS'; sides.tgt.db = 'ICS_ZOOM_TEST';
    const sizes = [18432, 9216, 4300, 780, 1450, 2260, 610, 340, 120, 96, 48];
    const mk = (names, compat) => names.map((n, i) => ({ name: n, system: false, state: 'ONLINE', recovery: 'FULL', compat: compat, sizeMb: sizes[i % sizes.length] }));
    sides.src.dbs = mk(['ICS_ZOOM_PROD', 'ICS_ZOOM_BACKUP', 'ICS_ZOOM_OLD', 'HR_CLOCK', 'HR_CLOCK_ARCH', 'SALES_REPORT', 'SALES_ARCHIVE', 'GEN_LEDGER', 'DOC_ARCHIVE', 'ST_ITEM', 'FIN_YEAR_2024'], '150');
    sides.tgt.dbs = mk(['ICS_ZOOM_TEST', 'ICS_ZOOM_DEV', 'ICS_ZOOM_STAGE', 'HR_CLOCK_TEST', 'HR_CLOCK_DEV', 'SALES_REPORT_TEST', 'SALES_REPORT_DEV', 'GEN_LEDGER_DEV', 'DOC_ARCHIVE_DEV', 'ST_ITEM_TEST', 'FIN_YEAR_2023'], '140');
    $('srcServer').value = sides.src.server; $('tgtServer').value = sides.tgt.server;
    $('srcUser').value = 'sa'; $('tgtUser').value = 'sa';
    $('srcPass').value = ''; $('tgtPass').value = '';
    sides.src.connected = true; sides.tgt.connected = true;
    // a short compare history, so the list shows what it does on a real machine
    const ago = (h) => new Date(Date.now() - h * 3600e3).toISOString();
    state.compared = {
      'srv-sql01|ics_zoom_prod': ago(2),
      'srv-sql01|ics_zoom_backup': ago(26),
      'srv-sql01|hr_clock': ago(24 * 5),
      'srv-sql02\\ics|ics_zoom_test': ago(2)
    };
    sides.src.edition = 'SQL Server 2019'; sides.tgt.edition = 'SQL Server 2016';
    sides.src.user = 'sa'; sides.tgt.user = 'sa';
    paintSide('src'); paintSide('tgt');
    paintStatus();
    // no kind filter: the list must show exactly the differences the cards count
    state.kind = null; await loadObjects();

  }

  // ---- the two database dropdowns ---------------------------------------------------------
  const popFor = (k) => $('pop' + cap(k));
  function closePops(except) {
    for (const k of ['src', 'tgt']) {
      if (k === except) continue;
      const pop = popFor(k);
      if (pop) pop.classList.add('hide');
      const btn = $('pick' + cap(k));
      if (btn) btn.setAttribute('aria-expanded', 'false');
    }
  }
  // Clicking dead space in the picker puts the caret back on the first field.
  // It must never do that when the click landed on something the user is using,
  // and never while a field inside the picker already has the caret.
  const isField = (el) => !!el && /^(INPUT|SELECT|TEXTAREA)$/.test(el.tagName);
  for (const k of ['src', 'tgt']) {
    const pick = $('pick' + cap(k));
    if (!pick) continue;
    pick.addEventListener('click', (e) => {
      const t = e.target;
      if (t && t.closest && t.closest('input, select, textarea, button, label, a, .pr, .dbrow')) return;
      const active = document.activeElement;
      if (isField(active) && pick.contains(active)) return;
      const first = $(k + 'Server');
      if (first && first.offsetParent !== null) first.focus();
    });
  }
  document.addEventListener('keydown', (e) => {
    if (e.key !== 'Escape') return;
    closePickers();
    closePops(null);
  });
  document.addEventListener('click', (e) => {
    const b = e.target && e.target.closest ? e.target.closest('[data-change]') : null;
    if (!b) return;
    const k = b.dataset.change;
    sides[k].connected = false;
    sides[k].dbs = [];
    sides[k].db = '';
    paintSide(k);
    invalidatePlan('A connection was changed.');
    const first = $(k + 'Server');
    if (first) first.focus();
  });

  $('filterStatus').addEventListener('change', (e) => {
    state.status = e.target.value || 'differences';
    state.selected = null;
    if (state.jobId) loadObjects();
  });

  const kindSel = $('filterKind');
  if (kindSel) kindSel.addEventListener('change', (e) => {
    state.kind = e.target.value || null;
    state.selected = null;
    renderCounts(state.summary ? state.summary.kinds : []);
    loadObjects();
  });

  // One source of truth: the same `connected` flag the chip paints, so the bar can never disagree
  // with the chip at the top of the page.
  function paintStatus() {
    for (const k of ['src', 'tgt']) {
      const s = sides[k];
      const el = $(k === 'src' ? 'statusSource' : 'statusTarget');
      if (!el) continue;
      const text = !s.connected
        ? s.name + ' not connected'
        : s.name + ': ' + (isLocalServer(s.server) ? '' : s.server + ' / ') + (s.db || 'no database chosen');
      el.innerHTML = '<i class="dot ' + (s.connected ? '' : 'idle') + '"></i>' + esc(text);
    }
    paintDockTarget();
  }

  paintSide('src');
  paintSide('tgt');
  paintStatus();
  if (!state.jobId) renderSyncList();
  // the first paint settles the flex heights, so measure once more after it, and keep
  // measuring whenever a list changes size (window resize, font load, a band growing)
  requestAnimationFrame(() => { sizeRows(); setTimeout(sizeRows, 120); });
  if (window.ResizeObserver) {
    const ro = new ResizeObserver(() => sizeRows());
    ['rows', 'listSource', 'listTarget', 'paneSrc', 'paneTgt'].forEach((id) => { const el = $(id); if (el) ro.observe(el); });
  }
  if (pageQuery.get('demo')) startDemo(pageQuery.get('demo'));

})();
