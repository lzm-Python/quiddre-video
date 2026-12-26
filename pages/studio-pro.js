/* Quiddre Video 1.9.0 —— 页面分工 / 预览缓存 / 效果栈 / 命令面板 / 代理 / 设置文本
   这一层不改 kernel，只挂在原有界面上做事，所以老功能一条都不动。 */

const $p = s => document.querySelector(s);
const $$p = s => [...document.querySelectorAll(s)];

/* ───────── 工作区记忆 ───────── */
const WS = {
  get(k, d) { try { const v = localStorage.getItem('qv-ws-' + k); return v == null ? d : JSON.parse(v); } catch (e) { return d; } },
  set(k, v) { try { localStorage.setItem('qv-ws-' + k, JSON.stringify(v)); } catch (e) { } }
};

/* ───────── 预览缓存 ───────── */
S.cache = { state: 'stale', progress: 0, url: null, fingerprint: null, length: 0 };
S.autoCache = WS.get('autoCache', true);

function paintCache(c) {
  if (c) S.cache = c;
  const btn = $p('#btnPreview');
  if (!btn) return;
  const st = S.cache.state || 'stale';
  const txt = st === 'ready' ? '缓存就绪'
    : st === 'building' ? '缓存 ' + Math.round(S.cache.progress || 0) + '%'
      : st === 'error' ? '缓存失败'
        : '缓存 未建';
  btn.textContent = txt;
  btn.classList.toggle('ok', st === 'ready');
  btn.classList.toggle('warn', st === 'building');
  btn.title = st === 'ready'
    ? '预览已预渲染，播放走缓存不会卡；改动后会自动重建'
    : '点这里把整条时间线预渲成低清晰度缓存，播放就不卡了';
}

let cacheTimer = null, cachePolling = false, lastFp = null, sameCount = 0;

async function refreshCache() {
  try { paintCache(await api('/api/cache/state')); } catch (e) { }
}

async function buildCache(silent) {
  if (cachePolling) return;
  cachePolling = true;
  try {
    const r = await api('/api/cache/build', { height: 480 });
    paintCache(r);
    if (!silent) toast('开始预渲染预览缓存…', 2400);
    clearInterval(cacheTimer);
    cacheTimer = setInterval(async () => {
      let c;
      try { c = await api('/api/cache/state'); } catch (e) { return; }
      paintCache(c);
      if (c.state !== 'building') {
        clearInterval(cacheTimer);
        cachePolling = false;
        if (c.state === 'ready') {
          if (!silent) toast('缓存就绪，播放不会卡了', 2600);
          if (S.playing) switchSource(true);
        } else if (c.state === 'error') {
          toast('缓存失败：' + (c.error || '未知原因'), 4000);
        }
      }
    }, 800);
  } catch (e) {
    cachePolling = false;
    toast('缓存失败：' + e.message, 4000);
  }
}

/* 播放源切到缓存。fp 变化时重新加载，currentTime 对齐播放头 */
async function switchSource(keepPlaying) {
  const v = $p('#vid');
  const c = S.cache;
  if (!c || c.state !== 'ready' || !c.url) return false;

  if (v.dataset.fp !== c.fingerprint || !v.src) {
    v.src = c.url + '&v=' + encodeURIComponent(c.fingerprint);
    v.load();
    await new Promise(res => { v.onloadedmetadata = res; setTimeout(res, 4000); });
    v.dataset.fp = c.fingerprint;
  }
  $p('#still').style.display = 'none';
  v.style.display = 'block';
  S.previewReady = true;
  if (Math.abs(v.currentTime - S.t) > 0.15) {
    try { v.currentTime = Math.max(0, Math.min(S.t, (v.duration || S.t))); } catch (e) { }
  }
  if (keepPlaying) {
    try { await v.play(); S.playing = true; $p('#btnPlay').textContent = '❚❚'; } catch (e) { }
  }
  return true;
}

/* 接管播放：有缓存走缓存，没有就先渲一遍，不再实时合成 */
async function togglePlayCache() {
  const v = $p('#vid');
  if (S.playing) {
    v.pause(); S.playing = false; $p('#btnPlay').textContent = '▶';
    return;
  }
  const c = S.cache;
  if (!c || c.state !== 'ready') {
    if (c && c.state === 'building') toast('缓存正在生成，到 ' + Math.round(c.progress || 0) + '% 了', 2600);
    else { toast('先渲一遍预览缓存，之后播放就不卡了', 3200); buildCache(false); }
    return;
  }
  await switchSource(false);
  try {
    await v.play();
    S.playing = true;
    $p('#btnPlay').textContent = '❚❚';
  } catch (e) {
    toast('浏览器拦了自动播放，再点一次播放键');
  }
}

/* 每 3 秒看一次指纹：连续两次没变化、且不是播放中，就自动重建缓存 */
setInterval(async () => {
  if (!S.tl) return;
  if (cachePolling) return;
  let c;
  try { c = await api('/api/cache/state'); } catch (e) { return; }
  S.cache = c;
  paintCache(c);
  paintDeliver();
  if (c.state === 'building') { buildCache(true); return; }
  if (c.state === 'ready') { lastFp = c.fingerprint; sameCount = 0; return; }
  if (c.fingerprint === lastFp) sameCount++; else { lastFp = c.fingerprint; sameCount = 1; }
  if (S.autoCache && !S.playing && c.state === 'stale' && sameCount >= 2) {
    sameCount = 0;
    buildCache(true);
  }
}, 3000);

/* ───────── 页面分工 ───────── */
const PAGE_NAME = { edit: '剪辑', color: '调色', fx: '特效', deliver: '交付' };

function setPage(p, quiet) {
  if (!PAGE_NAME[p]) p = 'edit';
  document.body.dataset.page = p;
  $$p('#pageTabs button').forEach(b => b.classList.toggle('on', b.dataset.page === p));
  WS.set('page', p);

  if (p === 'deliver') {
    renderDeliver();
    return;
  }
  const want = p === 'color' ? 'color' : p === 'fx' ? 'fx' : 'base';
  const b = $p(`.tabs button[data-pane="${want}"]`);
  if (b) b.click();
  if (!quiet) { /* 切页不打断什么，保持安静 */ }
}

$$p('#pageTabs button').forEach(b => b.onclick = () => setPage(b.dataset.page));

/* ───────── 交付面板 ───────── */
function deliverStats() {
  if (!S.tl) return '—';
  const clips = S.tl.tracks.reduce((n, t) => n + t.clips.length, 0);
  const len = S.tl.tracks.reduce((m, t) => Math.max(m, ...t.clips.map(c => c.start + c.duration), 0), 0);
  return `${S.tl.width}×${S.tl.height} · ${S.tl.fps}fps · ${len.toFixed(1)}s · ${clips} 片段 · ${S.mats.length} 素材`;
}

function renderDeliver() {
  const box = $p('#pane-deliver');
  if (!box) return;
  const c = S.cache || {};
  const st = c.state || 'stale';
  const pct = Math.round(c.progress || 0);
  box.innerHTML = `
    <div class="sect">工程</div>
    <div class="qstat" id="dStat">${esc(deliverStats())}</div>

    <div class="sect">预览缓存</div>
    <div class="qstat" id="dCacheStat" style="margin-bottom:8px">
      状态：${st === 'ready' ? '就绪' : st === 'building' ? '生成中 ' + pct + '%' : st === 'error' ? '失败' : '未建'}
      ${st === 'ready' ? '（播放走缓存，不会再卡）' : ''}
    </div>
    <div class="bar" id="dBar" style="display:${st === 'building' ? 'block' : 'none'}"><i style="width:${pct}%"></i></div>
    <div class="btnrow">
      <button class="btn gold" id="dCache">重建缓存</button>
      <button class="btn ghost" id="dCacheAuto">自动重建：${S.autoCache ? '开' : '关'}</button>
    </div>
    <div class="btnrow"><button class="btn ghost" id="dCacheClear">清掉缓存文件</button></div>

    <div class="sect">出片</div>
    <div class="btnrow"><button class="btn gold" id="dExport">导出成片</button></div>
    <div class="btnrow">
      <button class="btn ghost" id="dMulti">多画幅</button>
      <button class="btn ghost" id="dBatch">批量出片</button>
    </div>

    <div class="sect">工程与设置</div>
    <div class="btnrow">
      <button class="btn ghost" id="dJson">工程文本</button>
      <button class="btn ghost" id="dSet">设置 JSON</button>
    </div>
    <div class="btnrow"><button class="btn ghost" id="dSave">保存工程</button></div>

    <div class="sect">代理媒体</div>
    <div style="color:var(--dim2);font-size:11px;line-height:1.6">
      大文件（4K、长录屏）先在素材上右键生成 480p 代理，预览走代理、导出走原片。
    </div>
  `;

  $p('#dCache').onclick = () => buildCache(false);
  $p('#dCacheAuto').onclick = () => {
    S.autoCache = !S.autoCache;
    WS.set('autoCache', S.autoCache);
    renderDeliver();
    toast('自动重建缓存已' + (S.autoCache ? '打开' : '关闭'));
  };
  $p('#dCacheClear').onclick = async () => {
    try { paintCache(await api('/api/cache/clear', {})); toast('缓存已清'); renderDeliver(); } catch (e) { toast(e.message); }
  };
  $p('#dExport').onclick = () => $p('#btnExport').click();
  $p('#dMulti').onclick = () => { $p('#btnExport').click(); setTimeout(() => { const b = $$p('#mFooter .btn')[1]; if (b) b.click(); }, 60); };
  $p('#dBatch').onclick = () => { try { batchDialog(); } catch (e) { toast('批量出片要先打开导出面板'); } };
  $p('#dJson').onclick = () => $p('#btnJson').click();
  $p('#dSet').onclick = openSettings;
  $p('#dSave').onclick = async () => { try { await api('/api/save', {}); toast('已保存'); } catch (e) { toast(e.message); } };
}

/* 交付页只刷状态文字，不重建按钮，免得点一半被换掉 */
function paintDeliver() {
  if (document.body.dataset.page !== 'deliver') return;
  const el = $p('#dStat');
  if (el) el.textContent = deliverStats();
  const cs = $p('#dCacheStat');
  if (!cs) return;
  const c = S.cache || {};
  const st = c.state || 'stale';
  const pct = Math.round(c.progress || 0);
  cs.textContent = '状态：' + (st === 'ready' ? '就绪（播放走缓存，不会再卡）'
    : st === 'building' ? '生成中 ' + pct + '%'
      : st === 'error' ? '失败' : '未建');
  const bar = $p('#dBar');
  if (bar) {
    bar.style.display = st === 'building' ? 'block' : 'none';
    const i = bar.firstElementChild;
    if (i) i.style.width = pct + '%';
  }
}

/* ───────── 效果栈 ───────── */
let EFFECTS = [
  { key: 'blur', name: '模糊', desc: '整体柔化，回忆、梦境开场用' },
  { key: 'glow', name: '辉光', desc: '高光外扩，人像和夜景提气' },
  { key: 'sharpen', name: '锐化', desc: '拉细节，救被压糊的素材' },
  { key: 'noise', name: '噪点', desc: '加胶片颗粒，掩盖低码率色块' },
  { key: 'oldfilm', name: '老电影', desc: '褪色加颗粒，一秒回到八十年代' },
  { key: 'vignette', name: '暗角', desc: '四周压暗，视线收到中间' },
  { key: 'dream', name: '梦幻', desc: '轻糊加提亮加饱和，短视频常用' },
  { key: 'tint', name: '暖调', desc: '整体偏暖，食物和夕阳片好看' }
];
api('/api/effects').then(r => { if (r && r.effects && r.effects.length) EFFECTS = r.effects; }).catch(() => { });

function mountStack() {
  const pane = $p('#pane-fx');
  if (!pane || $p('#fxWrap')) return;
  const c = typeof sel === 'function' ? sel() : null;
  if (!c) return;
  c.effects = c.effects || [];

  const wrap = document.createElement('div');
  wrap.id = 'fxWrap';
  wrap.innerHTML = `
    <div class="sect">效果栈<span class="hint">可叠加多层，从上到下依次生效</span></div>
    <div id="fxList"></div>
    <div class="chiprow" id="fxAdd"></div>
    <div class="hr"></div>
  `;
  pane.insertBefore(wrap, pane.firstChild);

  $p('#fxAdd').innerHTML = EFFECTS.map(e =>
    `<div class="chip fx-add" data-k="${e.key}" title="${esc(e.desc || '')}">＋ ${esc(e.name)}</div>`).join('');

  renderStackList(c);

  $p('#fxAdd').querySelectorAll('.fx-add').forEach(ch => ch.onclick = () => {
    c.effects.push({ type: ch.dataset.k, amount: 0.35 });
    renderStackList(c);
    commit();
    toast('加了「' + (EFFECTS.find(x => x.key === ch.dataset.k) || {}).name + '」，拖滑杆调强弱');
  });
}

function renderStackList(c) {
  const box = $p('#fxList');
  if (!box) return;
  if (!c.effects || !c.effects.length) {
    box.innerHTML = '<div style="color:var(--dim2);font-size:11px;margin:2px 0 8px">还没有叠加效果。下面点一个加进来。</div>';
    return;
  }
  box.innerHTML = c.effects.map((e, i) => {
    const meta = EFFECTS.find(x => x.key === e.type) || { name: e.type, desc: '' };
    return `<div class="fxrow" data-i="${i}">
      <div class="fxname">${esc(meta.name)}<span class="fxctl"><b data-mv="-1">↑</b><b data-mv="1">↓</b><b data-rm="1">×</b></span></div>
      <input type="range" min="0" max="1" step="0.01" value="${e.amount}" data-a="${i}">
      <span class="val">${(e.amount || 0).toFixed(2)}</span>
    </div>`;
  }).join('');

  box.querySelectorAll('input[data-a]').forEach(inp => {
    inp.oninput = () => {
      const i = +inp.dataset.a;
      c.effects[i].amount = Math.round(parseFloat(inp.value) * 100) / 100;
      inp.parentElement.querySelector('.val').textContent = c.effects[i].amount.toFixed(2);
    };
    inp.onchange = () => commit();
  });
  box.querySelectorAll('[data-rm]').forEach(b => b.onclick = () => {
    c.effects.splice(+b.closest('.fxrow').dataset.i, 1);
    renderStackList(c); commit();
  });
  box.querySelectorAll('[data-mv]').forEach(b => b.onclick = () => {
    const i = +b.closest('.fxrow').dataset.i, d = +b.dataset.mv, j = i + d;
    if (j < 0 || j >= c.effects.length) return;
    const t = c.effects[i]; c.effects[i] = c.effects[j]; c.effects[j] = t;
    renderStackList(c); commit();
  });
}

/* 属性面板每次重绘都会清掉注入的节点，用观察者补回去 */
(function watchPanes() {
  const fx = $p('#pFx');
  if (fx) new MutationObserver(() => {
    if (!$p('#fxWrap')) setTimeout(mountStack, 0);
  }).observe(fx, { childList: true });

  const base = $p('#pBase');
  if (base) new MutationObserver(() => { if (!$p('#linkBox')) setTimeout(mountLinkBox, 0); }).observe(base, { childList: true });

  const tracks = $p('#tracks');
  if (tracks) new MutationObserver(() => decorateLinks()).observe(tracks, { childList: true });
})();

/* ───────── 片段连接 ───────── */
function mountLinkBox() {
  const base = $p('#pBase');
  const c = typeof sel === 'function' ? sel() : null;
  if (!base || !c || $p('#linkBox')) return;
  const parent = c.parentId ? (typeof findClip === 'function' ? findClip(c.parentId) : null) : null;
  const box = document.createElement('div');
  box.id = 'linkBox';
  box.innerHTML = `
    <div class="hr"></div>
    <div class="sect">连接</div>
    <div style="color:var(--dim2);font-size:11px;margin-bottom:6px">
      ${parent ? '挂在「' + esc(parent.name || '片段') + '」下面，父片段移动它跟着走，父片段删除它一起没。' : '挂到同一轨道的前一个片段下面，之后挪主片它自动跟着。'}
    </div>
    <div class="btnrow">
      <button class="btn ghost" id="lnkSet">${parent ? '换挂一个' : '挂到上一片段'}</button>
      <button class="btn ghost" id="lnkOff" ${parent ? '' : 'disabled'}>解除</button>
    </div>
  `;
  base.appendChild(box);

  $p('#lnkSet').onclick = async () => {
    const tr = S.tl.tracks.find(t => t.clips.some(x => x.id === c.id));
    if (!tr) return;
    const prev = tr.clips
      .filter(x => x.id !== c.id && x.start + x.duration <= c.start + 0.05)
      .sort((a, b) => (a.start + a.duration) - (b.start + b.duration))
      .pop();
    if (!prev) return toast('这条轨道前面没有片段可挂');
    try {
      const r = await api('/api/clip/link', { id: c.id, parentId: prev.id });
      S.tl = r.timeline; renderTL(); renderProps(); saveSoon();
      toast('已挂到「' + (prev.name || '片段') + '」下面');
    } catch (e) { toast(e.message); }
  };
  $p('#lnkOff').onclick = async () => {
    try {
      const r = await api('/api/clip/unlink', { id: c.id });
      S.tl = r.timeline; renderTL(); renderProps(); saveSoon();
      toast('已解除连接');
    } catch (e) { toast(e.message); }
  };
}

function decorateLinks() {
  $$p('#tracks .clip').forEach(el => {
    let c = null;
    try { c = findClip(el.dataset.id); } catch (e) { }
    el.classList.toggle('linked', !!(c && c.parentId));
  });
}

/* ───────── 命令面板 ───────── */
const CMDS = [
  { t: '剪辑页', g: '页面', k: '剪辑 编辑 timeline', fn: () => setPage('edit') },
  { t: '调色页', g: '页面', k: '调色 color grade', fn: () => setPage('color') },
  { t: '特效页', g: '页面', k: '特效 effect', fn: () => setPage('fx') },
  { t: '交付页', g: '页面', k: '交付 deliver export', fn: () => setPage('deliver') },
  { t: '重建预览缓存', g: '预览', k: '缓存 cache 卡顿 预览 render', fn: () => buildCache(false) },
  { t: '清掉缓存文件', g: '预览', k: '缓存 cache 清理', fn: async () => { paintCache(await api('/api/cache/clear', {})); toast('缓存已清'); } },
  { t: '导出成片', g: '出片', k: '导出 export mp4', fn: () => $p('#btnExport').click() },
  { t: '批量出片', g: '出片', k: '批量 batch 表格', fn: () => { $p('#btnExport').click(); setTimeout(() => { const b = $$p('#mFooter .btn')[1]; if (b) b.click(); }, 60); } },
  { t: '清理口播去停顿', g: '工具', k: 'ai 停顿 口播 cleanup', fn: () => $p('#aiCleanup') && $p('#aiCleanup').click() },
  { t: '定格当前画面', g: '工具', k: '定格 freeze 截图', fn: () => $p('#btnFreeze').click() },
  { t: '加一段文字', g: '工具', k: '文字 text 字幕', fn: () => $p('#btnAddText').click() },
  { t: '分割片段', g: '工具', k: '分割 split 剪切', fn: () => $p('#btnSplit').click() },
  { t: '删除片段', g: '工具', k: '删除 delete', fn: () => $p('#btnDel').click() },
  { t: '保存工程', g: '工程', k: '保存 save', fn: () => $p('#btnSave').click() },
  { t: '存成单文件（.qvd，双击可打开）', g: '工程', k: 'qvd 打包 单文件 工程格式', fn: () => packQvd() },
  { t: '工程文本（直接改 JSON）', g: '工程', k: 'json 工程 文本', fn: () => $p('#btnJson').click() },
  { t: '设置（JSON）', g: '工程', k: '设置 settings json 参数', fn: () => openSettings() },
  { t: '切换深色/浅色', g: '界面', k: '主题 theme 深浅', fn: () => { const t = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark'; window.qvTheme && window.qvTheme(t, true); } },
  { t: '打开工程', g: '工程', k: '打开 open', fn: () => $p('#btnOpen').click() },
  { t: '新建工程', g: '工程', k: '新建 new', fn: () => $p('#btnNew').click() },
  { t: '把选中片段打包成复合片段', g: '复合', k: '复合 嵌套 子时间线 sequence 打包 nest', fn: seqPackSel },
  { t: '进入选中复合片段编辑', g: '复合', k: '复合 进入 子时间线 编辑 nest enter', fn: () => seqEnterClip(sel()) },
  { t: '拆开选中复合片段', g: '复合', k: '复合 拆开 解散 unpack', fn: seqUnpack },
  { t: '返回上一级时间线', g: '复合', k: '复合 返回 上级 面包屑 back', fn: seqBack },
  { t: '当前片段加「模糊」', g: '效果', k: '效果 模糊 blur', fn: () => addEffectToSel('blur') },
  { t: '当前片段加「老电影」', g: '效果', k: '效果 老电影 oldfilm', fn: () => addEffectToSel('oldfilm') },
  { t: '给选中素材生成代理', g: '素材', k: '代理 proxy 卡', fn: () => buildProxyForSel() }
];

function addEffectToSel(key) {
  const c = typeof sel === 'function' ? sel() : null;
  if (!c) return toast('先选中一个片段');
  c.effects = c.effects || [];
  c.effects.push({ type: key, amount: 0.35 });
  setPage('fx'); renderProps(); commit();
  toast('已加到效果栈');
}

async function buildProxyForSel() {
  const c = typeof sel === 'function' ? sel() : null;
  const m = c && S.mats.find(x => x.id === c.materialId);
  if (!m) return toast('先选中带画面的片段');
  try {
    await api('/api/proxy/build', { materialId: m.id });
    toast('代理在后台生成，好了以后预览自动用它', 3200);
  } catch (e) { toast(e.message); }
}

let cmdSel = 0, cmdRows = [];

function openCmd() {
  if ($p('#cmdMask')) return;
  const d = document.createElement('div');
  d.id = 'cmdMask';
  d.innerHTML = `<div id="cmdBox">
    <input id="cmdInput" placeholder="输入功能名，回车执行（Esc 关掉）" autocomplete="off">
    <div id="cmdList"></div>
    <div id="cmdFoot"><span>↑↓ 选择</span><span>Enter 执行</span><span>Esc 关闭</span></div>
  </div>`;
  document.body.appendChild(d);
  d.onclick = e => { if (e.target.id === 'cmdMask') closeCmd(); };
  const inp = $p('#cmdInput');
  inp.oninput = () => paintCmd(inp.value);
  inp.onkeydown = e => {
    if (e.key === 'Escape') { closeCmd(); return; }
    if (e.key === 'ArrowDown') { e.preventDefault(); cmdSel = Math.min(cmdRows.length - 1, cmdSel + 1); paintCmd(inp.value, true); }
    if (e.key === 'ArrowUp') { e.preventDefault(); cmdSel = Math.max(0, cmdSel - 1); paintCmd(inp.value, true); }
    if (e.key === 'Enter') {
      const row = cmdRows[cmdSel];
      if (row) { closeCmd(); setTimeout(() => { try { row.fn(); } catch (err) { toast(err.message); } }, 30); }
    }
  };
  paintCmd('');
  setTimeout(() => inp.focus(), 30);
}

function paintCmd(q, keep) {
  const s = (q || '').trim().toLowerCase();
  cmdRows = CMDS.filter(c => !s || (c.t + ' ' + c.k + ' ' + c.g).toLowerCase().includes(s));
  if (!keep) cmdSel = 0;
  if (cmdSel >= cmdRows.length) cmdSel = Math.max(0, cmdRows.length - 1);
  $p('#cmdList').innerHTML = cmdRows.length
    ? cmdRows.map((c, i) => `<div class="cmdrow ${i === cmdSel ? 'on' : ''}" data-i="${i}">
        <span class="g">${esc(c.g)}</span><span class="t">${esc(c.t)}</span></div>`).join('')
    : '<div class="cmdempty">没有匹配的功能</div>';
  $$p('#cmdList .cmdrow').forEach(el => {
    el.onclick = () => { const c = cmdRows[+el.dataset.i]; closeCmd(); setTimeout(() => c.fn(), 30); };
    el.onmouseenter = () => { cmdSel = +el.dataset.i; $$p('#cmdList .cmdrow').forEach(x => x.classList.toggle('on', x === el)); };
  });
}

function closeCmd() { const d = $p('#cmdMask'); if (d) d.remove(); }

/* ───────── 设置（JSON） ───────── */
async function openSettings() {
  try {
    const r = await api('/api/settings/json');
    openModal('设置', `
      <div style="color:var(--dim);font-size:12px;margin-bottom:8px;line-height:1.6">
        设置就是一个能直接改的 JSON 文件，改完点保存，内核会先校验再落盘。<br>
        <span style="color:var(--dim2);word-break:break-all">${esc(r.path)}</span>
      </div>
      <textarea id="setJson" rows="18" style="width:100%;font-family:ui-monospace,Menlo,monospace;font-size:12px"></textarea>
      <div style="color:var(--dim2);font-size:11px;margin-top:6px">
        常用项：proxyOnImport（导入即生成代理）、autoCache（自动重建缓存）、cacheHeight（缓存高度）、cacheDays（缓存保留天数）
      </div>
    `, [
      { t: '关闭', cls: 'btn ghost' },
      {
        t: '保存', cls: 'btn gold', fn: async () => {
          const el = $p('#setJson');
          if (!el) return;
          const rs = await api('/api/settings/json', { json: el.value });
          toast('设置已保存并生效');
          refreshCache();
        }
      }
    ]);
    $p('#setJson').value = r.json;
  } catch (e) { toast(e.message, 4000); }
}

/* ───────── 素材右键：代理 ───────── */
function miniMenu(x, y, items) {
  const old = $p('#miniMenu'); if (old) old.remove();
  const d = document.createElement('div');
  d.id = 'miniMenu';
  d.style.left = Math.min(x, window.innerWidth - 220) + 'px';
  d.style.top = Math.min(y, window.innerHeight - 40 - items.length * 32) + 'px';
  d.innerHTML = items.map((it, i) => `<div class="mi" data-i="${i}">${esc(it.t)}</div>`).join('');
  document.body.appendChild(d);
  d.querySelectorAll('.mi').forEach(el => el.onclick = async () => {
    const it = items[+el.dataset.i];
    d.remove();
    if (it.fn) { try { await it.fn(); } catch (e) { toast(e.message); } }
  });
  setTimeout(() => {
    const close = ev => { if (!d.contains(ev.target)) { d.remove(); document.removeEventListener('mousedown', close); } };
    document.addEventListener('mousedown', close);
  }, 10);
}

(function bindMatMenu() {
  const list = $p('#matList');
  if (!list) return;
  list.addEventListener('contextmenu', e => {
    const card = e.target.closest('.mat');
    if (!card) return;
    e.preventDefault();
    const id = card.dataset.id;
    const m = S.mats.find(x => x.id === id);
    const items = [
      {
        t: (m && m.proxyPath) ? '重新生成代理 480p' : '生成代理 480p',
        fn: async () => { await api('/api/proxy/build', { materialId: id }); toast('代理后台生成中，完成后预览自动走代理', 3200); }
      },
      {
        t: '查看代理状态',
        fn: async () => {
          const s = await api('/api/proxy/state?id=' + encodeURIComponent(id));
          toast(s.ready ? '代理已就绪 ' + (s.height || 480) + 'p' : (s.building ? '正在生成…' : '还没有代理'), 3200);
        }
      },
      { t: '加到时间线', fn: () => { card.dispatchEvent(new MouseEvent('dblclick', { bubbles: true })); } }
    ];
    miniMenu(e.clientX, e.clientY, items);
  });
})();

/* ───────── 启动 ───────── */
/* 2.0.0：存成 .qvd 单文件 —— 工程 + 素材打进一个文件，双击就能重新打开 */
async function packQvd() {
  try {
    toast('正在打包，素材多的话要等一下…', 4000);
    const r = await api('/pack', { embed: true });
    toast('已存成单文件：' + r.path + '（' + r.mb + ' MB，双击即可打开）', 6000);
  } catch (e) {
    toast('打包失败：' + e.message, 4000);
  }
}

(function bootPro() {
  const qp = new URLSearchParams(location.search || '');
  const savedPage = qp.get('page') || WS.get('page', 'edit');
  setPage(savedPage, true);
  const z = WS.get('pps', 0);
  if (z && $p('#zoom')) { S.pps = z; $p('#zoom').value = z; setTimeout(() => { try { renderTL(); } catch (e) { } }, 200); }
  $p('#zoom').addEventListener('input', () => WS.set('pps', S.pps));

  // 顶栏按钮
  const bp = $p('#btnPreview'); if (bp) bp.onclick = () => buildCache(false);
  const bc = $p('#btnCmd'); if (bc) bc.onclick = openCmd;
  const bs = $p('#btnSet'); if (bs) bs.onclick = openSettings;
  const bpk = $p('#btnPack'); if (bpk) bpk.onclick = packQvd;

  // 播放键与空格都走缓存逻辑
  const play = $p('#btnPlay'); if (play) play.onclick = togglePlayCache;
  try { window.togglePlay = togglePlayCache; } catch (e) { }

  setTimeout(refreshCache, 500);
  setTimeout(() => { try { decorateLinks(); } catch (e) { } }, 800);
  if (qp.get('cmd') === '1') setTimeout(openCmd, 700);
})();

/* 全局快捷键：Ctrl+K / Ctrl+P 命令面板 */
document.addEventListener('keydown', e => {
  if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K' || e.key === 'p' || e.key === 'P')) {
    e.preventDefault();
    openCmd();
  }
  if (e.key === 'Escape' && $p('#cmdMask')) closeCmd();
}, true);

/* 主题换色时按钮样式要跟着变，交给 CSS 变量即可，这里不用管 */

/* ───────── 别的进程把工程交过来了 ─────────
   用户又双击一个 .qvd 时，那份进程会把工程交给在跑的这份服务，
   这里盯着工程身份（根目录 + 工程名），一变就整页重载，界面跟上。 */
let _seenProj = null;
setInterval(async () => {
  let st;
  try { st = await api('/api/state'); } catch (e) { return; }
  const key = (st.root || '') + '|' + (st.project?.name || '');
  if (_seenProj === null) { _seenProj = key; return; }
  if (key === _seenProj) return;
  _seenProj = key;
  toast('已切到工程：' + (st.project?.name || '未命名'));
  setTimeout(() => location.reload(), 500);
}, 2500);

/* ═══════════════════════════════════════════════════════════
   2.1.0：关键帧 / 节拍卡点 / 文稿剪辑
   这一层全是加法，不改 studio.js 里任何一条老逻辑。
   ═══════════════════════════════════════════════════════════ */

const KEY_CH = [
  { k: 'x', label: '位置 X', base: 'x', min: -1920, max: 1920, step: 1, fmt: v => String(Math.round(v)) },
  { k: 'y', label: '位置 Y', base: 'y', min: -1920, max: 1920, step: 1, fmt: v => String(Math.round(v)) },
  { k: 'scale', label: '缩放', base: 'scale', min: 0.1, max: 3, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'rotation', label: '旋转', base: 'rotation', min: -180, max: 180, step: 1, fmt: v => String(Math.round(v)) },
  { k: 'maskx', label: '蒙版 中心 X', base: 'mask.x', min: 0, max: 1, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'masky', label: '蒙版 中心 Y', base: 'mask.y', min: 0, max: 1, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'maskw', label: '蒙版 宽', base: 'mask.w', min: 0.02, max: 1.5, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'maskh', label: '蒙版 高', base: 'mask.h', min: 0.02, max: 1.5, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'maskfeather', label: '蒙版 羽化', base: 'mask.feather', min: 0, max: 0.5, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'keysimilarity', label: '抠像 容差', base: 'keyColor.similarity', min: 0.05, max: 0.9, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'keyblend', label: '抠像 过渡', base: 'keyColor.blend', min: 0, max: 0.5, step: 0.01, fmt: v => v.toFixed(2) },
  { k: 'volume', label: '音量', base: 'volume', min: 0, max: 2, step: 0.01, fmt: v => v.toFixed(2) }
];

/* base 支持 a.b 这种路径，蒙版那几个参数是挂在 clip.mask 下面的 */
function baseVal(o, p) {
  if (p == null) return null;
  return p.split('.').reduce((a, k) => (a == null ? null : a[k]), o);
}

function easeN(e, p) {
  p = Math.max(0, Math.min(1, p));
  if (e === 'in') return p * p;
  if (e === 'out') return 1 - (1 - p) * (1 - p);
  if (e === 'inout') return p * p * (3 - 2 * p);
  return p;
}

/* 三次贝塞尔：解 x(t)=p 再取 y(t)，跟后端 KeyAnim.Bezier 同一套二分 */
function bezN(x1, y1, x2, y2, p) {
  if (p <= 0) return 0;
  if (p >= 1) return 1;
  let lo = 0, hi = 1, t = p;
  for (let i = 0; i < 26; i++) {
    t = (lo + hi) / 2;
    const m = 1 - t;
    const x = 3 * m * m * t * x1 + 3 * m * t * t * x2 + t * t * t;
    if (x < p) lo = t; else hi = t;
  }
  const m = 1 - t;
  return 3 * m * m * t * y1 + 3 * m * t * t * y2 + t * t * t;
}

function isBez(k) {
  return k && k.x1 != null && k.y1 != null && k.x2 != null && k.y2 != null;
}

/* 一段的缓动：有控制点走贝塞尔，没有就走预设 */
function segEase(k, p) {
  p = Math.max(0, Math.min(1, p));
  if (isBez(k)) return bezN(+k.x1, +k.y1, +k.x2, +k.y2, p);
  return easeN(k ? k.ease : null, p);
}

/* 跟后端 KeyAnim.Eval 一模一样的一套，预览才不会跟成片打架 */
function keyVal(keys, t, fallback) {
  if (!keys || !keys.length) return fallback == null ? 0 : fallback;
  const ks = keys.slice().sort((a, b) => a.t - b.t);
  if (ks.length === 1) return ks[0].v;
  if (t <= ks[0].t) return ks[0].v;
  const last = ks[ks.length - 1];
  if (t >= last.t) return last.v;
  for (let i = 0; i < ks.length - 1; i++) {
    const a = ks[i], b = ks[i + 1];
    if (t >= a.t && t <= b.t) {
      const span = b.t - a.t;
      if (span < 1e-6) return b.v;
      return a.v + (b.v - a.v) * segEase(a, (t - a.t) / span);
    }
  }
  return last.v;
}

/* 只换数据不重画时间线，打点的时候界面不会闪 */
async function refreshSoft() {
  const st = await api('/api/state');
  S.tl = st.timeline;
  S.mats = st.materials;
}

async function setKeyVal(c, ch, t, v) {
  const kt = c.keys || (c.keys = {});
  const arr = (kt[ch] || []).map(k => ({ t: k.t, v: k.v, ease: k.ease || 'linear' }));
  // 第一次打点顺手把 0 秒也钉住，否则整段都被这一个值带跑
  if (arr.length === 0) {
    const base = KEY_CH.find(x => x.k === ch);
    const bv = base ? baseVal(c, base.base) : null;
    arr.push({ t: 0, v: bv == null ? v : bv, ease: 'linear' });
  }
  const i = arr.findIndex(k => Math.abs(k.t - t) < 0.03);
  if (i >= 0) arr[i].v = v;
  else arr.push({ t: Math.round(t * 1000) / 1000, v, ease: 'linear' });
  arr.sort((a, b) => a.t - b.t);
  await api('/api/clip/keys', { id: c.id, channel: ch, keys: arr });
  await refreshSoft();
  try { invalidatePreview(); } catch (e) { }
  renderKeys();
}

/* ───────── 曲线编辑器（贝塞尔缓动） ───────── */

const QV_CURVE = { ch: null, seg: 0 };

const CURVE_PRESETS = [
  { n: '线性', e: 'linear' },
  { n: '缓入', p: [0.42, 0, 1, 1] },
  { n: '缓出', p: [0, 0, 0.58, 1] },
  { n: '进出', p: [0.42, 0, 0.58, 1] },
  { n: '回弹', p: [0.34, 1.56, 0.64, 1] },
  { n: '急停', p: [0.2, 0, 0, 1] }
];

const EASE_TO_BEZ = {
  linear: [0, 0, 1, 1],
  in: [0.42, 0, 1, 1],
  out: [0, 0, 0.58, 1],
  inout: [0.42, 0, 0.58, 1]
};

function curvePts(k) {
  if (isBez(k)) return [+k.x1, +k.y1, +k.x2, +k.y2];
  return EASE_TO_BEZ[(k && k.ease) || 'linear'] || [0, 0, 1, 1];
}

/* 把曲线画进 200×120。纵向留出 -0.5~1.5 的余量，回弹过冲才不会顶出画布 */
function curveSvg(g) {
  const W = 200, H = 120, pad = 8, span = H - pad * 2;
  const YMIN = -0.6, YMAX = 2.0;
  const X = v => pad + v * (W - pad * 2);
  const Y = v => H - pad - (v - YMIN) / (YMAX - YMIN) * span;
  let d = '';
  for (let i = 0; i <= 60; i++) {
    const p = i / 60;
    const y = bezN(g[0], g[1], g[2], g[3], p);
    d += (i ? ' L ' : 'M ') + X(p).toFixed(1) + ' ' + Y(y).toFixed(1);
  }
  const f = (a, b) => `M ${X(a[0]).toFixed(1)} ${Y(a[1]).toFixed(1)} L ${X(b[0]).toFixed(1)} ${Y(b[1]).toFixed(1)}`;
  return {
    d,
    frame: f([0, 0], [1, 1]),
    top: f([0, 1], [1, 1]),
    bot: f([0, 0], [1, 0]),
    h1: f([0, 0], [g[0], g[1]]),
    h2: f([1, 1], [g[2], g[3]]),
    p1: [X(g[0]), Y(g[1])],
    p2: [X(g[2]), Y(g[3])]
  };
}

async function applyCurve(c, ch, seg, vals, easeName) {
  const kt = c.keys || (c.keys = {});
  const arr = (kt[ch] || []).map(k => Object.assign({}, k)).sort((a, b) => a.t - b.t);
  if (seg < 0 || seg >= arr.length - 1) return;
  const a = arr[seg];
  if (easeName === 'linear') {
    a.ease = 'linear';
    delete a.x1; delete a.y1; delete a.x2; delete a.y2;
  } else {
    a.ease = 'bezier';
    a.x1 = Math.round(vals[0] * 1000) / 1000;
    a.y1 = Math.round(vals[1] * 1000) / 1000;
    a.x2 = Math.round(vals[2] * 1000) / 1000;
    a.y2 = Math.round(vals[3] * 1000) / 1000;
  }
  await api('/api/clip/keys', { id: c.id, channel: ch, keys: arr });
  await refreshSoft();
  try { invalidatePreview(); } catch (e) { }
  renderKeys();
}

function curveBox(c, ch, keys, spec) {
  const seg = Math.min(Math.max(0, QV_CURVE.seg), Math.max(0, keys.length - 2));
  const a = keys[seg];
  if (!a) return '';
  const g = curvePts(a);
  const sv = curveSvg(g);
  const segOpts = keys.slice(0, Math.max(0, keys.length - 1)).map((k, i) =>
    `<option value="${i}"${i === seg ? ' selected' : ''}>${keys[i].t.toFixed(2)}s → ${keys[i + 1].t.toFixed(2)}s</option>`
  ).join('');
  const row = (id, label, val, min, max) => `
    <div class="kcrow"><span class="kcal">${label}</span>
      <input type="range" class="kcsl" id="${id}" min="${min}" max="${max}" step="0.01" value="${val}">
      <b class="kcval" id="${id}v">${(+val).toFixed(2)}</b></div>`;
  return `<div class="kcurvebox" data-ch="${ch}">
    <div class="kchead"><span class="kcttl">曲线 · ${spec.label}</span>
      <select class="kcseg" id="kcSeg">${segOpts}</select>
      <button class="kbtn" data-close="1">收起</button></div>
    <svg class="kcsvg" viewBox="0 0 200 120" preserveAspectRatio="none">
      <path class="kcguide" d="${sv.top}"/><path class="kcguide" d="${sv.bot}"/>
      <path class="kcframe" d="${sv.frame}"/>
      <path class="kcline" d="${sv.h1}"/><path class="kcline" d="${sv.h2}"/>
      <path class="kcpath" d="${sv.d}"/>
      <circle class="kchandle" cx="${sv.p1[0].toFixed(1)}" cy="${sv.p1[1].toFixed(1)}" r="3.5"/>
      <circle class="kchandle" cx="${sv.p2[0].toFixed(1)}" cy="${sv.p2[1].toFixed(1)}" r="3.5"/>
    </svg>
    ${row('kcX1', 'X1', g[0], 0, 1)}
    ${row('kcY1', 'Y1', g[1], -0.5, 2)}
    ${row('kcX2', 'X2', g[2], 0, 1)}
    ${row('kcY2', 'Y2', g[3], -0.5, 2)}
    <div class="kcpre">${CURVE_PRESETS.map((p, i) => `<button class="kbtn kcp" data-i="${i}">${p.n}</button>`).join('')}</div>
  </div>`;
}

function renderKeys() {
  const box = $p('#pKeys');
  if (!box) return;
  const c = sel();
  if (!c) { box.innerHTML = '<div class="empty-tip">选中时间线上的片段</div>'; return; }
  if (c.kind === 2) { box.innerHTML = '<div class="empty-tip">音频片段只能做音量关键帧，选中它试试「音量」那一条</div>'; }
  const tL = Math.max(0, Math.min(c.duration, (S.t || 0) - c.start));
  const inRange = (S.t >= c.start - 0.02 && S.t <= c.start + c.duration + 0.02);
  const kt = c.keys || {};

  const rows = KEY_CH.map(ch => {
    const keys = (kt[ch.k] || []).slice().sort((a, b) => a.t - b.t);
    const cur = keyVal(keys, tL, baseVal(c, ch.base) == null ? 0 : baseVal(c, ch.base));
    const dots = keys.map(k => {
      const near = Math.abs(k.t - tL) < 0.03;
      const bez = isBez(k) ? ' bez' : '';
      return `<i class="kdot${near ? ' on' : ''}${bez}" data-ch="${ch.k}" data-t="${k.t}" title="${k.t.toFixed(2)}s → ${ch.fmt(k.v)}${isBez(k) ? '（曲线）' : ''}"></i>`;
    }).join('');
    return `<div class="krow">
      <div class="kname">${ch.label}</div>
      <input type="range" class="kr" data-ch="${ch.k}" min="${ch.min}" max="${ch.max}" step="${ch.step}" value="${cur}">
      <span class="kval">${ch.fmt(cur)}</span>
      <div class="kacts"><button class="kbtn" data-ch="${ch.k}" data-act="add">打点</button><button class="kbtn" data-ch="${ch.k}" data-act="clr" ${keys.length ? '' : 'disabled'}>清</button><button class="kbtn kcurve" data-ch="${ch.k}" ${keys.length > 1 ? '' : 'disabled'}>曲线</button></div>
      <div class="kdots">${dots || '<em>无关键帧</em>'}</div>
    </div>${QV_CURVE.ch === ch.k && keys.length > 1 ? curveBox(c, ch.k, keys, ch) : ''}`;
  }).join('');

  box.innerHTML = `
    <div class="sect">关键帧 · ${esc(c.name || CLIP_KIND[c.kind] || '')}</div>
    <div class="khint">播放头在片段内 <b>${tL.toFixed(2)}s</b>${inRange ? '' : '（不在片段范围，先挪播放头）'}。拖滑杆会顺手在当前时刻打一个点。</div>
    ${rows}
    <div class="btnrow"><button class="btn ghost" id="kClearAll">清空这个片段的全部关键帧</button></div>
    <div class="khint">位置 / 缩放 / 旋转作用于画面，音量作用于声音。预览和成片走同一套曲线。</div>`;

  box.querySelectorAll('.kr').forEach(el => {
    const ch = el.dataset.ch;
    el.oninput = () => {
      const sp = el.parentElement.querySelector('.kval');
      const spec = KEY_CH.find(x => x.k === ch);
      if (sp) sp.textContent = spec.fmt(+el.value);
    };
    el.onchange = async () => {
      try { await setKeyVal(c, ch, tL, +el.value); }
      catch (e) { toast('没存上：' + e.message); }
    };
  });
  box.querySelectorAll('.kbtn[data-act]').forEach(el => {
    const ch = el.dataset.ch, act = el.dataset.act;
    el.onclick = async () => {
      try {
        if (act === 'add') {
          const spec = KEY_CH.find(x => x.k === ch);
          const cur = keyVal(kt[ch], tL, c[spec.base] == null ? 0 : c[spec.base]);
          await setKeyVal(c, ch, tL, cur);
          toast('已在 ' + tL.toFixed(2) + 's 打点');
        } else {
          await api('/api/clip/keys', { id: c.id, channel: ch, keys: [] });
          await refreshSoft(); renderKeys(); invalidatePreview();
        }
      } catch (e) { toast(e.message); }
    };
  });
  box.querySelectorAll('.kcurve').forEach(el => {
    el.onclick = () => {
      QV_CURVE.ch = el.dataset.ch === QV_CURVE.ch ? null : el.dataset.ch;
      QV_CURVE.seg = 0;
      renderKeys();
    };
  });
  box.querySelectorAll('.kdot').forEach(el => {
    el.onclick = () => { try { seekTo(c.start + (+el.dataset.t)); } catch (e) { } };
  });

  /* 曲线编辑器的事件 */
  const cb = box.querySelector('.kcurvebox');
  if (cb) {
    const ch = cb.dataset.ch;
    const keys = (kt[ch] || []).slice().sort((a, b) => a.t - b.t);
    const segSel = cb.querySelector('#kcSeg');
    if (segSel) segSel.onchange = () => { QV_CURVE.seg = +segSel.value; renderKeys(); };
    const close = cb.querySelector('[data-close]');
    if (close) close.onclick = () => { QV_CURVE.ch = null; renderKeys(); };

    const vals = () => ['kcX1', 'kcY1', 'kcX2', 'kcY2'].map(id => +cb.querySelector('#' + id).value);
    const redraw = () => {
      const g = vals();
      const sv = curveSvg(g);
      cb.querySelector('.kcpath').setAttribute('d', sv.d);
      const cs = cb.querySelectorAll('.kchandle');
      const lines = cb.querySelectorAll('.kcline');
      if (lines.length === 2) {
        lines[0].setAttribute('d', sv.h1);
        lines[1].setAttribute('d', sv.h2);
      }
      if (cs.length === 2) {
        cs[0].setAttribute('cx', sv.p1[0].toFixed(1)); cs[0].setAttribute('cy', sv.p1[1].toFixed(1));
        cs[1].setAttribute('cx', sv.p2[0].toFixed(1)); cs[1].setAttribute('cy', sv.p2[1].toFixed(1));
      }
    };
    ['kcX1', 'kcY1', 'kcX2', 'kcY2'].forEach(id => {
      const el = cb.querySelector('#' + id);
      if (!el) return;
      el.oninput = () => {
        const v = cb.querySelector('#' + id + 'v');
        if (v) v.textContent = (+el.value).toFixed(2);
        redraw();
      };
      el.onchange = async () => {
        try { await applyCurve(c, ch, QV_CURVE.seg, vals(), 'bezier'); }
        catch (e) { toast(e.message); }
      };
    });
    cb.querySelectorAll('.kcp').forEach(btn => {
      btn.onclick = async () => {
        const p = CURVE_PRESETS[+btn.dataset.i];
        try {
          if (p.e === 'linear') await applyCurve(c, ch, QV_CURVE.seg, [0, 0, 1, 1], 'linear');
          else await applyCurve(c, ch, QV_CURVE.seg, p.p, 'bezier');
          toast('这段改成「' + p.n + '」');
        } catch (e) { toast(e.message); }
      };
    });
  }

  const clr = $p('#kClearAll');
  if (clr) clr.onclick = async () => {
    try {
      for (const ch of KEY_CH) await api('/api/clip/keys', { id: c.id, channel: ch.k, keys: [] });
      await refreshSoft(); renderKeys(); invalidatePreview();
      toast('关键帧清空了');
    } catch (e) { toast(e.message); }
  };
}

/* ───────── 文稿剪辑 ───────── */

function tt(sec) {
  sec = Math.max(0, sec || 0);
  const m = Math.floor(sec / 60), s = Math.floor(sec % 60);
  return String(m).padStart(2, '0') + ':' + String(s).padStart(2, '0');
}

let docTimer = null;
async function renderDoc() {
  const box = $p('#pDoc');
  if (!box) return;
  box.innerHTML = '<div class="empty-tip">读取字幕…</div>';
  let r;
  try { r = await api('/api/text/list'); }
  catch (e) { box.innerHTML = '<div class="empty-tip">' + esc(e.message) + '</div>'; return; }
  if (!r.count) {
    box.innerHTML = '<div class="empty-tip">这条时间线上还没有字幕。<br>用「工具 → 语音转字幕」生成，或者点时间线上方的 ＋文字 手打一句。</div>';
    return;
  }
  box.innerHTML = `<div class="sect">共 ${r.count} 句</div>
    <div class="khint">改字直接生效。点左边的时刻能跳过去。删掉一句，同一轨后面的字幕自动往前补。</div>
    ${r.items.map(it => `
      <div class="docrow">
        <div class="dochead">
          <span class="doct" data-t="${it.start}">${tt(it.start)}</span>
          <span class="docd">${it.dur.toFixed(2)}s</span>
          <button class="docdel" data-id="${it.id}">删这句</button>
        </div>
        <textarea class="doctx" data-id="${it.id}" rows="2">${esc(it.text)}</textarea>
      </div>`).join('')}`;

  box.querySelectorAll('.doct').forEach(el => {
    el.onclick = () => { try { seekTo(+el.dataset.t + 0.02); } catch (e) { } };
  });
  box.querySelectorAll('.doctx').forEach(el => {
    el.oninput = () => {
      const id = el.dataset.id;
      clearTimeout(docTimer);
      docTimer = setTimeout(async () => {
        try { await api('/api/text/set', { id, text: el.value }); await refreshSoft(); invalidatePreview(); }
        catch (e) { toast('没存上：' + e.message); }
      }, 400);
    };
  });
  box.querySelectorAll('.docdel').forEach(el => {
    el.onclick = async () => {
      const id = el.dataset.id;
      if (!confirm('删掉这一句，同一轨后面的字幕往前补？')) return;
      try {
        const r2 = await api('/api/text/ripple', { id });
        S.tl = r2.timeline;
        renderTL(); renderKeys(); renderDoc();
        invalidatePreview();
        toast('删掉一句，后面提前了 ' + (r2.shift || 0).toFixed(2) + 's');
      } catch (e) { toast(e.message); }
    };
  });
}

/* ───────── 节拍卡点 ───────── */

S.beats = null;

(function bindBeats() {
  const ba = $p('#btnBeats'), bc = $p('#btnBeatCut'), info = $p('#beatInfo');
  if (!ba || !bc) return;
  ba.onclick = async () => {
    const c = sel();
    info.textContent = '正在听…';
    ba.disabled = true;
    try {
      const q = c && c.materialId ? ('?materialId=' + encodeURIComponent(c.materialId)) : '';
      const r = await api('/api/audio/beats' + q);
      S.beats = r.beats || [];
      if (!r.count) {
        info.textContent = '这段没听出明显的重音，换一段节奏清楚的音频试试。';
        bc.disabled = true;
      } else {
        const gaps = [];
        for (let i = 1; i < S.beats.length; i++) gaps.push(S.beats[i] - S.beats[i - 1]);
        const avg = gaps.length ? gaps.reduce((a, b) => a + b, 0) / gaps.length : 0;
        info.textContent = `${r.name || '素材'}：找到 ${r.count} 个重音，平均间隔 ${avg.toFixed(2)}s` +
          (avg > 0.05 ? `（约 ${Math.round(60 / avg)} BPM）` : '');
        bc.disabled = !sel();
      }
    } catch (e) { info.textContent = '没分析成：' + e.message; bc.disabled = true; }
    ba.disabled = false;
  };
  bc.onclick = async () => {
    const c = sel();
    if (!c) return toast('先选中要切的片段');
    if (!S.beats || !S.beats.length) return toast('先点「分析节拍」');
    const sp = Math.max(0.1, c.speed || 1);
    const times = S.beats
      .map(t => c.start + (t - (c.in || 0)) / sp)
      .filter(t => t > c.start + 0.05 && t < c.start + c.duration - 0.05);
    if (!times.length) return toast('这些重音点都不在这个片段里，先把播放头挪到有声音的地方或换个片段');
    bc.disabled = true;
    try {
      const r = await api('/api/clip/beatcut', { id: c.id, times });
      S.tl = r.timeline;
      renderTL(); renderKeys();
      invalidatePreview();
      toast('按节拍切成了 ' + r.pieces + ' 段');
    } catch (e) { toast(e.message); }
    bc.disabled = false;
  };
})();

/* 切页签时把两个新面板刷一遍（studio.js 的 tab 是 onclick 绑的，这里挂在冒泡上） */
document.addEventListener('click', e => {
  const b = e.target.closest && e.target.closest('.tabs button');
  if (!b) return;
  const p = b.dataset.pane;
  if (p === 'keys') setTimeout(renderKeys, 0);
  if (p === 'doc') setTimeout(renderDoc, 0);
});

/* 选中片段或播放头一动，动效面板就跟着更新 */
(function watchSel() {
  const old = window.renderProps;
  if (typeof old !== 'function') return;
  window.renderProps = function () {
    const r = old.apply(this, arguments);
    try { if ($p('#pane-keys') && $p('#pane-keys').classList.contains('on')) renderKeys(); } catch (e) { }
    try { paintExtra(); } catch (e) { }
    return r;
  };
})();

/* ───────── 2.2.0：蒙版 / 抠像 / 变速曲线 ─────────
   三个都落在片段 JSON 上（mask / keyColor / speedCurve），
   后端 GraphBuilder 负责翻成 ffmpeg 滤镜，这里只管改值。 */

function mountExtra() {
  const pane = $p('#pane-color');
  if (!pane || $p('#pExtra')) return;
  const d = document.createElement('div');
  d.id = 'pExtra';
  pane.appendChild(d);
  d.addEventListener('input', onExtraInput);
  d.addEventListener('change', onExtraChange);
  d.addEventListener('click', onExtraKey);
}

/* 蒙版那几行右边的「打点」：把滑杆当前值在播放头处钉成关键帧。
   打之前先确保蒙版是开着的，否则打完看不到变化，容易以为没生效。 */
async function onExtraKey(e) {
  const b = e.target.closest && e.target.closest('.xkey');
  if (!b) return;
  e.preventDefault();
  const c = extraSel();
  if (!c) return;
  const ch = b.dataset.key;
  const keyEl = b.dataset.kv;
  const m = maskOf(c);
  const kc = keyOf(c);
  if (ch === 'maskx' || ch === 'masky' || ch === 'maskw' || ch === 'maskh' || ch === 'maskfeather') {
    if (!m.enabled) m.enabled = true;
  } else if (!kc.enabled) kc.enabled = true;
  const t = Math.max(0, Math.min(c.duration || 1, (S.t || 0) - (c.start || 0)));
  const v = {
    maskx: m.x, masky: m.y,
    maskw: m.w, maskh: m.h,
    maskfeather: m.feather ?? 0.04,
    keysimilarity: kc.similarity ?? 0.3,
    keyblend: kc.blend ?? 0.08
  }[ch];
  await setKeyVal(c, ch, t, v == null ? 0.5 : v);
  paintExtra();
  try { if (typeof renderKeys === 'function') renderKeys(); } catch (err) { }
}

function extraSel() { try { return sel(); } catch (e) { return null; } }

function maskOf(c) {
  return c.mask || (c.mask = { enabled: false, shape: 'rect', x: 0.5, y: 0.5, w: 0.6, h: 0.6, feather: 0.04, invert: false });
}
function keyOf(c) {
  return c.keyColor || (c.keyColor = { enabled: false, color: '#00FF00', similarity: 0.3, blend: 0.08 });
}
function speedAt(pts, t) {
  let s = 1;
  for (const p of pts) if (p.t <= t + 1e-6) s = p.speed;
  return s;
}
function curve3(c) {
  const d = Math.max(0.1, c.duration || 1);
  const pts = Array.isArray(c.speedCurve) ? c.speedCurve : null;
  if (!pts || pts.length < 2) return [1, 1, 1];
  return [0, 1, 2].map(i => +speedAt(pts, d * i / 3).toFixed(2));
}

function paintExtra() {
  const box = $p('#pExtra');
  if (!box) return;
  const c = extraSel();
  if (!c || c.kind === 3) { box.innerHTML = ''; return; }
  const mk = c.mask || {};
  const kc = c.keyColor || {};
  const sp = Array.isArray(c.speedCurve) && c.speedCurve.length >= 2;
  const s3 = curve3(c);
  const rg = (k, label, v, min, max, step, unit, kch) => `
    <div class="row"><label>${label}</label>
      <input type="range" data-x="${k}" min="${min}" max="${max}" step="${step}" value="${v}">
      <span class="val">${(+v).toFixed(2)}${unit || ''}</span>
      ${kch ? `<button class="kbtn xkey" data-key="${kch}" data-kv="${k}" title="把当前值在播放头处打成关键帧">打点</button>` : ''}</div>`;

  box.innerHTML = `
    <div class="xsec">
      <div class="xsec-h">蒙版</div>
      <label class="xck"><input type="checkbox" data-x="mask.enabled" ${mk.enabled ? 'checked' : ''}> 启用蒙版（只露这块画面）</label>
      <div class="row"><label>形状</label>
        <select data-x="mask.shape">
          <option value="rect" ${(mk.shape || 'rect') === 'rect' ? 'selected' : ''}>矩形</option>
          <option value="ellipse" ${mk.shape === 'ellipse' ? 'selected' : ''}>椭圆</option>
        </select></div>
      ${rg('mask.x', '中心 X', mk.x ?? 0.5, 0, 1, 0.01, '', 'maskx')}
      ${rg('mask.y', '中心 Y', mk.y ?? 0.5, 0, 1, 0.01, '', 'masky')}
      ${rg('mask.w', '宽度', mk.w ?? 0.6, 0.05, 1.5, 0.01, '', 'maskw')}
      ${rg('mask.h', '高度', mk.h ?? 0.6, 0.05, 1.5, 0.01, '', 'maskh')}
      ${rg('mask.feather', '羽化', mk.feather ?? 0.04, 0, 0.5, 0.01, '', 'maskfeather')}
      <label class="xck"><input type="checkbox" data-x="mask.invert" ${mk.invert ? 'checked' : ''}> 反转（挖洞）</label>
      <div class="xhint">中心、宽高、羽化都能打关键帧：把播放头挪到位、按下那行的「打点」，蒙版就跟着走过去。</div>
    </div>

    <div class="xsec">
      <div class="xsec-h">抠像（绿幕 / 蓝幕）</div>
      <label class="xck"><input type="checkbox" data-x="keyColor.enabled" ${kc.enabled ? 'checked' : ''}> 启用抠像</label>
      <div class="row"><label>抠掉颜色</label>
        <input type="color" data-x="keyColor.color" value="${kc.color || '#00FF00'}"></div>
      ${rg('keyColor.similarity', '容差', kc.similarity ?? 0.3, 0.05, 0.9, 0.01, '', 'keysimilarity')}
      ${rg('keyColor.blend', '边缘过渡', kc.blend ?? 0.08, 0, 0.5, 0.01, '', 'keyblend')}
      <div class="xhint">容差与过渡打了点之后，抠像改用逐像素色距计算，数值随时间走。</div>
    </div>

    <div class="xsec">
      <div class="xsec-h">变速曲线</div>
      <label class="xck"><input type="checkbox" data-x="speedCurve.on" ${sp ? 'checked' : ''}> 启用分段变速（3 段均分）</label>
      ${rg('speedCurve.s0', '前段', s3[0], 0.25, 4, 0.05, 'x')}
      ${rg('speedCurve.s1', '中段', s3[1], 0.25, 4, 0.05, 'x')}
      ${rg('speedCurve.s2', '后段', s3[2], 0.25, 4, 0.05, 'x')}
      <div class="xhint">改完松手会在后台生成变速副本，几秒后预览生效；生成期间仍按原速显示。</div>
    </div>`;
}

function onExtraInput(e) {
  const k = e.target.dataset && e.target.dataset.x;
  if (!k) return;
  const val = e.target.parentElement && e.target.parentElement.querySelector('.val');
  if (val && e.target.type === 'range') val.textContent = (+e.target.value).toFixed(2) + (k.startsWith('speedCurve.s') ? 'x' : '');
}

function applyExtra(c, k, el) {
  const num = () => parseFloat(el.value);
  if (k.startsWith('mask.')) {
    const m = maskOf(c), f = k.slice(5);
    m[f] = el.type === 'checkbox' ? el.checked : (el.tagName === 'SELECT' ? el.value : num());
    return;
  }
  if (k.startsWith('keyColor.')) {
    const m = keyOf(c), f = k.slice(9);
    m[f] = el.type === 'checkbox' ? el.checked : (el.type === 'color' ? el.value : num());
    return;
  }
  const d = Math.max(0.1, c.duration || 1);
  if (k === 'speedCurve.on') {
    if (el.checked) {
      c.speedCurve = [{ t: 0, speed: 1 }, { t: d / 3, speed: 1 }, { t: d * 2 / 3, speed: 1 }, { t: d, speed: 1 }];
    } else c.speedCurve = null;
    return;
  }
  if (k.startsWith('speedCurve.s')) {
    const i = Math.max(0, Math.min(2, +k.slice(11)));
    if (!Array.isArray(c.speedCurve) || c.speedCurve.length < 2) {
      c.speedCurve = [{ t: 0, speed: 1 }, { t: d / 3, speed: 1 }, { t: d * 2 / 3, speed: 1 }, { t: d, speed: 1 }];
    }
    const pts = c.speedCurve.map(p => ({ t: p.t, speed: p.speed }));
    pts[i].speed = num();
    if (i === 2 && pts.length > 3) pts[3].speed = num();
    c.speedCurve = pts;
  }
}

async function onExtraChange(e) {
  const k = e.target.dataset && e.target.dataset.x;
  if (!k) return;
  const c = extraSel();
  if (!c) return;
  applyExtra(c, k, e.target);
  try {
    if (typeof commit === 'function') commit();
    else if (window.commit) window.commit();
  } catch (err) { }
}

mountExtra();
if (document.readyState !== 'loading') setTimeout(() => { mountExtra(); paintExtra(); }, 0);
else document.addEventListener('DOMContentLoaded', () => { mountExtra(); paintExtra(); });

/* ───────── 2.4.0 复合片段（多时间线嵌套） ─────────
   子时间线在后台整条渲成中间 mp4，主时间线里它就是一个普通片段；
   双击进去改，点面包屑回来，中间文件按内容哈希自动换新。 */
S.seqInfo = { currentTimelineId: 'timeline-01', depth: 0, breadcrumb: [] };

function rememberSeq(st) {
  if (!st || !st.currentTimelineId) return;
  S.seqInfo = { currentTimelineId: st.currentTimelineId, depth: st.depth || 0, breadcrumb: st.breadcrumb || [] };
}

function paintSeqBar() {
  const crumb = $p('#seqCrumb'), back = $p('#btnSeqBack');
  if (!crumb || !back) return;
  const info = S.seqInfo || {};
  const nested = info.currentTimelineId && info.currentTimelineId !== 'timeline-01';
  if (!nested) { crumb.style.display = 'none'; back.style.display = 'none'; return; }
  crumb.textContent = (info.breadcrumb || []).map(b => b.name || b.id).join('  /  ');
  crumb.style.display = '';
  back.style.display = '';
}

function decorateSeq() {
  $$p('#tracks .clip').forEach(el => {
    let c = null;
    try { c = findClip(el.dataset.id); } catch (e) { }
    el.classList.toggle('seqc', !!(c && c.kind === 4));
  });
}

async function refreshSeqBar() {
  try { rememberSeq(await api('/api/state')); } catch (e) { }
  paintSeqBar();
  decorateSeq();
}

async function seqPackSel() {
  const c = sel();
  if (!c) { toast('先在时间线上选中一个片段'); return; }
  if (c.kind === 3) { toast('文字片段不能单独打包，选它下面那条视频'); return; }
  const ids = [c.id];
  const all = (S.tl.tracks || []).reduce((a, t) => a.concat(t.clips || []), []);
  let grew = true;
  while (grew) {
    grew = false;
    for (const x of all) {
      if (x.parentId && ids.indexOf(x.parentId) >= 0 && ids.indexOf(x.id) < 0) { ids.push(x.id); grew = true; }
    }
  }
  const r = await api('/api/seq/pack', { clipIds: ids });
  if (r.state) { setState(r.state); rememberSeq(r.state); }
  paintSeqBar(); decorateSeq();
  invalidatePreview();
  toast('已打包成复合片段，子时间线正在后台渲', 3000);
  try { await api('/api/seq/render', { id: r.seqId }); } catch (e) { }
}

async function seqEnterClip(c) {
  if (!c || c.kind !== 4 || !c.seqId) { toast('选中的不是复合片段'); return; }
  const st = await api('/api/seq/open', { id: c.id });
  setState(st); rememberSeq(st);
  paintSeqBar(); decorateSeq();
  invalidatePreview();
  toast('已进入「' + ((st.timeline && st.timeline.name) || '复合片段') + '」，双击别的复合片段还能再往里走', 3200);
}

async function seqUnpack() {
  const c = sel();
  if (!c || c.kind !== 4) { toast('选中的不是复合片段'); return; }
  const r = await api('/api/seq/unpack', { id: c.id });
  if (r.state) { setState(r.state); rememberSeq(r.state); }
  paintSeqBar(); decorateSeq();
  invalidatePreview();
  toast('已拆开，铺回 ' + (r.count || 0) + ' 个片段', 2600);
}

async function seqBack() {
  if (!S.seqInfo || S.seqInfo.currentTimelineId === 'timeline-01') { toast('已经在主时间线'); return; }
  const st = await api('/api/seq/back', {});
  setState(st); rememberSeq(st);
  paintSeqBar(); decorateSeq();
  invalidatePreview();
  toast('已返回上一级，子时间线正在按新内容重渲', 3000);
  try { await api('/api/seq/render', {}); } catch (e) { }
}

(function bindSeqUI() {
  const btn = $p('#btnSeq');
  if (btn) btn.onclick = () => {
    openModal('复合片段',
      '<div style="line-height:1.8;color:var(--dim, #a8a8b4)">把选中的片段（连挂在它下面的字幕、贴图）打包成一条子时间线，主时间线里它就变成一个片段。<br>双击这个片段可以进去再改，改完点面包屑回来，最多套三层。</div>',
      [
        { t: '打包选中片段', cls: 'btn gold', fn: seqPackSel },
        { t: '进入选中复合片段', fn: () => seqEnterClip(sel()) },
        { t: '拆开选中复合片段', fn: seqUnpack },
        { t: '返回上一级', fn: seqBack }
      ]);
  };
  const back = $p('#btnSeqBack');
  if (back) back.onclick = () => { seqBack().catch(e => toast(e.message)); };
  const crumb = $p('#seqCrumb');
  if (crumb) crumb.onclick = () => { seqBack().catch(e => toast(e.message)); };
  const tracks = $p('#tracks');
  if (tracks) {
    tracks.addEventListener('dblclick', e => {
      const el = e.target && e.target.closest ? e.target.closest('.clip') : null;
      if (!el) return;
      let c = null;
      try { c = findClip(el.dataset.id); } catch (err) { }
      if (c && c.kind === 4) {
        e.preventDefault(); e.stopPropagation();
        seqEnterClip(c).catch(err => toast(err.message));
      }
    }, true);
    new MutationObserver(() => decorateSeq()).observe(tracks, { childList: true, subtree: true });
  }
  const open = $p('#btnOpen');
  if (open) open.addEventListener('click', () => setTimeout(refreshSeqBar, 1600));
  setTimeout(refreshSeqBar, 800);
})();
