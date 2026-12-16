(() => {
  const $ = (id) => document.getElementById(id);
  const STORED = '__stored__';
  const state = { jobId: null, kind: null, status: 'all', q: '', selected: null, showAll: false, script: null, scriptGroup: null };

  const sides = {
    src: { name: 'Source', server: '', auth: 'sql', user: '', pass: '', storedPass: false, dbs: [], db: '' },
    tgt: { name: 'Target', server: '', auth: 'sql', user: '', pass: '', storedPass: false, dbs: [], db: '' }
  };

  // theme -----------------------------------------------------------------------------------
  const pageQuery = new URLSearchParams(location.search);
  setTheme(pageQuery.get('theme') || localStorage.getItem('theme') || 'light');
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

  // remember --------------------------------------------------------------------------------
  async function loadRemembered() {
    try {
      const r = await fetch('api/connection');
      if (!r.ok) return;
      const j = await r.json();
      if (j.protection) $('credNote').textContent =
        'The password is remembered on this machine, encrypted with ASP.NET Core Data Protection (' + j.protection +
        '). It is never stored in plain text, never logged, and never sent back to this page.';
      if (!j.server) return;
      for (const k of ['src', 'tgt']) {
        const s = sides[k];
        s.server = j.server; s.auth = j.auth || 'sql'; s.user = j.user || '';
        s.storedPass = !!j.hasPassword;
        $(k + 'Server').value = s.server;
        $(k + 'User').value = s.user;
        setAuth(k, s.auth);
        if (s.storedPass) {
          const p = $(k + 'Pass');
          p.value = '';
          p.placeholder = 'saved password in use';
          p.dataset.stored = '1';
          const chip = $('stored' + cap(k));
          if (chip) chip.classList.remove('hide');
        }
      }
    } catch { /* the page still works without it */ }
  }
  loadRemembered();

  // side wiring -----------------------------------------------------------------------------
  for (const k of ['src', 'tgt']) {
    const s = sides[k];
    $(k + 'Server').addEventListener('input', (e) => { s.server = e.target.value; s.dbs = []; s.db = ''; refreshPicked(k); updateCompareState(); });
    $(k + 'User').addEventListener('input', (e) => { s.user = e.target.value; });
    $(k + 'Pass').addEventListener('input', (e) => {
      s.pass = e.target.value; s.storedPass = false; delete e.target.dataset.stored; e.target.placeholder = '';
      const chip = $('stored' + cap(k)); if (chip) chip.classList.add('hide');
    });
    $(k + 'AuthPick').addEventListener('click', (e) => {
      const b = e.target.closest('[data-auth]');
      if (b) { setAuth(k, b.dataset.auth); s.dbs = []; s.db = ''; refreshPicked(k); }
    });
    $('load' + cap(k)).addEventListener('click', () => loadDatabases(k));
    const chg = $('chg' + cap(k));
    if (chg) chg.addEventListener('click', () => {
      const open = $('card' + cap(k)).classList.toggle('open');
      // changing the database must not cost the comparison that is already on screen
      if (open) { $('form' + cap(k)).classList.remove('hide'); $('prog' + cap(k)).classList.add('hide'); }
    });
    $('test' + cap(k)).addEventListener('click', () => test(k));
    $(k === 'src' ? 'dbFilterSource' : 'dbFilterTarget').addEventListener('input', (e) => renderDbList(k, e.target.value));
    $('sys' + cap(k)).addEventListener('change', () => { if (sides[k].dbs.length) loadDatabases(k); });
  }

  $('testBoth').addEventListener('click', async () => {
    $('testBoth').disabled = true;
    try { await test('src'); await test('tgt'); } finally { $('testBoth').disabled = false; }
  });

  function setAuth(k, auth) {
    const s = sides[k];
    s.auth = auth;
    [...$(k + 'AuthPick').children].forEach((b) => b.classList.toggle('on', b.dataset.auth === auth));
    const windows = auth === 'windows';
    $(k + 'UserField').classList.toggle('hide', windows);
    $(k + 'PassField').classList.toggle('hide', windows);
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
      trustServerCertificate: true,
      encrypt: true,
      remember: $('remember' + cap(k)) ? $('remember' + cap(k)).checked : true,
      includeSystem: $('sys' + cap(k)).checked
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
    if (exceptionName) {
      const d = document.createElement('span');
      d.className = 'srvmsg';
      d.textContent = exceptionName;
      el.appendChild(d);
    }
  }

  async function loadDatabases(k) {
    clearErrors(k);
    const btn = $('load' + cap(k));
    btn.disabled = true;
    $('msg' + cap(k)).textContent = 'connecting...';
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
      $('dbField' + cap(k)).classList.remove('hide');
      $('msg' + cap(k)).textContent = sides[k].dbs.length + ' databases';
      renderDbList(k, '');
      if (j.protection) sides[k].storedPass = true;
    } catch (e) {
      showError(k, 'server', { message: 'The request to the app failed: ' + e, serverMessage: '' }, 'ClientError');
    } finally {
      btn.disabled = false;
    }
  }

  function renderDbList(k, filter) {
    const s = sides[k];
    const list = $('dbList' + cap(k));
    const f = (filter || '').toLowerCase();
    const items = s.dbs.filter((d) => !f || d.name.toLowerCase().includes(f));
    if (!items.length) { list.innerHTML = '<div class="dbrow"><span class="nm">No database matches.</span></div>'; return; }
    list.innerHTML = items.map((d) =>
      '<div class="dbrow ' + (s.db === d.name ? 'on ' : '') + (d.system ? 'sys' : '') + '" data-name="' + d.name.replace(/"/g, '&quot;') + '">' +
      '<span class="nm">' + d.name + '</span>' +
      '<span class="meta">' + (d.system ? 'system' : d.state + ' &middot; ' + d.recovery + ' &middot; compat ' + d.compat) + '</span></div>').join('');
    [...list.querySelectorAll('.dbrow')].forEach((row) => row.addEventListener('click', () => {
      if (!row.dataset.name) return;
      s.db = row.dataset.name;
      [...list.querySelectorAll('.dbrow')].forEach((r) => r.classList.toggle('on', r === row));
      refreshPicked(k);
    }));
  }

  function refreshPicked(k) {
    const el = $('picked' + cap(k));
    const s = sides[k];
    el.textContent = s.db ? s.server + ' / ' + s.db : 'No database selected';
    const cdb = $('cdb' + cap(k));
    if (cdb) cdb.innerHTML = s.db
      ? '<span class="srvname">' + esc(s.server) + '</span><b>' + esc(s.db) + '</b>'
      : '<span class="srvname">' + esc(s.server || 'no server') + '</span><b>no database yet</b>';
    paintStatus();
    el.classList.toggle('has', !!s.db);
    updateCompareState();
  }

  function updateCompareState() {
    $('compareBtn').disabled = !(sides.src.db && sides.tgt.db && sides.src.server && sides.tgt.server);
  }

  async function test(k) {
    clearErrors(k);
    $('msg' + cap(k)).textContent = 'testing...';
    try {
      const r = await fetch('api/test', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(readSide(k, true)) });
      const j = await r.json();
      if (j.ok) {
        $('msg' + cap(k)).textContent = 'connected: ' + j.database + ' on SQL ' + j.version + ' (' + j.edition + ')';
        $('msg' + cap(k)).className = 'conn-msg ok';
        $('dot' + cap(k)).className = 'dot';
      } else {
        // the reason itself goes under the field that caused it, once; this line only marks state
        $('msg' + cap(k)).textContent = '';
        $('msg' + cap(k)).className = 'conn-msg bad';
        $('dot' + cap(k)).className = 'dot idle';
        showError(k, j.error.field, j.error, j.exception);
      }
    } catch (e) {
      $('msg' + cap(k)).textContent = '';
      showError(k, 'server', { message: 'The request to the app failed: ' + e, serverMessage: '' }, 'ClientError');
    }
  }

  // compare ---------------------------------------------------------------------------------
  $('compareBtn').addEventListener('click', async () => {
    $('compareBtn').disabled = true;
    clearErrors('src'); clearErrors('tgt');
    $('rows').innerHTML = '<div class="empty"><b>Reading both databases</b><span>The counts come from the catalogs first, then the code in batches.</span></div>';
    try {
      const r = await fetch('api/compare', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source: readSide('src'), target: readSide('tgt'), batchSize: 100, maxParallel: 4, ignoreFormatting: true })
      });
      const j = await r.json();
      if (!j.ok) {
        $('rows').innerHTML = '<div class="empty"><b>Could not start</b><span>' + (j.error && j.error.message ? j.error.message : j.error || '') + '</span></div>';
        $('compareBtn').disabled = false;
        return;
      }
      state.jobId = j.jobId;
      ['src', 'tgt'].forEach((k) => { $('form' + cap(k)).classList.add('hide'); $('prog' + cap(k)).classList.remove('hide'); });
      $('dotSource').classList.add('busy'); $('dotTarget').classList.add('busy');
      $('stateSource').textContent = 'reading'; $('stateTarget').textContent = 'reading';
      poll();
    } catch (e) {
      $('rows').innerHTML = '<div class="empty"><b>Could not start</b><span>' + e + '</span></div>';
      $('compareBtn').disabled = false;
    }
  });

  async function poll() {
    const r = await fetch('api/progress/' + state.jobId);
    if (!r.ok) return;
    const p = await r.json();
    paintProgress(p);
    if (p.phase === 'done') { await loadSummary(); return; }
    if (p.phase === 'error') { showRunError(p.error || 'The comparison failed.'); return; }
    setTimeout(poll, 350);
  }

  function paintProgress(p) {
    [['source', 'src'], ['target', 'tgt']].forEach(([side, k]) => {
      const s = p[side];
      $('state' + cap(k)).textContent = p.phase;
      $('dot' + cap(k)).className = 'dot ' + (p.phase === 'done' ? '' : 'busy');
      $(k + 'Label').textContent = s.label || '';
      const pct = s.total ? Math.round((s.read / s.total) * 100) : 0;
      const verb = p.phase === 'done' ? 'Read' : 'Reading';
      $(k + 'ProgLine').innerHTML = verb + ' <b>' + fmt(s.read) + '</b> / ' + fmt(s.total) + (s.failed ? ' &middot; <span class="failnote">' + s.failed + ' failed</span>' : '');
      $(k + 'Pct').textContent = pct + '%';
      $(k + 'Bar').style.width = pct + '%';
      if (p.phase !== 'done' && s.kinds && s.kinds.length) renderLiveRail(s.kinds);
    });
  }

  function showRunError(msg) {
    const bar = document.createElement('div');
    bar.className = 'errorbar';
    bar.textContent = msg;
    $('rows').innerHTML = '';
    $('rows').appendChild(bar);
    $('compareBtn').disabled = false;
  }

  async function loadSummary() {
    const r = await fetch('api/summary/' + state.jobId);
    const s = await r.json();
    $('summary').classList.remove('hide');
    $('viewTabs').classList.remove('hide');
    $('treeSource').classList.remove('hide');
    $('treeTarget').classList.remove('hide');
    $('formSource').classList.add('hide');
    $('formTarget').classList.add('hide');
    $('progSource').classList.add('hide');
    $('progTarget').classList.add('hide');
    syncState.loaded = false;
    $('cSame').textContent = fmt(s.counts.same);
    $('cDiff').textContent = fmt(s.counts.different);
    $('cSrc').textContent = fmt(s.counts.onlySource);
    $('cTgt').textContent = fmt(s.counts.onlyTarget);
    $('cFail').textContent = fmt(s.counts.failed);
    $('cTotal').textContent = fmt(s.counts.total);
    $('stateSource').textContent = 'read in ' + (s.readMs / 1000).toFixed(1) + ' s';
    $('stateTarget').textContent = 'compared in ' + (s.compareMs / 1000).toFixed(2) + ' s';
    $('tabDiffCount').textContent = fmt(s.counts.different + s.counts.onlySource + s.counts.onlyTarget + s.counts.failed);
    $('lowMeta').textContent = fmt(s.counts.total) + ' objects \u00b7 ' + (s.compareMs / 1000).toFixed(2) + ' s';
    $('dockTarget').textContent = sides.tgt.db ? 'target ' + sides.tgt.server + ' / ' + sides.tgt.db : '';
    $('statusLast').textContent = 'Comparison finished in ' + (s.compareMs / 1000).toFixed(2) + ' s \u00b7 ' +
      fmt(s.counts.different) + ' different, ' + fmt(s.counts.onlySource) + ' missing in target, ' +
      fmt(s.counts.onlyTarget) + ' extra in target';
    renderTrees(s.kinds);
    renderFilter(s.kinds);
    if (!syncState.loaded) loadSync();
    updateCompareState();
    if (!state.kind) { const first = s.kinds.find((k) => k.count > 0); if (first) state.kind = first.kind; }
    if (!pageQuery.get('demo')) loadObjects();
  }

  function renderLiveRail(kinds) {
    const order = ['Table', 'View', 'Procedure', 'Function', 'Trigger', 'Sequence', 'Synonym', 'Permission'];
    kinds.sort((a, b) => order.indexOf(a.kind) - order.indexOf(b.kind));
    $('railRows').innerHTML = kinds.filter((k) => k.read > 0).map((k) =>
      '<div class="rail-row"><div class="rr-top"><span class="rr-name">' + k.kind + 's</span><span class="rr-n">' + fmt(k.read) + ' read</span></div>' +
      '<div class="mini"><i style="width:100%;background:var(--accent);opacity:.35"></i></div></div>').join('');
  }

  // the two object trees: one per side, type rows with their counts, the open type expanded
  let lastKinds = [];
  let treeChildren = { src: {}, tgt: {} };
  const kindOrder = ['Table', 'View', 'Procedure', 'Function', 'Trigger', 'Sequence', 'Synonym', 'Permission'];

  function renderTrees(kinds) {
    if (kinds) lastKinds = kinds;
    const sorted = [...lastKinds].sort((a, b) => kindOrder.indexOf(a.kind) - kindOrder.indexOf(b.kind));
    const draw = (side) => {
      const rows = sorted.filter((k) => k.count > 0).map((k) => {
        const open = state.kind === k.kind;
        return '<div class="trow ' + (open ? 'on' : '') + '" data-kind="' + esc(k.kind) + '">' +
          '<span class="caret">' + (open ? '\u25be' : '\u25b8') + '</span>' + esc(k.kind) + 's' +
          '<span class="n">' + fmt(k.count) + '</span></div>' + (open ? (treeChildren[side][k.kind] || '') : '');
      }).join('');
      return rows || '<div class="more">Nothing read yet.</div>';
    };
    $('treeSource').innerHTML = draw('src');
    $('treeTarget').innerHTML = draw('tgt');
    [...document.querySelectorAll('#treeSource .trow, #treeTarget .trow')].forEach((el) => el.addEventListener('click', () => {
      state.kind = el.dataset.kind; state.selected = null;
      $('filterKind').value = state.kind;
      loadObjects();
    }));
    [...document.querySelectorAll('#treeSource .orow, #treeTarget .orow')].forEach((el) =>
      el.addEventListener('click', () => select(el.dataset.key, el)));
  }

  function renderFilter(kinds) {
    const sorted = [...kinds].sort((a, b) => kindOrder.indexOf(a.kind) - kindOrder.indexOf(b.kind));
    $('filterKind').innerHTML = '<option value="">all types</option>' +
      sorted.filter((k) => k.count > 0).map((k) => '<option value="' + esc(k.kind) + '">' + esc(k.kind) + ' (' + fmt(k.count) + ')</option>').join('');
    $('filterKind').value = state.kind || '';
  }

  let listToken = 0;
  async function loadObjects() {
    const token = ++listToken;
    const params = new URLSearchParams({ kind: state.kind || '', status: state.status, q: state.q });
    const r = await fetch('api/objects/' + state.jobId + '?' + params);
    const j = await r.json();
    if (token !== listToken) return;
    $('listKind').textContent = (state.kind || 'All') + (state.status === 'all' ? '' : ' · ' + label(state.status));
    $('listCount').textContent = fmt(j.count) + ' shown';
    renderChips();
    if (!j.items.length) {
      $('rows').innerHTML = '<div class="empty"><b>Nothing here</b><span>No object of this type matches the filter.</span></div>';
      return;
    }
    $('rows').innerHTML = j.items.map((o) =>
      '<div class="row ' + (state.selected === o.key ? 'on' : '') + '" data-key="' + esc(o.key) + '">' +
      '<span class="nm" title="' + esc(o.summary || '') + '"><span class="sch">' + esc(o.schema) + '.</span>' + esc(o.name) + '</span>' +
      '<span class="typ">' + esc(o.kind) + '</span>' +
      '<span class="chip ' + chipClass(o.status) + '">' + label(o.status) + '</span>' +
      '<span class="num plus">' + (o.plus ? '+' + fmt(o.plus) : '') + '</span>' +
      '<span class="num minus">' + (o.minus ? '\u2212' + fmt(o.minus) : '') + '</span></div>').join('');

    // the open type's children, per side: what only the source has never shows under the target
    const children = (side) => {
      const rows = j.items
        .filter((o) => side === 'src' ? o.status !== 'onlytarget' : o.status !== 'onlysource')
        .slice(0, 40)
        .map((o) => '<div class="orow ' + (state.selected === o.key ? 'on' : '') + '" data-key="' + esc(o.key) + '">' +
          '<span class="sch">' + esc(o.schema) + '.</span>' + esc(o.name) +
          '<span class="pm">' + (side === 'src' && o.plus ? '+' + o.plus : side === 'tgt' && o.minus ? '\u2212' + o.minus : '') + '</span></div>').join('');
      return rows + (j.items.length > 40 ? '<div class="more">' + fmt(j.items.length - 40) + ' more ' + esc(state.kind || '') + 's</div>' : '');
    };
    treeChildren = { src: { [state.kind]: children('src') }, tgt: { [state.kind]: children('tgt') } };
    renderTrees();
    [...$('rows').querySelectorAll('.row')].forEach((el) => el.addEventListener('click', () => select(el.dataset.key, el)));
  }

  function renderChips() {
    const opts = [['all', 'All'], ['different', 'Different'], ['onlysource', 'Only source'], ['onlytarget', 'Only target'], ['failed', 'Failed']];
    $('chips').innerHTML = opts.map(([v, l]) => '<span class="chip-f ' + (state.status === v ? 'on' : '') + '" data-status="' + v + '">' + l + '</span>').join('');
    [...$('chips').querySelectorAll('.chip-f')].forEach((el) => el.addEventListener('click', () => { state.status = el.dataset.status; loadObjects(); }));
  }

  $('search').addEventListener('input', (e) => {
    clearTimeout(window.__q);
    window.__q = setTimeout(() => { state.q = e.target.value.trim(); if (state.jobId) loadObjects(); }, 220);
  });

  async function select(key, el) {
    state.selected = key;
    [...$('rows').querySelectorAll('.row')].forEach((r) => r.classList.toggle('on', r === el));
    const r = await fetch('api/object/' + state.jobId + '?key=' + encodeURIComponent(key) + (state.showAll ? '&all=true' : ''));
    const d = await r.json();
    renderDetail(d);
  }

  function renderDetail(d) {
    const tabs = '<div class="tabs"><button class="tab-btn on" data-tab="diff">Difference</button><button class="tab-btn" data-tab="script">Script</button></div>';
    let body;
    if (d.code) {
      const changed = d.lines.filter((l) => l.status !== 'same' && !l.gap).length;
      body = '<div class="det-b codewrap"><div class="codebar"><span>' + changed + ' changed lines</span>' +
        '<span class="toggle" id="showAll" style="cursor:pointer">' + (state.showAll ? 'Show changes only' : 'Show all lines') + '</span></div>' +
        '<div class="code">' + codeSide('SOURCE', d.lines, 'source') + codeSide('TARGET', d.lines, 'target') + '</div></div>';
    } else {
      body = '<div class="det-b">' + (d.groups || []).map((g) =>
        '<div class="grp">' + esc(g.group.toUpperCase()) + '</div><table class="props"><tr><th>Item</th><th>Source</th><th>Target</th><th></th></tr>' +
        g.rows.map((row) => '<tr class="' + (row.status === 'same' ? '' : 'changed') + '">' +
          '<td class="n">' + esc(row.name.split(':').pop()) + '</td>' +
          '<td class="v">' + (row.source ? esc(stripOrder(row.source)) : '<span class="miss">not in source</span>') + '</td>' +
          '<td class="v">' + (row.target ? esc(stripOrder(row.target)) : '<span class="miss">not in target</span>') + '</td>' +
          '<td class="s"><span class="chip ' + facetClass(row.status) + '">' + facetLabel(row.status) + '</span></td></tr>').join('') +
        '</table>').join('') + '</div>';
    }
    $('detail').innerHTML = '<div class="det-h"><span class="obj">' + esc(d.name) + '</span>' +
      '<span class="chip ' + chipClass(d.status) + '">' + label(d.status) + '</span>' +
      '<span class="meta">' + esc(d.kind) + (d.summary ? ' · ' + esc(d.summary) : '') + '</span>' + tabs + '</div>' + body;
    $('detail').querySelector('[data-tab="script"]').addEventListener('click', openScript);
    const sa = $('showAll');
    if (sa) sa.addEventListener('click', async () => { state.showAll = !state.showAll; await select(state.selected, $('rows').querySelector('.row.on')); });
  }

  function codeSide(labelText, lines, side) {
    const rows = lines.map((l) => {
      if (l.gap) return '<div class="hunk">… ' + l.gapCount + ' unchanged lines</div>';
      const no = side === 'source' ? l.sourceLine : l.targetLine;
      const text = side === 'source' ? l.source : l.target;
      const cls = l.status === 'same' ? '' : l.status === 'changed' ? (side === 'source' ? 'rem' : 'add') : (l.status === 'added' ? 'add' : 'rem');
      return '<div class="ln ' + cls + '"><span class="no">' + (no ?? '') + '</span><span class="tx">' + (text || '') + '</span></div>';
    }).join('');
    return '<div class="side"><div class="side-h">' + labelText + '</div><pre>' + rows + '</pre></div>';
  }

  async function openScript() {
    $('drawer').classList.remove('hide');
    const r = await fetch('api/script/' + state.jobId);
    const s = await r.json();
    state.script = s;
    const firstWithStatements = s.groups.find((g) => g.statements.length);
    state.scriptGroup = firstWithStatements ? firstWithStatements.group : s.groups[0].group;
    $('scriptCount').textContent = fmt(s.count);
    $('scriptDestructive').textContent = fmt(s.destructiveExcluded);
    $('scriptArrow').textContent = ($('srcLabel').textContent || '') + ' → ' + ($('tgtLabel').textContent || '');
    $('scriptFootNote').innerHTML = s.destructiveExcluded
      ? '<span class="warn">' + s.destructiveExcluded + ' destructive statements are excluded:</span> ' +
        s.destructiveExcludedByKind.map((k) => k.count + ' ' + k.kind).join(', ') + '. Nothing in this list deletes data.'
      : 'No destructive statements were held back.';
    renderScript();
  }

  function renderScript() {
    const s = state.script;
    $('scriptTabs').innerHTML = s.groups.map((g) => '<div class="dr-tab ' + (state.scriptGroup === g.group ? 'on' : '') + '" data-group="' + g.group + '">' + g.group + ' <span class="c">' + g.statements.length + '</span></div>').join('');
    [...$('scriptTabs').querySelectorAll('.dr-tab')].forEach((el) => el.addEventListener('click', () => { state.scriptGroup = el.dataset.group; renderScript(); }));
    const g = s.groups.find((x) => x.group === state.scriptGroup);
    $('scriptList').innerHTML = g && g.statements.length
      ? g.statements.map((st, i) => '<div class="st" data-i="' + i + '" style="cursor:pointer">' + esc(st.text.split('\n')[0]) + '</div>').join('')
      : '<div class="st go">Nothing in this group.</div>';
    [...$('scriptList').querySelectorAll('.st')].forEach((el) => el.addEventListener('click', () => {
      const st = g.statements[+el.dataset.i];
      if (st) $('scriptPreviewBody').textContent = st.text;
    }));
    if (g && g.statements.length) $('scriptPreviewBody').textContent = g.statements[0].text;
  }

  $('closeDrawer').addEventListener('click', () => $('drawer').classList.add('hide'));
  $('copyScript').addEventListener('click', async () => {
    if (!state.script) return;
    await navigator.clipboard.writeText(state.script.all);
    $('copyScript').textContent = 'Copied';
    setTimeout(() => ($('copyScript').textContent = 'Copy'), 1200);
  });
  $('downloadScript').addEventListener('click', () => {
    if (!state.script) return;
    const blob = new Blob([state.script.all], { type: 'text/plain;charset=utf-8' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = 'sync-script.sql';
    a.click();
    URL.revokeObjectURL(a.href);
  });

  // sync stage ------------------------------------------------------------------------------
  const syncState = { items: [], selected: new Set(), loaded: false };

  function showView(v) {
    [...$('viewTabs').querySelectorAll('[data-view]')].forEach((b) => b.classList.toggle('on', b.dataset.view === v));
    $('paneObjects').classList.toggle('hide', v !== 'objects');
    $('paneLog').classList.toggle('hide', v !== 'log');
    $('paneDetail').classList.toggle('hide', v !== 'detail');
    document.querySelector('.lowbody').classList.toggle('dock-wide', v === 'sync');
    $('syncView').classList.remove('hide');
    if ((v === 'sync' || v === 'log') && !syncState.loaded) loadSync();
  }
  $('viewTabs').addEventListener('click', (e) => {
    const b = e.target.closest('[data-view]');
    if (b) showView(b.dataset.view);
  });

  async function loadSync() {
    if (!state.jobId) return;
    const r = await fetch('api/sync/' + state.jobId);
    if (!r.ok) return;
    const j = await r.json();
    syncState.items = j.statements || [];
    // destructive statements start unchecked: he has to tick them himself
    syncState.selected = new Set(syncState.items.filter((s) => !s.destructive).map((s) => s.index));
    syncState.loaded = true;
    renderSyncList();
  }

  function renderSyncList() {
    const items = syncState.items;
    const caption = '<div class="list-cap">Statements in this run</div>';
    $('syncList').innerHTML = caption + (items.length ? items.map((s) =>
      '<label class="srow ' + (syncState.selected.has(s.index) ? 'on ' : '') + (s.destructive ? 'dest' : '') + '">' +
      '<input type="checkbox" data-i="' + s.index + '"' + (syncState.selected.has(s.index) ? ' checked' : '') + '>' +
      '<span class="lbl"><span class="nm">' + esc(s.objectName) + '</span><span class="kd">' + esc(s.kind) + ' &middot; ' + esc(s.group) + '</span></span>' +
      '<span class="flag ' + (s.destructive ? '' : 'add') + '">' + (s.destructive ? 'destructive' : 'additive') + '</span></label>').join('')
      : '<div class="empty" style="border:0;background:transparent"><b>Nothing to sync</b><span>The two databases already match.</span></div>');
    [...$('syncList').querySelectorAll('input')].forEach((el) => el.addEventListener('change', () => {
      const i = +el.dataset.i;
      if (el.checked) syncState.selected.add(i); else syncState.selected.delete(i);
      renderSyncList();
    }));
    renderSyncScript();
  }

  function renderSyncScript() {
    const chosen = syncState.items.filter((s) => syncState.selected.has(s.index));
    const dest = chosen.filter((s) => s.destructive).length;
    $('syncCounts').innerHTML = '<b>' + chosen.length + '</b>/<b>' + syncState.items.length +
      '</b> selected &middot; ' + dest + ' destructive';
    $('syncExecute').disabled = chosen.length === 0;
    $('syncScript').textContent = chosen.length
      ? '-- Schema Compare sync script\n-- target only\n\n' + chosen.map((s) =>
          '-- ' + s.kind + ': ' + s.objectName + (s.destructive ? '  [destructive]' : '') + '\n' +
          s.text.replace(/^\s*GO\s*;?\s*$/gim, '').trim() + '\nGO').join('\n\n')
      : '-- nothing selected';
  }

  $('syncCopy').addEventListener('click', async () => {
    try { await navigator.clipboard.writeText($('syncScript').textContent); $('syncCopy').textContent = 'Copied'; setTimeout(() => $('syncCopy').textContent = 'Copy', 1200); } catch { }
  });
  $('syncDownload').addEventListener('click', () => {
    const blob = new Blob([$('syncScript').textContent], { type: 'text/plain;charset=utf-8' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = 'sync-script.sql';
    a.click();
    URL.revokeObjectURL(a.href);
  });

  $('syncExecute').addEventListener('click', async () => {
    const indices = [...syncState.selected].sort((a, b) => a - b);
    if (!indices.length) return;
    $('syncExecute').disabled = true;
    $('syncResult').classList.remove('hide');
    $('syncResult').innerHTML = '<div class="rh">Running ' + indices.length + ' statements in one transaction&hellip;</div>';
    try {
      const r = await fetch('api/sync/' + state.jobId + '/execute', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ indices, target: readSide('tgt'), simulateFailure: new URLSearchParams(location.search).get('faildemo') === '1' })
      });
      const j = await r.json();
      renderSyncResult(j);
      if (j.ok) {
        // a successful run is followed by a fresh compare, so the counts above are never stale
        let how = 'the same databases were compared again';
        if (!j.simulated && sides.src.db && sides.tgt.db) { $('compareBtn').click(); how = 'a new compare of the two databases started'; }
        else if (state.jobId) { await loadSummary(); how = 'the sample snapshot was read again'; }
        const note = document.createElement('div');
        note.className = 'paths';
        note.innerHTML = '<span class="good">Comparison refreshed</span> &mdash; ' + how + ' after the run.';
        $('syncResult').appendChild(note);
      }
    } catch (e) {
      $('syncResult').innerHTML = '<div class="rh"><span class="bad">The run could not start</span></div><div class="paths">' + esc(String(e)) + '</div>';
    } finally {
      $('syncExecute').disabled = syncState.selected.size === 0;
    }
  });

  function renderSyncResult(j) {
    const el = $('syncResult');
    el.classList.remove('hide');
    if (!j.statements) {
      el.innerHTML = '<div class="rh"><span class="bad">Not executed</span></div><div class="paths">' + esc(j.error || 'The server gave no reason.') + '</div>';
      return;
    }
    const ok = !!j.ok;
    const head = ok
      ? '<div class="rh"><span class="good">Committed</span><span style="color:var(--muted);font-weight:400">' + (j.statements.length) + ' statements in ' + (j.elapsedMs || 0) + ' ms' + (j.simulated ? ' · sample run, nothing was executed' : '') + '</span></div>'
      : '<div class="rh"><span class="bad">Rolled back</span><span style="color:var(--muted);font-weight:400">statement ' + ((j.failedIndex ?? 0) + 1) + ' failed after ' + (j.elapsedMs || 0) + ' ms</span></div>';
    const err = (!ok && j.error)
      ? '<div class="paths" style="color:var(--bad)">' + esc(j.error) + (j.lineNumber ? ' (line ' + j.lineNumber + ')' : '') + '</div>'
      : '';
    const rows = (j.statements || []).map((s) =>
      '<div class="rrow"><span class="' + (s.skipped ? 'sk' : s.ok ? 'ok' : 'ko') + '">' + (s.skipped ? '&ndash;' : s.ok ? '&#10003;' : '&#10005;') + '</span>' +
      '<span>' + esc(s.kind) + ' ' + esc(s.objectName) + '</span><span class="ms">' + (s.elapsedMs || 0) + ' ms</span></div>').join('');
    const rowsWrap = '<div class="rrows">' + rows + '</div>';
    const paths = '<div class="paths">rollback script: ' + esc(j.rollbackFile || 'not written') +
      (j.logFile ? '<br>execution log: ' + esc(j.logFile) : '') + '</div>';
    el.innerHTML = head + err + rowsWrap + paths;
    $('logBody').innerHTML = '<div class="log-head">' + (j.ok ? 'Committed' : 'Rolled back') +
      ' \u00b7 ' + (j.statements.length) + ' statements \u00b7 ' + (j.elapsedMs || 0) + ' ms' +
      (j.simulated ? ' \u00b7 sample run' : '') + '</div>' +
      (j.cause ? '<div class="paths">' + esc(j.cause) + (j.hint ? ' \u2014 ' + esc(j.hint) : '') + '</div>' : '') +
      rowsWrap + paths +
      (j.ok ? '<div class="paths"><span class="good">Comparison refreshed</span></div>' : '');
  }

  async function startDemo(kind) {
    $('sampleTag').classList.remove('hide');
    const r = await fetch('api/demo' + (kind === 'midread' ? '?freeze=true' : ''), { method: 'POST' });
    if (!r.ok) return;
    const j = await r.json();
    state.jobId = j.jobId;
    ['src', 'tgt'].forEach((k) => { $('form' + cap(k)).classList.add('hide'); $('prog' + cap(k)).classList.remove('hide'); });
    $('dotSource').classList.add('busy'); $('dotTarget').classList.add('busy');
    if (kind === 'midread') {
      await new Promise((res) => setTimeout(res, 700));
      paintProgress(await (await fetch('api/progress/' + state.jobId)).json());
      return;
    }
    paintProgress(await (await fetch('api/progress/' + state.jobId)).json());
    await loadSummary();
    // demo picks so the persistent database switcher has something to show (SAMPLE DATA)
    sides.src.server = 'SRV-ERP01\\MAIN'; sides.src.db = 'erp_prod';
    sides.tgt.server = 'SRV-ERP01\\MAIN'; sides.tgt.db = 'erp_staging';
    refreshPicked('src'); refreshPicked('tgt');
    state.kind = 'Procedure'; await loadObjects();
    const row = [...$('rows').querySelectorAll('.row')].find((el) => el.textContent.includes('SP_ISSUE_SAVE'));
    if (row) await select(row.dataset.key, row);
    if (kind === 'script') await openScript();
  }

  // ---- saved connections rail --------------------------------------------------------------
  let savedConnections = [];

  async function loadSavedConnections() {
    try {
      const r = await fetch('api/connections');
      if (!r.ok) return;
      const j = await r.json();
      savedConnections = j.connections || [];
      if (j.protection) {
        $('railProtect').textContent = 'Passwords encrypted with ' + j.protection + '.';
        $('credNote').textContent = 'The password is remembered on this machine, encrypted with ASP.NET Core Data Protection (' +
          j.protection + '). It is never stored in plain text, never logged, and never sent back to this page.';
      }
      renderSavedConnections();
    } catch { /* the rail is a convenience: the cards still work without it */ }
  }

  function renderSavedConnections() {
    const q = ($('railSearch').value || '').toLowerCase();
    const rows = savedConnections.filter((c) =>
      !q || (c.server + ' ' + c.database + ' ' + c.user).toLowerCase().includes(q));
    $('railRows').innerHTML = rows.length ? rows.map((c) => {
      const when = c.lastUsed ? new Date(c.lastUsed).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }) : '';
      const auth = c.auth === 'windows' ? 'Windows auth' : 'SQL auth';
      const here = (sides.src.server === c.server && sides.src.db === c.database) ||
                   (sides.tgt.server === c.server && sides.tgt.db === c.database);
      return '<button type="button" class="srow2 ' + (here ? 'on' : '') + '" data-server="' + esc(c.server) + '" data-user="' + esc(c.user) +
        '" data-auth="' + esc(c.auth) + '" data-db="' + esc(c.database) + '">' +
        '<span class="n"><i></i>' + esc(c.database || c.server) + '</span>' +
        '<span class="m">' + esc(c.server) + ' &middot; ' + esc(c.user || auth) + ' &middot; ' + auth +
        '<span class="when">' + esc(when) + '</span></span></button>';
    }).join('') : '<div class="rail-empty">Nothing saved yet. Connect a database and it is kept here.</div>';

    [...$('railRows').querySelectorAll('.srow2')].forEach((el) => el.addEventListener('click', (e) =>
      useSaved(el, (e.ctrlKey || e.metaKey) ? 'tgt' : 'src')));
  }

  async function useSaved(el, k) {
    const s = sides[k];
    s.server = el.dataset.server; s.user = el.dataset.user; s.auth = el.dataset.auth || 'sql';
    s.storedPass = true;
    $(k + 'Server').value = s.server;
    $(k + 'User').value = s.user;
    setAuth(k, s.auth);
    const pass = $(k + 'Pass');
    pass.value = ''; pass.placeholder = 'saved password in use'; pass.dataset.stored = '1';
    $('stored' + cap(k)).classList.remove('hide');
    $('form' + cap(k)).classList.remove('hide');
    refreshPicked(k);
    await loadDatabases(k);
    if (el.dataset.db) { s.db = el.dataset.db; refreshPicked(k); renderDbList(k, ''); }
    renderSavedConnections();
  }

  $('railSearch').addEventListener('input', renderSavedConnections);
  $('railAdd').addEventListener('click', () => {
    $('formSource').classList.remove('hide');
    $('srcServer').focus();
  });

  // ---- swap, filter, status ----------------------------------------------------------------
  function swapSides() {
    const a = sides.src, b = sides.tgt;
    for (const key of ['server', 'auth', 'user', 'pass', 'db']) { const t = a[key]; a[key] = b[key]; b[key] = t; }
    const stored = a.storedPass; a.storedPass = b.storedPass; b.storedPass = stored;
    const dbs = a.dbs; a.dbs = b.dbs; b.dbs = dbs;
    for (const k of ['src', 'tgt']) {
      $(k + 'Server').value = sides[k].server;
      $(k + 'User').value = sides[k].user;
      setAuth(k, sides[k].auth);
      const p = $(k + 'Pass');
      p.value = ''; p.placeholder = sides[k].storedPass ? 'saved password in use' : '';
      $('stored' + cap(k)).classList.toggle('hide', !sides[k].storedPass);
      refreshPicked(k);
      if (sides[k].dbs.length) { $('dbField' + cap(k)).classList.remove('hide'); renderDbList(k, ''); }
    }
    paintStatus();
    renderSavedConnections();
  }
  $('swapBtn').addEventListener('click', swapSides);
  $('swapBtn2').addEventListener('click', swapSides);

  $('filterKind').addEventListener('change', (e) => {
    state.kind = e.target.value || null;
    state.selected = null;
    loadObjects();
  });

  function paintStatus() {
    const ok = (s) => s.server && s.db;
    const src = $('statusSource'), tgt = $('statusTarget');
    if (src) src.innerHTML = '<i class="dot ' + (ok(sides.src) ? '' : 'idle') + '"></i>' +
      (ok(sides.src) ? 'Source connected' : 'Source not connected');
    if (tgt) tgt.innerHTML = '<i class="dot ' + (ok(sides.tgt) ? '' : 'idle') + '"></i>' +
      (ok(sides.tgt) ? 'Target connected' : 'Target not connected');
    const sw = $('swState');
    if (sw) sw.innerHTML = '<i class="dot ' + (ok(sides.src) && ok(sides.tgt) ? '' : 'idle') + '"></i>' +
      (ok(sides.src) && ok(sides.tgt) ? 'both connected' : 'not connected');
  }

  // ---- menus ------------------------------------------------------------------------------
  const menuItems = {
    file: [['Saved connections', 'rail'], ['New comparison', 'reset']],
    edit: [['Swap source and target', 'swap'], ['Clear the search', 'clearfilter']],
    view: [['Differences', 'view:objects'], ['Sync script', 'view:sync'], ['Execution log', 'view:log'],
           ['Object details', 'view:detail'], ['-'], ['Light', 'theme:light'], ['Dark', 'theme:dark']],
    compare: [['Compare schemas', 'compare'], ['Test both connections', 'testboth']],
    sync: [['Copy the script', 'copy'], ['Download the script', 'download'], ['Execute on target', 'execute']],
    tools: [['Saved connections', 'rail'], ['Forget every saved password', 'forget']],
    window: [['Hide saved connections', 'railhide'], ['Show saved connections', 'railshow']],
    help: [['About Schema Compare', 'about']]
  };

  function closeMenus() {
    $('dropdown').classList.add('hide');
    $('pairsMenu').classList.add('hide');
    [...$('menus').children].forEach((b) => b.classList.remove('on'));
  }

  $('menus').addEventListener('click', (e) => {
    const b = e.target.closest('[data-menu]');
    if (!b) return;
    const open = !$('dropdown').classList.contains('hide') && b.classList.contains('on');
    closeMenus();
    if (open) return;
    b.classList.add('on');
    $('dropdown').innerHTML = (menuItems[b.dataset.menu] || []).map(([label, action]) =>
      label === '-' ? '<div class="sep"></div>' :
        '<button type="button" class="mi" data-action="' + action + '">' + esc(label) + '</button>').join('');
    const r = b.getBoundingClientRect();
    $('dropdown').style.left = Math.max(6, r.left) + 'px';
    $('dropdown').classList.remove('hide');
  });

  $('dropdown').addEventListener('click', async (e) => {
    const mi = e.target.closest('[data-action]');
    if (!mi) return;
    const action = mi.dataset.action;
    closeMenus();
    if (action.startsWith('view:')) return showView(action.slice(5));
    if (action.startsWith('theme:')) return setTheme(action.slice(6));
    switch (action) {
      case 'rail': $('railSearch').focus(); break;
      case 'railhide': document.querySelector('.savedrail').classList.add('hide'); break;
      case 'railshow': document.querySelector('.savedrail').classList.remove('hide'); break;
      case 'swap': swapSides(); break;
      case 'clearfilter': $('search').value = ''; state.q = ''; loadObjects(); break;
      case 'compare': $('compareBtn').click(); break;
      case 'testboth': $('testBoth').click(); break;
      case 'copy': $('syncCopy').click(); break;
      case 'download': $('syncDownload').click(); break;
      case 'execute': if (!$('syncExecute').disabled) $('syncExecute').click(); break;
      case 'reset': $('resetBtn').click(); break;
      case 'forget':
        await fetch('api/connection/forget', { method: 'POST' });
        for (const k of ['src', 'tgt']) {
          sides[k].storedPass = false;
          $('stored' + cap(k)).classList.add('hide');
          const p = $(k + 'Pass'); p.placeholder = ''; delete p.dataset.stored;
        }
        await loadSavedConnections();
        break;
      case 'about':
        $('dropdown').innerHTML = '<div class="mi">Schema Compare &middot; reads schema only</div>' +
          '<div class="mi">Tables, views, procedures, functions, triggers, sequences, synonyms, permissions.</div>' +
          '<div class="mi">Catalog reads only: never table data. Sync writes to the target only, in one transaction.</div>';
        $('dropdown').classList.remove('hide');
        break;
    }
  });

  // recent pairs: kept in this browser, no server state
  function loadPairs() {
    let pairs = [];
    try { pairs = JSON.parse(localStorage.getItem('pairs') || '[]'); } catch { pairs = []; }
    $('pairsCount').textContent = '(' + pairs.length + ')';
    $('pairsMenu').innerHTML = pairs.length ? pairs.map((p, i) =>
      '<button type="button" class="mi" data-pair="' + i + '">' + esc(p.src) + ' &rarr; ' + esc(p.tgt) +
      '<span class="k">' + esc(p.when || '') + '</span></button>').join('')
      : '<div class="mi">No pairs yet. Every comparison is remembered here.</div>';
    [...$('pairsMenu').querySelectorAll('[data-pair]')].forEach((el) => el.addEventListener('click', async () => {
      const p = pairs[+el.dataset.pair];
      $('pairsMenu').classList.add('hide');
      sides.src.server = p.srcServer; sides.src.db = p.src; sides.tgt.server = p.tgtServer; sides.tgt.db = p.tgt;
      sides.src.storedPass = true; sides.tgt.storedPass = true;
      for (const k of ['src', 'tgt']) {
        $(k + 'Server').value = sides[k].server;
        $('stored' + cap(k)).classList.remove('hide');
        refreshPicked(k);
      }
      $('compareBtn').click();
    }));
  }

  function rememberPair() {
    if (!sides.src.db || !sides.tgt.db) return;
    let pairs = [];
    try { pairs = JSON.parse(localStorage.getItem('pairs') || '[]'); } catch { pairs = []; }
    const entry = {
      src: sides.src.db, tgt: sides.tgt.db, srcServer: sides.src.server, tgtServer: sides.tgt.server,
      when: new Date().toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
    };
    pairs = [entry, ...pairs.filter((p) => !(p.src === entry.src && p.tgt === entry.tgt && p.srcServer === entry.srcServer && p.tgtServer === entry.tgtServer))].slice(0, 8);
    localStorage.setItem('pairs', JSON.stringify(pairs));
    loadPairs();
  }

  $('pairsBtn').addEventListener('click', (e) => {
    e.stopPropagation();
    const open = !$('pairsMenu').classList.contains('hide');
    closeMenus();
    if (open) return;
    loadPairs();
    $('pairsMenu').classList.remove('hide');
  });

  document.addEventListener('click', (e) => {
    if (!e.target.closest('#menus') && !e.target.closest('#dropdown') &&
        !e.target.closest('#pairsBtn') && !e.target.closest('#pairsMenu')) closeMenus();
  });

  // after every comparison the pair is remembered and the rail shows the latest use
  const originalLoadSummary = loadSummary;
  loadSummary = async function () {
    await originalLoadSummary();
    rememberPair();
    loadSavedConnections();
  };

  paintStatus();
  loadPairs();
  loadSavedConnections();

  if (pageQuery.get('demo')) startDemo(pageQuery.get('demo'));

  const fmt = (n) => (n ?? 0).toLocaleString('en-US');
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const stripOrder = (s) => String(s).replace(/^\d{5}\|/, '');
  const label = (s) => ({ all: 'All', same: 'Same', different: 'Different', onlysource: 'Only source', onlytarget: 'Only target', failed: 'Failed' }[s] || s);
  const chipClass = (s) => ({ same: 'same', different: 'diff', onlysource: 'src', onlytarget: 'tgt', failed: 'fail' }[s] || 'same');
  const facetClass = (s) => ({ same: 'same', changed: 'diff', added: 'src', removed: 'tgt' }[s] || 'same');
  const facetLabel = (s) => ({ same: 'Same', changed: 'Changed', added: 'Added', removed: 'Removed' }[s] || s);
})();
