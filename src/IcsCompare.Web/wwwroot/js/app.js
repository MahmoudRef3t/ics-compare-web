(() => {
  const $ = (id) => document.getElementById(id);
  const state = { jobId: null, kind: null, status: 'all', q: '', selected: null, showAll: false, script: null, scriptGroup: null };

  const pageQuery = new URLSearchParams(location.search);
  const savedTheme = pageQuery.get('theme') || localStorage.getItem('theme') || 'light';
  setTheme(savedTheme);
  $('themeToggle').addEventListener('click', (e) => {
    const t = e.target.closest('[data-theme]');
    if (t) setTheme(t.dataset.theme);
  });
  function setTheme(t) {
    document.documentElement.dataset.theme = t;
    localStorage.setItem('theme', t);
    [...$('themeToggle').children].forEach((el) => el.classList.toggle('on', el.dataset.theme === t));
  }

  const readSide = (p) => ({
    server: $(p + 'Server').value.trim(),
    database: $(p + 'Db').value.trim(),
    useWindowsAuth: $(p + 'Auth').value === 'windows',
    userName: $(p + 'User').value.trim(),
    password: $(p + 'Pass').value,
    trustServerCertificate: true,
    encrypt: true
  });

  const cap = (s) => (s === 'src' ? 'Source' : 'Target');

  async function test(side) {
    const msg = $('msg' + cap(side));
    msg.className = 'conn-msg';
    msg.textContent = 'connecting...';
    try {
      const r = await fetch('api/test', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(readSide(side)) });
      const j = await r.json();
      if (j.ok) { msg.className = 'conn-msg ok'; msg.textContent = 'connected: ' + (j.database || '') + ' on SQL ' + (j.version || ''); }
      else { msg.className = 'conn-msg bad'; msg.textContent = j.error || 'failed'; }
    } catch (e) { msg.className = 'conn-msg bad'; msg.textContent = String(e); }
  }
  $('testSource').addEventListener('click', () => test('src'));
  $('testTarget').addEventListener('click', () => test('tgt'));

  $('compareBtn').addEventListener('click', async () => {
    $('compareBtn').disabled = true;
    $('rows').innerHTML = '<div class="empty"><b>Reading both databases</b><span>The counts come from the catalogs first, then the code in batches.</span></div>';
    try {
      const r = await fetch('api/compare', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source: readSide('src'), target: readSide('tgt'), batchSize: 100, maxParallel: 4, ignoreFormatting: true })
      });
      const j = await r.json();
      if (!j.ok) { $('rows').innerHTML = '<div class="empty"><b>Could not start</b><span>' + (j.error || '') + '</span></div>'; $('compareBtn').disabled = false; return; }
      state.jobId = j.jobId;
      ['src', 'tgt'].forEach((s) => { $('form' + cap(s)).classList.add('hide'); $('prog' + cap(s)).classList.remove('hide'); $('actions' + cap(s)).classList.add('hide'); });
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
    if (p.phase === 'error') { showError(p.error || 'The comparison failed.'); return; }
    setTimeout(poll, 350);
  }

  function paintProgress(p) {
    [['source', 'src'], ['target', 'tgt']].forEach(([side, el]) => {
      const s = p[side];
      $('state' + cap(el)).textContent = p.phase;
      $('dot' + cap(el)).className = 'dot ' + (p.phase === 'done' ? '' : 'busy');
      $(el + 'Label').textContent = s.label || '';
      const pct = s.total ? Math.round((s.read / s.total) * 100) : 0;
      const verb = p.phase === 'done' ? 'Read' : 'Reading';
      $(el + 'ProgLine').innerHTML = verb + ' <b>' + fmt(s.read) + '</b> / ' + fmt(s.total) + (s.failed ? ' &middot; <span class="failnote">' + s.failed + ' failed</span>' : '');
      if (p.phase !== 'done' && s.kinds && s.kinds.length) renderLiveRail(s.kinds);
      $(el + 'Pct').textContent = pct + '%';
      $(el + 'Bar').style.width = pct + '%';
    });
  }

  function showError(msg) {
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
    $('cSame').textContent = fmt(s.counts.same);
    $('cDiff').textContent = fmt(s.counts.different);
    $('cSrc').textContent = fmt(s.counts.onlySource);
    $('cTgt').textContent = fmt(s.counts.onlyTarget);
    $('cFail').textContent = fmt(s.counts.failed);
    $('cTotal').textContent = fmt(s.counts.total);
    $('stateSource').textContent = 'read in ' + (s.readMs / 1000).toFixed(1) + ' s';
    $('stateTarget').textContent = 'compared in ' + (s.compareMs / 1000).toFixed(2) + ' s';
    renderRail(s.kinds);
    if (!state.kind) {
      const first = s.kinds.find((k) => k.count > 0);
      if (first) state.kind = first.kind;
    }
    if (!pageQuery.get('demo')) loadObjects();
  }

  function renderLiveRail(kinds) {
    const order = ['Table', 'View', 'Procedure', 'Function', 'Trigger', 'Sequence', 'Synonym', 'Permission'];
    kinds.sort((a, b) => order.indexOf(a.kind) - order.indexOf(b.kind));
    $('railRows').innerHTML = kinds.filter((k) => k.read > 0).map((k) =>
      '<div class="rail-row"><div class="rr-top"><span class="rr-name">' + k.kind + 's</span><span class="rr-n">' + fmt(k.read) + ' read</span></div>' +
      '<div class="mini"><i style="width:100%;background:var(--accent);opacity:.35"></i></div></div>').join('');
  }

  function renderRail(kinds) {
    const rows = kinds.filter((k) => k.count > 0).map((k) => {
      const total = k.same + k.different + k.onlySource + k.onlyTarget + k.failed || 1;
      const seg = (n, c) => (n ? '<i style="width:' + (n / total * 100) + '%;background:var(--' + c + ')"></i>' : '');
      return '<div class="rail-row ' + (state.kind === k.kind ? 'on' : '') + '" data-kind="' + k.kind + '">' +
        '<div class="rr-top"><span class="rr-name">' + k.kind + 's</span><span class="rr-n">' + fmt(k.count) + '</span></div>' +
        '<div class="mini">' + seg(k.same, 'same') + seg(k.different, 'diff') + seg(k.onlySource, 'src') + seg(k.onlyTarget, 'tgt') + seg(k.failed, 'fail') + '</div></div>';
    }).join('');
    $('railRows').innerHTML = rows || '<div style="padding:0 16px;font-size:12px;color:var(--muted)">No objects.</div>';
    [...$('railRows').querySelectorAll('.rail-row')].forEach((el) => el.addEventListener('click', () => {
      state.kind = el.dataset.kind; state.selected = null;
      [...$('railRows').querySelectorAll('.rail-row')].forEach((r) => r.classList.toggle('on', r === el));
      loadObjects();
    }));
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
      '<span class="nm"><span class="sch">' + esc(o.schema) + '.</span>' + esc(o.name) + '</span>' +
      '<span class="chip ' + chipClass(o.status) + '">' + label(o.status) + '</span>' +
      '<span class="sum">' + esc(o.summary || '') + '</span></div>').join('');
    [...$('rows').querySelectorAll('.row')].forEach((el) => el.addEventListener('click', () => select(el.dataset.key, el)));
  }

  function renderChips() {
    const opts = [['all', 'All'], ['different', 'Different'], ['onlysource', 'Only source'], ['onlytarget', 'Only target'], ['failed', 'Failed']];
    $('chips').innerHTML = opts.map(([v, l]) => '<span class="chip-f ' + (state.status === v ? 'on' : '') + '" data-status="' + v + '">' + l + '</span>').join('');
    [...$('chips').querySelectorAll('.chip-f')].forEach((el) => el.addEventListener('click', () => {
      state.status = el.dataset.status; loadObjects();
    }));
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

  async function startDemo(kind) {
    $('sampleTag').classList.remove('hide');
    const r = await fetch('api/demo' + (kind === 'midread' ? '?freeze=true' : ''), { method: 'POST' });
    if (!r.ok) return;
    const j = await r.json();
    state.jobId = j.jobId;
    ['src', 'tgt'].forEach((s) => { $('form' + cap(s)).classList.add('hide'); $('prog' + cap(s)).classList.remove('hide'); $('actions' + cap(s)).classList.add('hide'); });
    $('dotSource').classList.add('busy'); $('dotTarget').classList.add('busy');
    if (kind === 'midread') {
      await new Promise((res) => setTimeout(res, 700));
      const p = await (await fetch('api/progress/' + state.jobId)).json();
      paintProgress(p);
      return;
    }
    const p = await (await fetch('api/progress/' + state.jobId)).json();
    paintProgress(p);
    await loadSummary();
    state.kind = 'Procedure'; await loadObjects();
    const row = [...$('rows').querySelectorAll('.row')].find((el) => el.textContent.includes('SP_ISSUE_SAVE'));
    if (row) await select(row.dataset.key, row);
    if (kind === 'script') await openScript();
  }
  if (pageQuery.get('demo')) startDemo(pageQuery.get('demo'));

  const fmt = (n) => (n ?? 0).toLocaleString('en-US');
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const stripOrder = (s) => String(s).replace(/^\d{5}\|/, '');
  const label = (s) => ({ all: 'All', same: 'Same', different: 'Different', onlysource: 'Only source', onlytarget: 'Only target', failed: 'Failed' }[s] || s);
  const chipClass = (s) => ({ same: 'same', different: 'diff', onlysource: 'src', onlytarget: 'tgt', failed: 'fail' }[s] || 'same');
  const facetClass = (s) => ({ same: 'same', changed: 'diff', added: 'src', removed: 'tgt' }[s] || 'same');
  const facetLabel = (s) => ({ same: 'Same', changed: 'Changed', added: 'Added', removed: 'Removed' }[s] || s);
})();
