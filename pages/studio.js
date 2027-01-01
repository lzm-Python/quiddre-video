/* Quiddre Video 网页版编辑器
   全部数据在本地内核里，这里只负责界面与交互。 */

const $ = s => document.querySelector(s);
const $$ = s => [...document.querySelectorAll(s)];

const TRACK_TYPE = { 0: 'video', 1: 'audio', 2: 'text' };
const CLIP_KIND = { 0: 'video', 1: 'image', 2: 'audio', 3: 'text' };
const PRESETS = ['None','Clear','Warm','Cool','Cinema','Mono','Retro','Vivid','Fade'];
const PRESET_CN = { None:'原片', Clear:'清晰', Warm:'暖阳', Cool:'冷调', Cinema:'电影', Mono:'黑白', Retro:'复古', Vivid:'鲜艳', Fade:'褪色' };
const TRANS = { None:'无', Dissolve:'溶解', SlideLeft:'左滑', SlideUp:'上滑', SlideDown:'下滑', ZoomIn:'放大', SlideRight:'右滑', Whip:'急速甩', Bounce:'弹入', Diagonal:'斜切', FadeBlack:'黑场', FlashWhite:'闪白' };
const BLENDS = [['normal','正常'],['screen','滤色'],['multiply','正片叠底'],['overlay','叠加'],['softlight','柔光'],['difference','差值'],['gray','去色叠']];

const S = {
  proj: null, tl: null, mats: [], missing: {}, root: '', seqLabels: {},
  selId: null, t: 0, pps: 80,
  playing: false, previewReady: false, previewJob: null,
  busy: false, autoTimer: null, frameTimer: null
};

/* ───────── 接口 ───────── */
async function api(path, body, method) {
  const opt = { method: method || (body ? 'POST' : 'GET') };
  if (body) { opt.headers = { 'Content-Type': 'application/json' }; opt.body = JSON.stringify(body); }
  const r = await fetch(path, opt);
  let j = null;
  try { j = await r.json(); } catch (e) { }
  if (!j) throw new Error('接口无响应: ' + path);
  if (j.ok === false) throw new Error(j.error || '请求失败');
  return j;
}
function toast(msg, ms) {
  const el = $('#toast'); el.textContent = msg; el.classList.add('on');
  clearTimeout(el._t); el._t = setTimeout(() => el.classList.remove('on'), ms || 2200);
}
const fmt = t => {
  t = Math.max(0, t || 0);
  const h = Math.floor(t / 3600), m = Math.floor(t % 3600 / 60), s = Math.floor(t % 60);
  const f = Math.floor((t % 1) * 30);
  return `${String(h).padStart(2,'0')}:${String(m).padStart(2,'0')}:${String(s).padStart(2,'0')}`;
};
const r2 = n => Math.round((n || 0) * 100) / 100;

/* ───────── 状态同步 ───────── */
function applyState(st) {
  S.proj = st.project; S.tl = st.timeline; S.mats = st.materials || []; S.root = st.root;
  $('#projName').textContent = (st.project?.name || '未命名') + '  ·  ' + (st.timeline?.width) + '×' + (st.timeline?.height);
  $('#verTag').textContent = 'v' + (st.version || '');
  $('#canvasInfo').textContent = `${st.timeline.width} × ${st.timeline.height} · ${st.timeline.fps}fps`;
  renderMats(); renderTL(); renderProps();
  refreshMissing();
}

async function reload() {
  try { applyState(await api('/api/state')); } catch (e) { toast('连不上内核：' + e.message, 4000); }
  refreshCaps();
  refreshSeqLabels();
  checkOverlaps();
}

/* 复合片段在时间线上的小标签："内 4 片 · 2 层"。层数套深了光看名字看不出里面还有盒子，
   这里由内核算好一次给过来，前端只管显示。 */
async function refreshSeqLabels() {
  try {
    const r = await api('/api/seq/labels');
    S.seqLabels = r.labels || {};
    renderTL();
  } catch { }
}

/* 旧工程里已经存在的同轨重叠：只报不修，让用户自己决定挪开还是就这么用。
   一条轨道同一时刻只放一个片段，重叠处会被上面那段盖住，看着像画面突然切了。
   想修就点提示条上的「排开重叠处」——只挪起点，时长、入点、速度都不动。 */
let overlapsWarned = '';
let overlapsHere = 0;
async function checkOverlaps() {
  try {
    const r = await api('/api/overlaps');
    const cur = (S.tl && S.tl.id) || '';
    overlapsHere = (r.items || []).filter(x => !cur || x.timeline === cur).length;
    const nb = (r.bands || []).map(b => b.trackId + b.from + '-' + b.to + 'x' + b.count).join('|');
    if (nb !== S.ovBandKey) { S.ovBandKey = nb; S.ovBands = r.bands || []; renderTL(); }
    showOverlapBar(r.count || 0, r.items && r.items[0], r.count - overlapsHere, r.seconds || 0);
    if (!r.count) { overlapsWarned = ''; return; }
    const key = r.items.map(x => x.timeline + x.a.id + x.b.id).join('|');
    if (key === overlapsWarned) return;
    overlapsWarned = key;
    const first = r.items[0];
    const where = first.timelineName === '时间线 01' || !first.timelineName ? first.track : first.timelineName + ' · ' + first.track;
    toast(`有 ${r.count} 处同轨重叠（先是 ${where} ${first.from.toFixed(2)}s 处），拖动时会顶住，旧的位置不会自动改`, 4200);
  } catch { }
}

/* 底部一条窄提示条：说清有几处，并给一个能点的"排开重叠处"。
   toast 会自己消失，重叠这事得一直挂在眼前，直到真排开。
   复合片段里的重叠在当前这条上点不动，所以另外给一个「排开全部」。 */
function showOverlapBar(n, first, others, seconds) {
  let bar = document.getElementById('ovBar');
  if (!n) { if (bar) bar.remove(); return; }
  if (!bar) {
    bar = document.createElement('div');
    bar.id = 'ovBar';
    bar.className = 'ovbar';
    bar.innerHTML = '<span id="ovTxt"></span><button id="ovFix" type="button">排开重叠处</button>' +
                    '<button id="ovFixAll" type="button">排开全部</button>' +
                    '<button id="ovX" type="button" title="先不管，只是收起来">×</button>';
    document.body.appendChild(bar);
    bar.querySelector('#ovX').onclick = () => bar.classList.add('off');
    bar.querySelector('#ovFix').onclick = () => tidyOverlaps(false);
    bar.querySelector('#ovFixAll').onclick = () => tidyOverlaps(true);
  }
  bar.classList.remove('off');
  const where = first
    ? (first.timelineName === '时间线 01' || !first.timelineName ? first.track : first.timelineName + ' · ' + first.track)
      + ' ' + (first.from || 0).toFixed(2) + 's 处'
    : '';
  const secTxt = seconds >= 0.05 ? `，占了 ${seconds.toFixed(2)}s` : '';
  bar.querySelector('#ovTxt').textContent = (n === 1
    ? `这条轨道里有两段叠在一起（${where}），后放的那段会把前一段盖住`
    : `有 ${n} 处同轨重叠（先是 ${where}${secTxt}），后放的那段会把前一段盖住`)
    + (others > 0 ? `；另 ${others} 处在复合片段里` : '');
  const fix = bar.querySelector('#ovFix');
  fix.disabled = false;
  fix.textContent = '排开重叠处';
  const fixAll = bar.querySelector('#ovFixAll');
  fixAll.style.display = others > 0 ? '' : 'none';
  fixAll.disabled = false;
  fixAll.textContent = '排开全部';
}

/* 排开：只动起点，时长/入点/速度不动；排开之后重叠没了，提示条自己收起来。
   all=true 连复合片段里的时间线一起排。 */
async function tidyOverlaps(all) {
  const bar = document.getElementById('ovBar');
  const fix = bar && bar.querySelector('#ovFix');
  const fixAll = bar && bar.querySelector('#ovFixAll');
  if (all && fixAll) { fixAll.disabled = true; fixAll.textContent = '正在排…'; }
  else if (fix) { fix.disabled = true; fix.textContent = '正在排…'; }
  try {
    const r = all
      ? await api('/api/timeline/tidy', { all: true })
      : await api('/api/timeline/tidy', { timelineId: (S.tl && S.tl.id) || '', all: false });
    if (r.moved) toast(`排开了 ${r.moved} 处（只挪起点，时长和入点没动）`, 3000);
    else toast(all ? '全工程没有同轨重叠' : '这条时间线没有重叠，进到复合片段里再排', 3000);
    if (all && fixAll) { fixAll.disabled = false; fixAll.textContent = '排开全部'; }
    await reload();
  } catch (e) {
    toast('排开失败：' + (e && e.message ? e.message : e), 3000);
    if (all && fixAll) { fixAll.disabled = false; fixAll.textContent = '排开全部'; }
    else if (fix) { fix.disabled = false; fix.textContent = '排开重叠处'; }
  }
}

/* 轻量版只带 Whisper 的托管壳，没有 native 运行库。先问内核要能力表，
   语音转字幕入口在轻量版里直接标明白、不给点，别等点下去才报错。 */
async function refreshCaps() {
  try {
    const r = await fetch('/health');
    const j = await r.json();
    S.caps = j;
    const btn = $('#aiSub');
    if (btn) {
      const ok = j.whisper !== false;
      btn.disabled = !ok;
      btn.title = ok ? '' : '轻量版不带语音识别的 native 运行库，要转字幕请装完整版';
      btn.textContent = ok ? '语音转字幕' : '语音转字幕（轻量版不支持）';
    }
  } catch (e) { }
}
function setState(st) { applyState(st); }

async function saveSoon() {
  clearTimeout(S.autoTimer);
  S.autoTimer = setTimeout(async () => {
    try { await api('/api/save', {}); } catch (e) { }
  }, 900);
}

/* ───────── 素材库 ───────── */
function renderMats() {
  const box = $('#matList');
  if (!S.mats.length) { box.innerHTML = '<div class="empty-tip">还没有素材</div>'; return; }
  box.innerHTML = S.mats.map(m => {
    const kind = m.kind === 1 ? '图片' : m.kind === 2 ? '音频' : '';
    const miss = S.missing && S.missing[m.id];
    if (miss) return `<div class="mat miss" data-id="${m.id}" title="原文件不在了：${esc(m.path || '')}">
      <div class="mthumb">⚠</div>
      <div style="min-width:0">
        <div class="m1">${esc(m.name)}</div>
        <div class="m2" style="color:#e2725b">原文件不在了</div>
      </div>
      <span class="badge">缺失</span>
    </div>`;
    return `<div class="mat" data-id="${m.id}" title="${esc(m.path)}">
      <img src="/api/thumb?id=${m.id}&v=${encodeURIComponent(m.name)}" onerror="this.style.visibility='hidden'">
      <div style="min-width:0">
        <div class="m1">${esc(m.name)}</div>
        <div class="m2">${m.width||0}×${m.height||0} · ${(m.duration||0).toFixed(1)}s</div>
      </div>
      ${kind ? `<span class="badge">${kind}</span>` : ''}
    </div>`;
  }).join('');
  box.querySelectorAll('.mat').forEach(el => {
    el.onmousedown = e => startDragMat(e, el.dataset.id);
    el.ondblclick = () => addMatToTL(el.dataset.id);
    if (el.classList.contains('miss')) el.onclick = () => openRelink();
  });
}

/* 2.5.0 素材找回：先问一遍内核哪些素材的原文件不在了，再决定要不要亮按钮 */
async function refreshMissing() {
  try {
    const r = await api('/api/media/missing');
    S.missing = {};
    (r.items || []).forEach(it => { S.missing[it.id] = it; });
  } catch (e) { S.missing = S.missing || {}; }
  const n = Object.keys(S.missing).length;
  const btn = $('#btnRelink');
  if (btn) {
    btn.style.display = n > 0 ? '' : 'none';
    btn.textContent = n > 0 ? `找回素材 ${n}` : '找回素材';
  }
  renderMats();
}

/* 找回素材弹窗：先挑一个文件夹，可以先算不落盘，看清楚能接回几个再动手 */
async function openRelink() {
  let dir = S.root || '';
  openModal('找回素材', `
    <div style="color:var(--dim);font-size:12px;line-height:1.7;margin-bottom:10px">
      按“文件名 + 原片大小”认人：大小对上的才自动接回去。<br>
      同一个名字有好几份、大小又都对不上的，一律不认，留给你自己指定——<b style="color:#e2725b">接错片比缺着更麻烦</b>。
    </div>
    <div class="crumb"><button class="btn ghost" id="rUp" style="flex:0 0 auto;padding:4px 10px">↑ 上级</button><div class="path" id="rPath">…</div></div>
    <div class="flist" id="rList" style="max-height:210px"></div>
    <div id="rMsg" style="font-size:12px;margin-top:10px;color:var(--dim);line-height:1.7">还没开始找。</div>
    <div style="display:flex;gap:8px;margin-top:10px">
      <button class="btn" id="rDry">先看看能找到几个</button>
      <button class="btn gold" id="rGo">就在这个文件夹里找</button>
    </div>`, [{ t: '关掉', cls: 'btn ghost' }]);

  async function load(d) {
    try {
      const r = await api('/api/browse?dir=' + encodeURIComponent(d || ''));
      dir = r.dir || '';
      $('#rPath').textContent = dir || '（没给路径）';
      const dirs = (r.items || []).filter(it => it.dir === true);
      $('#rList').innerHTML = dirs.length
        ? dirs.map((it, i) => `<div class="fitem" data-i="${i}"><span class="ic">▸</span><span class="nm">${esc(it.name)}</span><span class="sz"></span></div>`).join('')
        : '<div class="empty-tip">里面没有子文件夹了，就在这一层找</div>';
      $$('#rList .fitem').forEach(el => {
        el.onclick = () => load(dirs[+el.dataset.i].path);
      });
    } catch (e) { $('#rMsg').textContent = '读目录失败：' + e.message; }
  }
  $('#rUp').onclick = () => load(dir.replace(/[/\\][^/\\]+[/\\]?$/, '') || '');
  load(dir);

  async function run(dry) {
    $('#rMsg').textContent = dry ? '正在试算…' : '正在找回…';
    try {
      const r = await api('/api/media/relink', { folders: dir ? [dir] : [], dry });
      const lines = [];
      lines.push(dry ? `试算：扫到 ${r.scanned} 个媒体文件，能接回 <b>${r.fixedCount}</b> 个（还没落盘）`
                     : `已接回 <b>${r.fixedCount}</b> 个，还缺 ${r.missingAfter} 个`);
      (r.fixes || []).slice(0, 6).forEach(f => {
        lines.push(`· ${esc(f.name)}${f.sizeMatched ? '' : ' <span style="color:#e0a33a">（只对上了名字，大小不一样）</span>'}`);
      });
      if ((r.fixes || []).length > 6) lines.push(`· 还有 ${r.fixes.length - 6} 个…`);
      if ((r.ambiguous || []).length) lines.push(`<span style="color:#e2725b">${r.ambiguous.length} 个同名多份、大小对不上，没敢认</span>`);
      if ((r.notFound || []).length) lines.push(`${r.notFound.length} 个连名字都没撞上`);
      $('#rMsg').innerHTML = lines.join('<br>');
      if (!dry) { await reload(); toast(`接回 ${r.fixedCount} 个素材`); }
    } catch (e) { $('#rMsg').textContent = '失败：' + e.message; }
  }
  $('#rDry').onclick = () => run(true);
  $('#rGo').onclick = () => run(false);
}
$('#btnRelink').onclick = () => openRelink();

/* 2.5.1 收纳素材：把素材收进工程自己的 media/，之后整个工程目录拷走就能打开 */
async function openCollect() {
  openModal('收纳素材', `
    <div style="color:var(--dim);font-size:12px;line-height:1.7;margin-bottom:10px">
      把工程用到的素材收进工程目录里的 <b style="color:var(--gold)">media/</b>，路径改写成工程内的位置。<br>
      收完之后整个工程目录拷到另一台电脑、换台机器都能直接打开，不用再靠「找回素材」。
    </div>
    <div id="cMsg" style="font-size:12px;color:var(--dim);line-height:1.7">算一下要收多少…</div>
    <div style="display:flex;gap:8px;margin-top:12px">
      <button class="btn" id="cCopy">复制一份进去</button>
      <button class="btn gold" id="cMove">搬进去（原位置删掉）</button>
    </div>`, [{ t: '关掉', cls: 'btn ghost' }]);
  try {
    const d = await api('/api/media/collect', { dry: true });
    const mb = szText(d.bytes);
    $('#cMsg').innerHTML = d.total
      ? `要收 <b>${d.total}</b> 个素材，合计 <b style="color:var(--gold)">${mb}</b>` +
        (d.already ? `；另有 ${d.already} 个已经在 media/ 里` : '') +
        (d.missing ? `<br><span style="color:#e2725b">${d.missing} 个原文件已经不在了，这次收不了，先去「找回素材」</span>` : '')
      : `没有要收的（${d.already} 个已经在工程目录里）` + (d.missing ? `，${d.missing} 个原文件缺失` : '');
    if (!d.total) { $('#cCopy').disabled = true; $('#cMove').disabled = true; }
  } catch (e) { $('#cMsg').textContent = '算不出来：' + e.message; }

  async function run(move) {
    $('#cMsg').textContent = move ? '正在搬…' : '正在复制…';
    try {
      const r = await api('/api/media/collect', { move });
      $('#cMsg').innerHTML = `已收进 <b>${r.done}</b> 个，${szText(r.movedBytes)}，落在<br>${esc(r.mediaDir)}`;
      toast(`收纳 ${r.done} 个素材`);
      await reload();
    } catch (e) { $('#cMsg').textContent = '失败：' + e.message; }
  }
  $('#cCopy').onclick = () => run(false);
  $('#cMove').onclick = () => run(true);
}
$('#btnCollect').onclick = () => openCollect();

/* 2.5.2 自检瘦身：没被时间线用到的、和别的素材一模一样的、media/ 里没人认的，列清单再删 */
async function openAudit() {
  openModal('自检瘦身', `
    <div style="color:var(--dim);font-size:12px;line-height:1.7;margin-bottom:10px">
      查三样东西：<b style="color:var(--gold)">没被时间线用到</b>的素材、
      <b style="color:var(--gold)">和另一份一模一样</b>的重复份、
      <b style="color:var(--gold)">media/ 里没人认</b>的散文件。<br>
      清理只动工程自己 media/ 里的文件，外面路径一概不碰；在用的素材默认保留一份。
    </div>
    <div id="aMsg" style="font-size:12px;color:var(--dim);line-height:1.7">正在查…</div>
    <div id="aList" style="max-height:220px;overflow:auto;margin-top:8px;font-size:12px"></div>
    <div style="display:flex;gap:8px;margin-top:12px">
      <button class="btn gold" id="aAll">全部清理</button>
      <button class="btn" id="aOrphan">只清孤儿文件</button>
    </div>`, [{ t: '关掉', cls: 'btn ghost' }]);
  let d = null;
  try {
    d = await api('/api/media/audit');
    const parts = [];
    if (d.unused) parts.push(`没用到 ${d.unused} 个（${byteNote(d.unusedBytes)}）`);
    if (d.dup) parts.push(`重复 ${d.dup} 个（${byteNote(d.dupBytes)}）`);
    if (d.orphan) parts.push(`孤儿文件 ${d.orphan} 个（${szText(d.orphanBytes)}）`);
    $('#aMsg').innerHTML = d.count
      ? parts.join('　') + `<br>合计能省 <b style="color:var(--gold)">${szText(d.freedBytes)}</b>`
      : '工程很干净：没有多余的素材，media 里也没有没人认的文件。';
    $('#aList').innerHTML = (d.items || []).slice(0, 60).map(i => {
      const tag = i.kind === 'unused' ? '没用到' : (i.kind === 'dup' ? '重复' : '孤儿');
      const color = i.kind === 'orphan' ? '#e2725b' : (i.kind === 'dup' ? '#c9a227' : 'var(--dim)');
      return `<div style="padding:4px 0;border-bottom:1px solid rgba(255,255,255,.05);display:flex;gap:8px">
        <span style="color:${color};flex:0 0 44px">${tag}</span>
        <span style="flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${esc(i.path)}">${esc(i.name)}</span>
        <span style="color:var(--dim);flex:0 0 auto">${i.bytes ? szText(i.bytes) : '不省盘'}</span>
      </div>`;
    }).join('') || '';
    if (!d.count) { $('#aAll').disabled = true; $('#aOrphan').disabled = true; }
  } catch (e) { $('#aMsg').textContent = '查不出来：' + e.message; }

  async function clean(all) {
    $('#aMsg').textContent = '正在清理…';
    try {
      const r = await api('/api/media/audit/clean', all
        ? { unused: true, dup: true, orphan: true }
        : { unused: false, dup: false, orphan: true });
      $('#aMsg').innerHTML = `摘掉 <b>${r.removed}</b> 条素材、删了 <b>${r.filesDeleted}</b> 个文件，省出 <b style="color:var(--gold)">${szText(r.freedBytes)}</b>` +
        (r.left ? `<br>还剩 ${r.left} 项（多是文件在外部路径上的，只清列表不省盘）` : '');
      $('#aList').innerHTML = '';
      $('#aAll').disabled = true; $('#aOrphan').disabled = true;
      toast(all ? '瘦身完成' : '孤儿文件已清');
      await reload();
    } catch (e) { $('#aMsg').textContent = '失败：' + e.message; }
  }
  $('#aAll').onclick = () => clean(true);
  $('#aOrphan').onclick = () => clean(false);
}
$('#btnAudit').onclick = () => openAudit();

/* 体积说人话：几千字节别写成 0.0 MB */
function szText(b) {
  b = Number(b) || 0;
  if (b < 1024) return b + ' B';
  if (b < 1048576) return Math.round(b / 1024) + ' KB';
  if (b < 1073741824) return (b / 1048576).toFixed(1) + ' MB';
  return (b / 1073741824).toFixed(2) + ' GB';
}
/* 自检用：外部路径上的只清列表、不省盘，别写成 0 B */
const byteNote = b => (Number(b) > 0 ? szText(b) : '文件在外部');

const esc = s => String(s == null ? '' : s).replace(/[&<>"]/g, c => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;' }[c]));

/* 把素材加到时间线：视频/图片进主轨末尾，音频进音频轨，自动追加不重叠 */
async function addMatToTL(mid, trackId, at) {
  const m = S.mats.find(x => x.id === mid);
  if (!m) return;
  let kind = m.kind;                       // 0 视频 1 图片 2 音频 3 文字
  let target = trackId;
  if (!target) {
    const wantType = kind === 2 ? 1 : (kind === 3 ? 2 : 0);
    const tr = S.tl.tracks.filter(t => t.type === wantType);
    target = (tr.find(t => t.name.includes('叠加')) || tr[tr.length - 1] || {}).id;
  }
  const start = at != null ? at : tlEndOnTrack(target);
  const clip = {
    kind, materialId: mid, start, in: 0,
    duration: m.duration > 0 ? m.duration : 5,
    speed: 1, volume: 1, muted: false, opacity: 1,
    x: 0, y: 0, scale: 1, rotation: 0, fadeIn: 0, fadeOut: 0,
    denoise: false, pitch: 0,
    transition: { type: 0, duration: 0.5 },
    color: { brightness: 0, contrast: 1, saturation: 1, temperature: 0, highlight: 0, shadow: 0, sharpen: 0, vignette: 0, preset: 0 },
    name: m.name
  };
  const r = await api('/api/clip/set', { trackId: target, clip });
  setState({ ...stateOf(r), root: S.root, version: S.proj && '1.6.0' });
  S.selId = r.timeline.tracks.flatMap(t => t.clips).find(c => c.materialId === mid && Math.abs(c.start - start) < 0.01)?.id || S.selId;
  renderTL(); renderProps();
  invalidatePreview();
}
function stateOf(r) {
  return { project: S.proj, timeline: r.timeline, materials: S.mats, root: S.root, version: '1.6.0' };
}
function tlEndOnTrack(trackId) {
  const t = S.tl.tracks.find(x => x.id === trackId);
  if (!t || !t.clips.length) return 0;
  return Math.max(...t.clips.map(c => c.start + c.duration));
}

/* ───────── 时间线渲染 ───────── */
const RULER_H = 24, TRACK_H = 52;
function tlLen() {
  const L = S.tl ? (S.tl.tracks.reduce((m, t) => Math.max(m, ...t.clips.map(c => c.start + c.duration), 0), 0)) : 0;
  return Math.max(L, 10);
}
function renderTL() {
  if (!S.tl) return;
  const len = tlLen();
  const inner = $('#tlInner');
  const width = 96 + len * S.pps + 240;
  inner.style.width = width + 'px';

  // 标尺
  const step = pickStep();
  let ticks = '';
  for (let t = 0; t <= len + step; t += step) {
    ticks += `<div class="tick" style="left:${96 + t * S.pps}px">${stepLabel(t)}</div>`;
  }
  $('#ruler').innerHTML = ticks;

  // 轨道
  $('#tracks').innerHTML = S.tl.tracks.map(tr => {
    const type = TRACK_TYPE[tr.type];
    const clips = tr.clips.map(c => clipHTML(c, type)).join('');
    return `<div class="track" data-track="${tr.id}">
      <div class="thead">
        <div class="tn">${esc(tr.name)}</div>
        <div class="tbtns">
          <button data-act="hide" class="${tr.hidden ? 'on' : ''}" title="显示/隐藏">${tr.hidden ? '隐' : '显'}</button>
          <button data-act="mute" class="${tr.muted ? 'on' : ''}" title="静音">${tr.muted ? '静' : '音'}</button>
          <button data-act="del" title="删除轨道">✕</button>
        </div>
      </div>
      <div class="lane" data-track="${tr.id}">${clips}${bandHTML(tr.id)}</div>
    </div>`;
  }).join('');

  bindTL();
  updatePlayhead();
  $('#tlInfo').textContent = `总长 ${len.toFixed(2)}s · ${S.tl.tracks.reduce((n,t)=>n+t.clips.length,0)} 个片段`;
  $('#totT').textContent = fmt(len);
}

/* 同轨重叠在轨道上画一条斜纹带：光靠底部提示条说"有 3 处"，人还得自己在几秒里找。
   带子按内核合并好的区间画，落在哪段、叠了几处，一眼就看得到。 */
function bandHTML(trackId) {
  return (S.ovBands || []).filter(b => b.trackId === trackId).map(b => {
    const x = b.from * S.pps;
    const w = Math.max(3, (b.to - b.from) * S.pps);
    return `<div class="ovband" style="left:${x}px;width:${w}px"
        title="同轨重叠 ${b.from.toFixed(2)}s–${b.to.toFixed(2)}s，叠 ${b.count} 处，拖动时会顶住">
      ${w > 34 ? `<span>叠 ${b.count}</span>` : ''}
    </div>`;
  }).join('');
}
function clipHTML(c, type) {
  const x = c.start * S.pps, w = Math.max(6, c.duration * S.pps);
  const cls = c.kind === 3 ? 'text' : type;
  const mat = S.mats.find(m => m.id === c.materialId);
  let strip = '';
  if (mat && mat.thumb && (type !== 'audio') && w > 24) {
    const n = Math.max(1, Math.min(14, Math.floor(w / 60)));
    strip = `<div class="thumbstrip">${Array(n).fill(`<div style="background-image:url('/api/thumb?id=${mat.id}')"></div>`).join('')}</div>`;
  }
  const nm0 = c.kind === 3 ? (c.text?.content || '文字') : (c.name || mat?.name || '');
  const tag = c.kind === 4 ? (S.seqLabels?.[c.seqId] || '') : '';
  const nm = c.kind === 4 ? ('◆ ' + (nm0 || '复合片段') + (tag ? '  ' + tag : '')) : nm0;
  return `<div class="clip ${cls} ${c.id === S.selId ? 'sel' : ''}" data-id="${c.id}"
      style="left:${x}px;width:${w}px" title="${esc(nm)}  ${c.duration.toFixed(2)}s">
    ${strip}
    <div class="cn">${esc(nm)}</div>
    <div class="cd">${c.duration.toFixed(1)}s</div>
    <div class="hd l"></div><div class="hd r"></div>
  </div>`;
}
function pickStep() {
  const cands = [0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300];
  for (const c of cands) if (c * S.pps >= 62) return c;
  return 600;
}
const stepLabel = t => {
  if (t < 60) return t.toFixed(t % 1 ? 1 : 0) + 's';
  const m = Math.floor(t / 60), s = Math.round(t % 60);
  return m + ':' + String(s).padStart(2, '0');
};
function updatePlayhead() {
  $('#playhead').style.left = (96 + S.t * S.pps) + 'px';
  $('#curT').textContent = fmt(S.t);
  const L = tlLen();
  $('#seekFill').style.width = Math.min(100, S.t / L * 100) + '%';
  $('#seekHead').style.left = Math.min(100, S.t / L * 100) + '%';
}

/* ───────── 时间线交互 ───────── */
function bindTL() {
  // 轨道头按钮
  $$('#tracks .thead button').forEach(b => {
    b.onclick = async e => {
      e.stopPropagation();
      const trId = b.closest('.track').dataset.track;
      const tr = S.tl.tracks.find(x => x.id === trId);
      const act = b.dataset.act;
      if (act === 'del') {
        if (!confirm('删除轨道「' + tr.name + '」和里面的片段？')) return;
        const r = await api('/api/track/delete', { id: trId });
        S.tl = r.timeline; renderTL(); renderProps(); saveSoon(); invalidatePreview(); return;
      }
      if (act === 'mute') { const r = await api('/api/track/update', { id: trId, muted: !tr.muted }); S.tl = r.timeline; }
      if (act === 'hide') { const r = await api('/api/track/update', { id: trId, hidden: !tr.hidden }); S.tl = r.timeline; }
      renderTL(); saveSoon(); invalidatePreview();
    };
  });

  // 选中 / 拖动
  $$('#tracks .clip').forEach(el => {
    el.onmousedown = e => startClipDrag(e, el);
  });
  $$('#tracks .lane').forEach(lane => {
    lane.onmousedown = e => {
      if (e.target.classList.contains('lane')) {
        S.selId = null; renderTL(); renderProps();
        seekTo((e.offsetX) / S.pps);
      }
    };
  });

  // 标尺点击定位
  $('#ruler').onmousedown = e => {
    const move = ev => seekTo((ev.clientX - 96 - $('#tl').getBoundingClientRect().left + $('#tl').scrollLeft) / S.pps);
    move(e);
    const up = () => { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); };
    document.addEventListener('mousemove', move); document.addEventListener('mouseup', up);
  };
}

function startClipDrag(e, el) {
  e.stopPropagation(); e.preventDefault();
  const id = el.dataset.id;
  const clip = findClip(id);
  if (!clip) return;
  S.selId = id; renderTL(); renderProps();

  const isLeft = e.target.classList.contains('l');
  const isRight = e.target.classList.contains('r');
  const sx = e.clientX, st = S.t, sc = { ...clip, color: { ...clip.color }, transition: { ...clip.transition }, text: clip.text ? { ...clip.text } : null };
  let moved = false;
  let hitZero = false;
  let hitNb = false;

  const move = ev => {
    const dx = (ev.clientX - sx) / S.pps;
    if (Math.abs(ev.clientX - sx) > 2) moved = true;
    // 同轨邻片：一条轨道同一时刻只放一个片段，拖动不能压上去。想叠画面请另开轨道。
    const laneId = clip._trackId || trackOfClip(sc.id);
    const tr = S.tl.tracks.find(t => t.id === laneId);
    const others = tr ? tr.clips.filter(o => o.id !== sc.id && !o.parentId) : [];
    if (isLeft) {
      let ns = Math.max(0, snap(sc.start + dx));
      const fl = fitLeft(others, sc.start, ns);
      ns = fl.s;
      if (fl.hit && !hitNb) { hitNb = true; toast('左边挨着同轨的片段了，再往左会压上去', 2000); }
      let ndur = sc.duration - (ns - sc.start);
      if (ndur < 0.1) { ns = sc.start + sc.duration - 0.1; ndur = 0.1; }
      clip.start = r2(ns); clip.duration = r2(ndur);
      if (clip.kind === 4) {
        // 复合片段：先按入点前移预览；入点不够时由服务端在松手后统一降速补齐
        clip.in = r2(Math.max(0, sc.in + (ns - sc.start) * (sc.speed || 1)));
      } else {
        clip.in = r2(sc.in + (ns - sc.start));
      }
    } else if (isRight) {
      let nd = Math.max(0.1, r2(snap(sc.duration + dx)));
      const fr = fitRight(others, sc.start, nd);
      nd = fr.d;
      if (fr.hit && !hitNb) { hitNb = true; toast('右边挨着同轨的片段了，拖长到这里为止', 2000); }
      clip.duration = nd;
    } else {
      // 整段平移：只挪位置，时长和入点不动，拖到时间线开头就顶住（语义是"搬"，不是"拉"）
      const want = snap(sc.start + dx);
      const fm = fitMove(others, sc.start, Math.max(0, r2(want)), sc.duration);
      clip.start = Math.max(0, fm.s);
      if (want < 0 && !hitZero) { hitZero = true; toast('已经到时间线开头，整段平移时长不变', 2000); }
      else if (fm.hit && !hitNb) { hitNb = true; toast('和同轨的片段挨着了，一条轨道只放一段，要叠画面请另开轨道', 2200); }
      // 垂直跨轨
      const lane = laneAt(ev.clientY);
      if (lane && lane !== clip._trackId) clip._trackId = lane;
    }
    renderTL();
  };
  const up = async () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    if (!moved) return;
    const trackId = clip._trackId || trackOfClip(clip.id);
    delete clip._trackId;
    try {
      // 复合片段拖右边缘 = 按比例变速，整条子时间线铺满这一段；
      // 服务端算速度，前端不用知道子时间线有多长
      if (isRight && clip.kind === 4) {
        const r = await api('/api/clip/stretch', { id: clip.id, duration: clip.duration });
        S.tl = r.state.timeline; renderTL(); renderProps(); saveSoon(); invalidatePreview();
        if (r.adjusted) toast('右边同轨还有个片段，长度就顶在这里', 2200);
        else toast('复合片段已按 ' + r.speed.toFixed(2) + ' 倍速铺满 ' + r.duration.toFixed(2) + ' 秒', 2200);
        return;
      }
      // 复合片段拖左边缘：往左越过入点时服务端会降速补齐，按原始值重算
      if (isLeft && clip.kind === 4) {
        const r = await api('/api/clip/stretch-left', {
          id: clip.id, start: clip.start,
          origStart: sc.start, origDuration: sc.duration,
          origIn: sc.in, origSpeed: sc.speed || 1
        });
        S.tl = r.state.timeline; renderTL(); renderProps(); saveSoon(); invalidatePreview();
        if (r.adjusted) {
          toast('左边同轨还有个片段，起点就顶在这里', 2200);
        } else if (Math.abs(r.speed - (sc.speed || 1)) > 0.005) {
          toast('入点已经到子时间线开头，整段按 ' + r.speed.toFixed(2) + ' 倍速铺满 ' + r.duration.toFixed(2) + ' 秒', 2400);
        }
        return;
      }
      const r = await api('/api/clip/set', { trackId, clip, drag: isLeft ? 'left' : isRight ? 'right' : 'move' });
      S.tl = r.timeline; renderTL(); renderProps(); saveSoon(); invalidatePreview();
      if (r.adjusted) toast('已经顶到同轨相邻的片段，按最近的空档放了', 2200);
    } catch (err) { toast(err.message); }
  };
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}
/* ───────── 同轨防撞 ─────────
   一条轨道同一时刻只放一个片段，跟桌面版、服务端是同一套规则（Models.cs 的 Track.Fit*）。
   这里先钳一遍是为了拖动过程看着就跟松手后的结果一致，最后仍以服务端为准。 */
function clashAt(others, s, d) {
  const e = s + d;
  return others.some(o => s < o.start + o.duration - 0.001 && e > o.start + 0.001);
}
function fitMove(others, origStart, wantStart, dur) {
  // 原来就叠着的（旧工程）不硬拆，等它自己挪出重叠以后再管
  if (clashAt(others, origStart, dur)) return { s: wantStart, hit: false };
  if (!clashAt(others, wantStart, dur)) return { s: wantStart, hit: false };
  const cands = [0];
  for (const o of others) { cands.push(o.start + o.duration); cands.push(o.start - dur); }
  let best = null;
  for (const c of cands) {
    const cs = Math.max(0, r2(c));
    if (clashAt(others, cs, dur)) continue;
    if (best === null || Math.abs(cs - wantStart) < Math.abs(best - wantStart)) best = cs;
  }
  if (best === null) return { s: wantStart, hit: false };
  return { s: best, hit: true };
}
function fitRight(others, start, wantDur) {
  // 起点已经在旧重叠里就不管了，只禁止越拉越长；不然打开老工程一动就跳
  if (others.some(o => start >= o.start - 0.001 && start < o.start + o.duration - 0.001)) return { d: wantDur, hit: false };
  let limit = Infinity;
  for (const o of others) if (o.start >= start && o.start < limit) limit = o.start;
  if (!isFinite(limit)) return { d: wantDur, hit: false };
  const cap = Math.max(0.05, limit - start);
  return wantDur > cap ? { d: r2(cap), hit: true } : { d: wantDur, hit: false };
}
function fitLeft(others, origStart, wantStart) {
  if (wantStart >= origStart - 0.001) return { s: wantStart, hit: false };  // 往右缩，碰不到人
  let limit = 0;
  for (const o of others) {
    const oe = o.start + o.duration;
    if (oe <= origStart + 0.001 && oe > limit) limit = oe;
  }
  return wantStart < limit - 0.001 ? { s: r2(limit), hit: true } : { s: wantStart, hit: false };
}

function laneAt(y) {
  const lanes = $$('#tracks .lane');
  for (const l of lanes) {
    const b = l.getBoundingClientRect();
    if (y >= b.top && y <= b.bottom) return l.dataset.track;
  }
  return null;
}
function findClip(id) {
  for (const t of S.tl.tracks) { const c = t.clips.find(x => x.id === id); if (c) return c; }
  return null;
}
function trackOfClip(id) {
  for (const t of S.tl.tracks) if (t.clips.some(c => c.id === id)) return t.id;
  return S.tl.tracks[0]?.id;
}
function snap(t) {
  const step = 0.1;
  const g = Math.round(t / step) * step;
  return Math.abs(g - t) < 0.06 ? g : t;
}

/* 素材拖到时间线 */
function startDragMat(e, mid) {
  const ghost = document.createElement('div');
  ghost.style.cssText = 'position:fixed;pointer-events:none;z-index:999;padding:4px 9px;border-radius:5px;background:var(--gold);color:var(--onGold);font-size:12px;font-weight:600;';
  ghost.textContent = '拖到轨道';
  document.body.appendChild(ghost);
  const mv = ev => { ghost.style.left = (ev.clientX + 10) + 'px'; ghost.style.top = (ev.clientY - 10) + 'px'; };
  mv(e);
  const up = async ev => {
    document.removeEventListener('mousemove', mv); document.removeEventListener('mouseup', up);
    ghost.remove();
    if (Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 5) return; // 当点击处理
    const lane = laneAt(ev.clientY);
    if (!lane) return;
    const rect = $(`#tracks .lane[data-track="${lane}"]`).getBoundingClientRect();
    const at = Math.max(0, (ev.clientX - rect.left + $('#tl').scrollLeft) / S.pps);
    await addMatToTL(mid, lane, snap(at));
  };
  document.addEventListener('mousemove', mv);
  document.addEventListener('mouseup', up);
}

/* ───────── 播放与预览 ───────── */
function seekTo(t) {
  S.t = Math.max(0, Math.min(tlLen(), t));
  updatePlayhead();
  if (S.playing) { const v = $('#vid'); if (v.src) v.currentTime = S.t; return; }
  showStill();
}
function invalidatePreview() {
  S.previewReady = false;
  $('#vid').style.display = 'none';
  $('#still').style.display = 'block';
}
function showStill() {
  if (!S.tl || !S.mats.length) return;
  clearTimeout(S.frameTimer);
  S.frameTimer = setTimeout(async () => {
    const v = $('#vid');
    if (S.playing && S.previewReady && v.src) { v.currentTime = S.t; return; }
    const img = $('#still');
    img.style.display = 'block';
    v.style.display = 'none';
    img.src = `/api/frame?t=${S.t}&w=720&_=${Date.now()}`;
    $('#stageHint').style.display = 'none';
  }, 220);
}
async function makePreview() {
  if (S.busy) return;
  S.busy = true;
  toast('正在渲染预览…');
  $('#btnPreview').textContent = '渲染中…';
  try {
    const r = await api('/api/preview', {});
    const job = await pollJob(r.jobId, p => {
      $('#btnPreview').textContent = '渲染 ' + Math.round(p) + '%';
    });
    if (job.state !== 'done') throw new Error(job.error || '渲染失败');
    const v = $('#vid');
    v.src = '/api/file?path=' + encodeURIComponent(job.file) + '&v=' + Date.now();
    v.load();
    S.previewReady = true;
    $('#still').style.display = 'none';
    v.style.display = 'block';
    await new Promise(res => { v.onloadedmetadata = res; setTimeout(res, 3000); });
    toast('预览就绪');
  } catch (e) {
    toast('预览失败：' + e.message, 3500);
  } finally {
    S.busy = false;
    $('#btnPreview').textContent = '生成预览';
  }
}
async function pollJob(id, onp) {
  for (let i = 0; i < 3600; i++) {
    const r = await api('/api/job?id=' + encodeURIComponent(id));
    if (onp) onp(r.job.progress || 0);
    if (r.job.state === 'done' || r.job.state === 'failed' || r.job.state === 'partial') return r.job;
    await new Promise(x => setTimeout(x, 500));
  }
  throw new Error('超时');
}

function togglePlay() {
  const v = $('#vid');
  if (!S.previewReady) { makePreview(); return; }
  if (S.playing) {
    v.pause(); S.playing = false; $('#btnPlay').textContent = '▶';
  } else {
    if (Math.abs(v.currentTime - S.t) > 0.3) v.currentTime = S.t;
    v.play(); S.playing = true; $('#btnPlay').textContent = '❚❚';
  }
}
$('#vid').addEventListener('timeupdate', () => {
  if (!S.playing) return;
  S.t = $('#vid').currentTime;
  updatePlayhead();
  keepPlayheadVisible();
});
$('#vid').addEventListener('ended', () => { S.playing = false; $('#btnPlay').textContent = '▶'; });

/* 拖预览画面定位：剪映要在属性里输数字，这里直接拖 */
(function () {
  const box = $('#stageBox');
  if (!box) return;
  box.addEventListener('mousedown', e => {
    const c = sel();
    if (!c || c.kind === 2 || c.kind === 3) return;
    e.preventDefault();
    const rect = box.getBoundingClientRect();
    const k = (S.tl ? S.tl.width : 1920) / Math.max(1, rect.width);
    const x0 = e.clientX, y0 = e.clientY, cx = c.x || 0, cy = c.y || 0;
    box.style.cursor = 'grabbing';
    const mv = ev => {
      c.x = Math.round(cx + (ev.clientX - x0) * k);
      c.y = Math.round(cy + (ev.clientY - y0) * k);
      const sx = $('#pX'), sy = $('#pY');
      if (sx) { sx.value = c.x; const v = sx.parentElement.querySelector('.val'); if (v) v.textContent = c.x; }
      if (sy) { sy.value = c.y; const v = sy.parentElement.querySelector('.val'); if (v) v.textContent = c.y; }
    };
    const up = () => {
      document.removeEventListener('mousemove', mv);
      document.removeEventListener('mouseup', up);
      box.style.cursor = '';
      commit();
    };
    document.addEventListener('mousemove', mv);
    document.addEventListener('mouseup', up);
  });
})();
function keepPlayheadVisible() {
  const x = 96 + S.t * S.pps;
  const el = $('#tl');
  if (x < el.scrollLeft + 120) el.scrollLeft = Math.max(0, x - 120);
  else if (x > el.scrollLeft + el.clientWidth - 80) el.scrollLeft = x - el.clientWidth + 80;
}

/* ───────── 属性面板 ───────── */
function sel() { return S.selId ? findClip(S.selId) : null; }
function renderProps() {
  const c = sel();
  renderBase(c); renderColor(c); renderText(c); renderFx(c);
}
function bindRange(el, get, set, label, min, max, step) {
  el.value = get();
  const v0 = el.parentElement.querySelector('.val');
  if (v0) v0.textContent = (+el.value).toFixed(step < 1 ? 2 : 0);
  el.oninput = () => { set(parseFloat(el.value)); const v = el.parentElement.querySelector('.val'); if (v) v.textContent = (+el.value).toFixed(step < 1 ? 2 : 0); };
  el.onchange = () => commit();
}
let commitTimer = null;
function commit() {
  const c = sel(); if (!c) return;
  clearTimeout(commitTimer);
  commitTimer = setTimeout(async () => {
    try {
      const r = await api('/api/clip/set', { trackId: trackOfClip(c.id), clip: c });
      S.tl = r.timeline; renderTL(); saveSoon(); invalidatePreview();
    } catch (e) { toast(e.message); }
  }, 260);
}

function renderBase(c) {
  const box = $('#pBase');
  if (!c) { box.innerHTML = '<div class="empty-tip">选中时间线上的片段</div>'; return; }
  const mat = S.mats.find(m => m.id === c.materialId);
  const dur = mat ? mat.duration : c.duration;
  const hasSound = c.kind === 0 || c.kind === 2;
  const hasPic = c.kind === 0 || c.kind === 1;
  box.innerHTML = `
    <div style="font-size:12px;color:var(--text);margin-bottom:2px">${esc(c.kind===3 ? (c.text?.content||'文字') : (c.name||'片段'))}</div>
    <div style="font-size:11px;color:var(--dim2);margin-bottom:12px">${CLIP_KIND[c.kind] || ''} · 素材 ${dur.toFixed(2)}s</div>

    <div class="row"><label>开始</label><input type="range" id="pStart" min="0" max="${Math.max(1, tlLen())}" step="0.05"><span class="val"></span></div>
    <div class="row"><label>时长</label><input type="range" id="pDur" min="0.1" max="${Math.max(1, dur)}" step="0.05"><span class="val"></span></div>
    <div class="row"><label>入点</label><input type="range" id="pIn" min="0" max="${Math.max(0, dur - 0.1)}" step="0.05"><span class="val"></span></div>
    <div class="row"><label>速度</label><input type="range" id="pSpeed" min="0.1" max="8" step="0.05"><span class="val"></span></div>
    <div class="chiprow" style="margin-top:4px">
      ${[['0.5','0.5×'],['1','1×'],['1.5','1.5×'],['2','2×'],['3','3×'],['4','4×']].map(([v,n])=>`<div class="chip" data-sp="${v}">${n}</div>`).join('')}
    </div>
    ${hasSound ? `
    <div class="hr"></div>
    <div class="sect">声音</div>
    <div class="row"><label>音量</label><input type="range" id="pVol" min="0" max="2" step="0.01"><span class="val"></span></div>
    <div class="row"><label>声音淡入</label><input type="range" id="pAf" min="0" max="3" step="0.05"><span class="val"></span></div>
    <div class="row"><label>声音淡出</label><input type="range" id="pAo" min="0" max="3" step="0.05"><span class="val"></span></div>
    <div class="chiprow" style="margin-top:8px">
      <div class="chip ${c.muted?'on':''}" id="pMute">静音</div>
      <div class="chip ${c.denoise?'on':''}" id="pDenoise">降噪</div>
    </div>
    <div class="row"><label>变声</label><input type="range" id="pPitch" min="-1" max="1" step="0.05"><span class="val"></span></div>
    ` : ''}
    ${hasPic ? `
    <div class="hr"></div>
    <div class="sect">画面</div>
    <div class="row"><label>不透明</label><input type="range" id="pOpa" min="0" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>画面淡入</label><input type="range" id="pFi" min="0" max="3" step="0.05"><span class="val"></span></div>
    <div class="row"><label>画面淡出</label><input type="range" id="pFo" min="0" max="3" step="0.05"><span class="val"></span></div>
    <div class="row"><label>缩放</label><input type="range" id="pScale" min="0.1" max="3" step="0.01"><span class="val"></span></div>
    <div class="row"><label>横向</label><input type="range" id="pX" min="-960" max="960" step="1"><span class="val"></span></div>
    <div class="row"><label>纵向</label><input type="range" id="pY" min="-540" max="540" step="1"><span class="val"></span></div>
    <div class="row"><label>旋转</label><input type="range" id="pRot" min="-180" max="180" step="1"><span class="val"></span></div>
    <div class="chiprow" style="margin-top:8px">
      <div class="chip ${c.reverse?'on':''}" id="pRev">倒放</div>
      <div class="chip ${c.flipH?'on':''}" id="pFlipH">水平翻转</div>
      <div class="chip ${c.flipV?'on':''}" id="pFlipV">上下翻转</div>
    </div>
    <div class="btnrow"><button class="btn ghost" id="pFit">一键铺满</button><button class="btn ghost" id="pResetPos">复位</button></div>
    <div style="color:var(--dim2);font-size:11px;margin-top:2px">提示：直接拖预览画面也能挪位置。</div>
    ` : ''}
  `;
  bindRange($('#pStart'), () => c.start, v => { c.start = r2(v); }, '', 0, tlLen(), 0.05);
  bindRange($('#pDur'), () => c.duration, v => { c.duration = r2(v); }, '', 0.1, dur, 0.05);
  bindRange($('#pIn'), () => c.in, v => { c.in = r2(v); }, '', 0, dur, 0.05);
  bindRange($('#pSpeed'), () => c.speed, v => { c.speed = r2(v); }, '', 0.1, 8, 0.05);
  box.querySelectorAll('[data-sp]').forEach(ch => ch.onclick = () => { c.speed = +ch.dataset.sp; renderBase(c); commit(); });
  if ($('#pVol')) {
    bindRange($('#pVol'), () => c.volume, v => { c.volume = r2(v); }, '', 0, 2, 0.01);
    bindRange($('#pAf'), () => c.audioFadeIn || 0, v => { c.audioFadeIn = r2(v); }, '', 0, 3, 0.05);
    bindRange($('#pAo'), () => c.audioFadeOut || 0, v => { c.audioFadeOut = r2(v); }, '', 0, 3, 0.05);
    bindRange($('#pPitch'), () => c.pitch, v => { c.pitch = r2(v); }, '', -1, 1, 0.05);
    $('#pMute').onclick = () => { c.muted = !c.muted; renderProps(); commit(); };
    $('#pDenoise').onclick = () => { c.denoise = !c.denoise; renderProps(); commit(); };
  }
  if ($('#pOpa')) {
    bindRange($('#pOpa'), () => c.opacity, v => { c.opacity = r2(v); }, '', 0, 1, 0.01);
    bindRange($('#pFi'), () => c.fadeIn, v => { c.fadeIn = r2(v); }, '', 0, 3, 0.05);
    bindRange($('#pFo'), () => c.fadeOut, v => { c.fadeOut = r2(v); }, '', 0, 3, 0.05);
    bindRange($('#pScale'), () => c.scale, v => { c.scale = r2(v); }, '', 0.1, 3, 0.01);
    bindRange($('#pX'), () => c.x, v => { c.x = Math.round(v); }, '', -960, 960, 1);
    bindRange($('#pY'), () => c.y, v => { c.y = Math.round(v); }, '', -540, 540, 1);
    bindRange($('#pRot'), () => c.rotation, v => { c.rotation = Math.round(v); }, '', -180, 180, 1);
    $('#pRev').onclick = () => { c.reverse = !c.reverse; renderBase(c); commit(); };
    $('#pFlipH').onclick = () => { c.flipH = !c.flipH; renderBase(c); commit(); };
    $('#pFlipV').onclick = () => { c.flipV = !c.flipV; renderBase(c); commit(); };
    $('#pFit').onclick = () => {
      const m = S.mats.find(x => x.id === c.materialId);
      if (!m || !m.width) return;
      const W = S.tl.width, H = S.tl.height;
      c.scale = r2(Math.min(W / m.width, H / m.height));
      c.x = 0; c.y = 0; renderProps(); commit();
    };
    $('#pResetPos').onclick = () => { c.scale = 1; c.x = 0; c.y = 0; c.rotation = 0; renderProps(); commit(); };
  }
}

function renderColor(c) {
  const box = $('#pColor');
  if (!c || c.kind === 2) { box.innerHTML = '<div class="empty-tip">选中画面片段可调色</div>'; return; }
  const col = c.color || (c.color = { brightness:0, contrast:1, saturation:1, temperature:0, highlight:0, shadow:0, sharpen:0, vignette:0, preset:0 });
  box.innerHTML = `
    <div class="sect">滤镜预设</div>
    <div class="chiprow" id="presets">${PRESETS.map((p, i) => `<div class="chip ${col.preset === i ? 'on' : ''}" data-p="${i}">${PRESET_CN[p]}</div>`).join('')}</div>
    <div class="hr"></div>
    <div class="row"><label>亮度</label><input type="range" id="c1" min="-1" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>对比度</label><input type="range" id="c2" min="0.3" max="2" step="0.01"><span class="val"></span></div>
    <div class="row"><label>饱和度</label><input type="range" id="c3" min="0" max="2.5" step="0.01"><span class="val"></span></div>
    <div class="row"><label>色温</label><input type="range" id="c4" min="-1" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>高光</label><input type="range" id="c5" min="-1" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>阴影</label><input type="range" id="c6" min="-1" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>锐化</label><input type="range" id="c7" min="0" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>暗角</label><input type="range" id="c8" min="0" max="1" step="0.01"><span class="val"></span></div>
    <div class="btnrow"><button class="btn ghost" id="cReset">恢复默认</button></div>
  `;
  box.querySelectorAll('#presets .chip').forEach(ch => ch.onclick = () => { col.preset = +ch.dataset.p; renderColor(c); commit(); });
  const b = (id, k) => bindRange($(id), () => col[k], v => { col[k] = r2(v); }, k, 0, 1, 0.01);
  bindRange($('#c1'), () => col.brightness, v => col.brightness = r2(v), '', -1, 1, 0.01);
  bindRange($('#c2'), () => col.contrast, v => col.contrast = r2(v), '', 0.3, 2, 0.01);
  bindRange($('#c3'), () => col.saturation, v => col.saturation = r2(v), '', 0, 2.5, 0.01);
  bindRange($('#c4'), () => col.temperature, v => col.temperature = r2(v), '', -1, 1, 0.01);
  bindRange($('#c5'), () => col.highlight, v => col.highlight = r2(v), '', -1, 1, 0.01);
  bindRange($('#c6'), () => col.shadow, v => col.shadow = r2(v), '', -1, 1, 0.01);
  bindRange($('#c7'), () => col.sharpen, v => col.sharpen = r2(v), '', 0, 1, 0.01);
  bindRange($('#c8'), () => col.vignette, v => col.vignette = r2(v), '', 0, 1, 0.01);
  $('#cReset').onclick = () => {
    Object.assign(col, { brightness:0, contrast:1, saturation:1, temperature:0, highlight:0, shadow:0, sharpen:0, vignette:0, preset:0 });
    renderColor(c); commit();
  };
}

function renderText(c) {
  const box = $('#pText');
  if (!c) { box.innerHTML = '<div class="empty-tip">选中片段</div>'; return; }
  if (c.kind !== 3) {
    box.innerHTML = '<div class="empty-tip">这是画面片段<br>要加字请点时间线工具条的「＋文字」</div>';
    return;
  }
  const t = c.text || (c.text = { content:'文字', fontSize:56, color:'#FFFFFF', x:0, y:380, shadow:true, border:0, borderColor:'#000000', bgColor:'', bgPad:10, bold:false });
  box.innerHTML = `
    <div class="sect">内容</div>
    <textarea id="tContent" rows="3">${esc(t.content)}</textarea>
    <div class="row" style="margin-top:10px"><label>字号</label><input type="range" id="tSize" min="12" max="240" step="1"><span class="val"></span></div>
    <div class="row"><label>位置Y</label><input type="range" id="tY" min="-500" max="500" step="1"><span class="val"></span></div>
    <div class="row"><label>位置X</label><input type="range" id="tX" min="-900" max="900" step="1"><span class="val"></span></div>
    <div class="row"><label>描边</label><input type="range" id="tBorder" min="0" max="12" step="0.5"><span class="val"></span></div>
    <div class="row"><label>颜色</label><input type="text" id="tColor" value="${t.color}" style="flex:1"></div>
    <div class="row"><label>描边色</label><input type="text" id="tBC" value="${t.borderColor}" style="flex:1"></div>
    <div class="row"><label>底色</label><input type="text" id="tBg" value="${t.bgColor||''}" placeholder="留空=无" style="flex:1"></div>
    <div class="chiprow" style="margin-top:6px">
      <div class="chip ${t.shadow?'on':''}" id="tShadow">阴影</div>
      <div class="chip ${t.bold?'on':''}" id="tBold">加粗</div>
    </div>
  `;
  $('#tContent').oninput = e => { t.content = e.target.value; commit(); setTimeout(renderTL, 100); };
  bindRange($('#tSize'), () => t.fontSize, v => t.fontSize = v, '', 12, 240, 1);
  bindRange($('#tY'), () => t.y, v => t.y = v, '', -500, 500, 1);
  bindRange($('#tX'), () => t.x, v => t.x = v, '', -900, 900, 1);
  bindRange($('#tBorder'), () => t.border, v => t.border = v, '', 0, 12, 0.5);
  $('#tColor').onchange = e => { t.color = e.target.value; commit(); };
  $('#tBC').onchange = e => { t.borderColor = e.target.value; commit(); };
  $('#tBg').onchange = e => { t.bgColor = e.target.value; commit(); };
  $('#tShadow').onclick = () => { t.shadow = !t.shadow; renderText(c); commit(); };
  $('#tBold').onclick = () => { t.bold = !t.bold; renderText(c); commit(); };
}

function renderFx(c) {
  const box = $('#pFx');
  if (!c) { box.innerHTML = '<div class="empty-tip">选中片段</div>'; return; }
  const tr = c.transition || (c.transition = { type:0, duration:0.5 });
  const dl = c.delogo || { enabled:false, x:0.7, y:0.03, w:0.25, h:0.1 };
  const bd = c.blend || 'normal';
  const showBlend = c.kind === 0 || c.kind === 1;
  box.innerHTML = `
    ${showBlend ? `<div class="sect">混合模式</div>
    <div class="row"><label>方式</label><select id="blSel">${BLENDS.map(([v, n]) => `<option value="${v}" ${bd===v?'selected':''}>${n}</option>`).join('')}</select></div>
    <div style="color:var(--dim2);font-size:11px;margin:-2px 0 10px">叠在下面轨道上时生效，片段要铺满画面才有明显效果。</div>
    <div class="hr"></div>` : ''}
    <div class="sect">转场（入场）</div>
    <div class="chiprow" id="trans">${Object.keys(TRANS).map((k,i)=>`<div class="chip ${tr.type===i?'on':''}" data-t="${i}">${TRANS[k]}</div>`).join('')}</div>
    <div class="row"><label>时长</label><input type="range" id="trDur" min="0.1" max="3" step="0.05"><span class="val"></span></div>
    <div class="hr"></div>
    <div class="sect">去水印</div>
    <div class="chiprow"><div class="chip ${dl.enabled?'on':''}" id="dlOn">${dl.enabled?'已开启':'未开启'}</div></div>
    <div class="row"><label>左上X</label><input type="range" id="dlX" min="0" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>左上Y</label><input type="range" id="dlY" min="0" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>宽</label><input type="range" id="dlW" min="0.02" max="1" step="0.01"><span class="val"></span></div>
    <div class="row"><label>高</label><input type="range" id="dlH" min="0.02" max="1" step="0.01"><span class="val"></span></div>
  `;
  box.querySelectorAll('#trans .chip').forEach(ch => ch.onclick = () => { tr.type = +ch.dataset.t; renderFx(c); commit(); });
  bindRange($('#trDur'), () => tr.duration, v => tr.duration = r2(v), '', 0.1, 3, 0.05);
  $('#dlOn').onclick = () => { dl.enabled = !dl.enabled; c.delogo = dl; renderFx(c); commit(); };
  const setDl = () => { c.delogo = dl; };
  bindRange($('#dlX'), () => dl.x, v => { dl.x = r2(v); setDl(); }, '', 0, 1, 0.01);
  bindRange($('#dlY'), () => dl.y, v => { dl.y = r2(v); setDl(); }, '', 0, 1, 0.01);
  bindRange($('#dlW'), () => dl.w, v => { dl.w = r2(v); setDl(); }, '', 0.02, 1, 0.01);
  bindRange($('#dlH'), () => dl.h, v => { dl.h = r2(v); setDl(); }, '', 0.02, 1, 0.01);
  if ($('#blSel')) $('#blSel').onchange = e => { c.blend = e.target.value; commit(); toast('混合模式：' + e.target.selectedOptions[0].textContent); };
}

/* ───────── 工具条动作 ───────── */
$('#btnSplit').onclick = async () => {
  const c = sel();
  if (!c) { toast('先选中一个片段'); return; }
  if (S.t <= c.start + 0.1 || S.t >= c.start + c.duration - 0.1) { toast('把播放头移到片段中间再分割'); return; }
  try {
    const r = await api('/api/clip/split', { id: c.id, at: r2(S.t) });
    S.tl = r.timeline; S.selId = r.rightId; renderTL(); renderProps(); saveSoon(); invalidatePreview();
  } catch (e) { toast(e.message); }
};
$('#btnDup').onclick = async () => {
  const c = sel(); if (!c) return toast('先选中片段');
  try {
    const r = await api('/api/clip/duplicate', { id: c.id });
    S.tl = r.timeline; S.selId = r.id; renderTL(); renderProps(); saveSoon(); invalidatePreview();
  } catch (e) { toast(e.message); }
};
$('#btnDel').onclick = async () => {
  const c = sel(); if (!c) return toast('先选中片段');
  try {
    const r = await api('/api/clip/delete', { id: c.id });
    S.tl = r.timeline; S.selId = null; renderTL(); renderProps(); saveSoon(); invalidatePreview();
  } catch (e) { toast(e.message); }
};
$('#btnAddVideo').onclick = () => addTrack('video');
$('#btnAddAudio').onclick = () => addTrack('audio');
async function addTrack(type) {
  try {
    const r = await api('/api/track/add', { type });
    S.tl = r.timeline; renderTL(); saveSoon();
  } catch (e) { toast(e.message); }
}
$('#btnAddText').onclick = async () => {
  let tr = S.tl.tracks.find(t => t.type === 2);
  if (!tr) { const r = await api('/api/track/add', { type: 'text' }); S.tl = r.timeline; tr = S.tl.tracks.find(t => t.type === 2); }
  const clip = {
    kind: 3, start: r2(S.t), in: 0, duration: 4, speed: 1, volume: 1, opacity: 1,
    x: 0, y: 0, scale: 1, rotation: 0, fadeIn: 0, fadeOut: 0,
    transition: { type: 0, duration: 0.5 },
    color: { brightness:0, contrast:1, saturation:1, temperature:0, highlight:0, shadow:0, sharpen:0, vignette:0, preset:0 },
    text: { content: '在这里输入文字', fontSize: 56, color: '#FFFFFF', x: 0, y: 380, shadow: true, border: 0, borderColor: '#000000', bgColor: '', bgPad: 10, bold: false },
    name: '文字'
  };
  try {
    const r = await api('/api/clip/set', { trackId: tr.id, clip });
    S.tl = r.timeline;
    const added = r.timeline.tracks.find(t => t.id === tr.id).clips.find(c => Math.abs(c.start - clip.start) < 0.01 && c.kind === 3);
    S.selId = added ? added.id : null;
    renderTL(); renderProps(); saveSoon(); invalidatePreview();
  } catch (e) { toast(e.message); }
};
$('#btnFreeze').onclick = async () => {
  if (!S.tl) return;
  toast('正在取当前画面…', 4000);
  try {
    const r = await api('/api/frame/freeze', { t: r2(S.t), duration: 3 });
    S.tl = r.timeline; S.selId = r.id; renderTL(); renderProps(); saveSoon(); invalidatePreview();
    toast('已定格，默认 3 秒，可以在基础页改时长');
  } catch (e) { toast(e.message, 4000); }
};
$('#btnFit').onclick = fitTimeline;
function fitTimeline() {
  const len = tlLen();
  const w = $('#tl').clientWidth - 96 - 40;
  S.pps = Math.max(4, Math.min(300, w / Math.max(1, len)));
  $('#zoom').value = S.pps;
  renderTL();
}
$('#zoom').oninput = e => { S.pps = +e.target.value; renderTL(); };
$('#btnPlay').onclick = togglePlay;
$('#seekWrap').onmousedown = e => {
  const rect = $('#seekWrap').getBoundingClientRect();
  const move = ev => { const p = Math.max(0, Math.min(1, (ev.clientX - rect.left) / rect.width)); seekTo(p * tlLen()); };
  move(e);
  const up = () => { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); };
  document.addEventListener('mousemove', move); document.addEventListener('mouseup', up);
};

/* ───────── AI 工具 ───────── */
$('#aiSilence').onclick = async () => {
  const c = sel(); if (!c || !c.materialId) return toast('先选中带声音的画面片段');
  toast('正在分析静音…', 8000);
  try {
    const r = await api('/api/ai/silence', { materialId: c.materialId });
    if (!r.segments.length) return toast('没检测到静音段');
    if (!confirm(`检测到 ${r.segments.length} 段静音，要把它们从片段里剪掉吗？`)) return;
    let cur = c.start + c.duration;
    for (const s of [...r.segments].reverse()) {
      if (s.end - s.start < 0.02) continue;
      // 直接把整段静音从画面里抹掉过于粗暴，这里只做提示
    }
    toast('静音共 ' + r.segments.map(s => (s.end - s.start).toFixed(2) + 's').join(' / '), 6000);
  } catch (e) { toast(e.message); }
};
$('#aiCleanup').onclick = async () => {
  const c = sel(); if (!c || !c.materialId) return toast('先选中要清理的说话片段');
  toast('正在找停顿…', 10000);
  try {
    const r = await api('/api/ai/cleanup', { id: c.id, pad: 0.08 });
    if (!r.removed) return toast(r.message || '没找到停顿', 4000);
    S.tl = r.timeline; S.selId = (r.ids && r.ids[0]) || null;
    renderTL(); renderProps(); saveSoon(); invalidatePreview();
    toast(`去掉 ${r.removed} 段停顿，省 ${r.saved} 秒，切成 ${r.pieces} 段`, 4000);
  } catch (e) { toast(e.message, 5000); }
};
$('#aiScenes').onclick = async () => {
  const c = sel(); if (!c || !c.materialId) return toast('先选中画面片段');
  toast('正在找镜头切换点…', 8000);
  try {
    const r = await api('/api/ai/scenes', { materialId: c.materialId });
    toast(r.cuts.length ? '切点：' + r.cuts.map(x => x.toFixed(2)).join(', ') + ' 秒' : '没检测到明显切点', 6000);
  } catch (e) { toast(e.message); }
};
$('#aiSub').onclick = async () => {
  if (S.caps && S.caps.whisper === false) return toast('轻量版不带语音识别，要转字幕请装完整版', 4000);
  const c = sel(); if (!c || !c.materialId) return toast('先选中画面片段');
  toast('正在识别语音（首次需要模型文件）…', 8000);
  try {
    const r = await api('/api/ai/subtitle', { materialId: c.materialId });
    if (!r.segments || !r.segments.length) return toast('没识别出文字');
    await buildSubtitles(r.segments, c);
  } catch (e) { toast(e.message, 5000); }
};
async function buildSubtitles(segs, base) {
  let tr = S.tl.tracks.find(t => t.type === 2);
  if (!tr) { const r = await api('/api/track/add', { type: 'text' }); S.tl = r.timeline; tr = S.tl.tracks.find(t => t.type === 2); }
  for (const s of segs) {
    const clip = {
      kind: 3, start: r2(base.start + s.start), in: 0, duration: r2(Math.max(0.4, s.end - s.start)), speed: 1, volume: 1, opacity: 1,
      x: 0, y: 0, scale: 1, rotation: 0, fadeIn: 0, fadeOut: 0,
      transition: { type: 0, duration: 0.5 },
      color: { brightness:0, contrast:1, saturation:1, temperature:0, highlight:0, shadow:0, sharpen:0, vignette:0, preset:0 },
      text: { content: s.text, fontSize: 46, color: '#FFFFFF', x: 0, y: 360, shadow: true, border: 2, borderColor: '#000000', bgColor: '', bgPad: 10, bold: true },
      name: '字幕'
    };
    const r = await api('/api/clip/set', { trackId: tr.id, clip });
    S.tl = r.timeline;
  }
  renderTL(); renderProps(); saveSoon(); invalidatePreview();
  toast('已生成 ' + segs.length + ' 条字幕');
}
$('#btnTts').onclick = async () => {
  const text = $('#ttsText').value.trim();
  if (!text) return toast('先输入要念的文字');
  toast('正在合成语音…', 6000);
  try {
    const r = await api('/api/ai/tts', { text });
    await reload();
    toast('配音已加入素材库');
  } catch (e) { toast(e.message, 6000); }
};

/* ───────── 顶栏 ───────── */
$('#btnSave').onclick = async () => { try { await api('/api/save', {}); toast('已保存'); } catch (e) { toast(e.message); } };
$('#btnJson').onclick = async () => {
  try {
    const r = await api('/api/project/json');
    openModal('工程文本', `
      <div style="color:var(--dim);font-size:12px;margin-bottom:8px">工程就存成下面两个 JSON，可以直接改。写坏了会被拒绝，不会毁掉原工程。</div>
      <div class="sect">project.json（画布、主题）</div>
      <textarea id="jP" rows="4" style="font-family:ui-monospace,Menlo,monospace;font-size:11px;width:100%"></textarea>
      <div class="sect">timeline.json（轨道、片段、效果）</div>
      <textarea id="jT" rows="16" style="font-family:ui-monospace,Menlo,monospace;font-size:11px;width:100%"></textarea>
    `, [
      { t: '关闭', cls: 'btn ghost' },
      { t: '保存并重载', cls: 'btn gold', fn: async () => {
          const rs = await api('/api/project/json', { project: $('#jP').value, timeline: $('#jT').value });
          applyState(rs.state); S.selId = null; invalidatePreview(); toast('已重载');
        } }
    ]);
    $('#jP').value = r.project;
    $('#jT').value = r.timeline;
  } catch (e) { toast(e.message, 5000); }
};
$('#btnPreview').onclick = () => { makePreview(); };

$('#btnNew').onclick = () => {
  openModal('新建工程', `
    <div class="row"><label>名称</label><input type="text" id="nName" value="未命名项目"></div>
    <div class="sect">画布比例</div>
    <div class="chiprow" id="nRatio">
      <div class="chip on" data-r="1920x1080">16:9 横屏</div>
      <div class="chip" data-r="1080x1920">9:16 竖屏</div>
      <div class="chip" data-r="1080x1350">4:5</div>
      <div class="chip" data-r="1080x1080">1:1</div>
      <div class="chip" data-r="1440x1080">4:3</div>
    </div>
    <div class="row"><label>宽</label><input type="number" id="nW" value="1920"></div>
    <div class="row"><label>高</label><input type="number" id="nH" value="1080"></div>
  `, [
    { t: '取消', cls: 'btn ghost' },
    { t: '创建', cls: 'btn gold', fn: async () => {
        const w = +$('#nW').value || 1920, h = +$('#nH').value || 1080;
        const r = await api('/api/new', { name: $('#nName').value || '未命名项目', width: w, height: h, fps: 30 });
        applyState(r); S.selId = null; S.t = 0; invalidatePreview();
      } }
  ]);
  $$('#nRatio .chip').forEach(c => c.onclick = () => {
    $$('#nRatio .chip').forEach(x => x.classList.remove('on')); c.classList.add('on');
    const [w, h] = c.dataset.r.split('x'); $('#nW').value = w; $('#nH').value = h;
  });
};

$('#btnOpen').onclick = async () => {
  let list = [];
  try { list = (await api('/api/projects')).projects || []; } catch (e) { }
  const rows = list.length
    ? list.map(p => `<div class="fitem" data-path="${esc(p.path)}"><span class="ic">▣</span><span class="nm">${esc(p.name)}</span><span class="sz">${(p.updated||'').replace('T',' ').slice(0,16)}</span></div>`).join('')
    : '<div class="empty-tip">还没建过工程</div>';
  openModal('打开工程', `<div class="flist">${rows}</div>
    <div class="sect">或者输入工程目录</div>
    <div class="row"><input type="text" id="oPath" placeholder="/home/user/Quiddre Projects/xxx"></div>`, [
    { t: '取消', cls: 'btn ghost' },
    { t: '打开', cls: 'btn gold', fn: async () => {
        const p = $('#oPath').value.trim();
        if (!p) return toast('输入工程目录');
        const r = await api('/api/open', { dir: p });
        applyState(r); S.selId = null; S.t = 0; invalidatePreview();
      } }
  ]);
  $$('#mBody .fitem').forEach(it => it.onclick = async () => {
    const r = await api('/api/open', { dir: it.dataset.path });
    applyState(r); S.selId = null; S.t = 0; invalidatePreview(); closeModal();
  });
};

$('#btnCanvas').onclick = () => {
  if (!S.tl) return;
  const inSub = !!(S.seqInfo && S.seqInfo.currentTimelineId && S.seqInfo.currentTimelineId !== 'timeline-01');
  openModal(inSub ? '子画布比例' : '画布比例', `<div class="chiprow" id="cRatio">
      ${[['1920x1080','16:9'],['1080x1920','9:16'],['1080x1350','4:5'],['1080x1080','1:1'],['1440x1080','4:3'],['1080x1920','抖音竖屏']]
        .map(([r, n], i) => `<div class="chip ${S.tl.width+'x'+S.tl.height === r && i < 5 ? 'on' : ''}" data-r="${r}">${n}</div>`).join('')}
    </div>
    <div class="row"><label>宽</label><input type="number" id="cW" value="${S.tl.width}"></div>
    <div class="row"><label>高</label><input type="number" id="cH" value="${S.tl.height}"></div>
    <div style="color:var(--dim);font-size:12px">${inSub
        ? '这是这条复合片段自己的画布：主时间线里它会按等比缩放居中，工程画布不受影响。'
        : '改画布不会重新裁切素材，只是换输出尺寸。'}</div>`, [
    { t: '取消', cls: 'btn ghost' },
    { t: '应用', cls: 'btn gold', fn: async () => {
        const w = +$('#cW').value, h = +$('#cH').value;
        const r = await api('/api/canvas', { width: w, height: h });
        applyState(r); invalidatePreview();
      } }
  ]);
  $$('#cRatio .chip').forEach(c => c.onclick = () => {
    $$('#cRatio .chip').forEach(x => x.classList.remove('on')); c.classList.add('on');
    const [w, h] = c.dataset.r.split('x'); $('#cW').value = w; $('#cH').value = h;
  });
};

$('#btnExport').onclick = () => {
  const fps0 = S.tl.fps || 30;
  openModal('导出', `
    <div class="row"><label>画布</label><input type="text" value="${S.tl.width}×${S.tl.height} · ${tlLen().toFixed(2)}s" readonly style="flex:1"></div>
    <div class="row"><label>格式</label><select id="eFmt"><option value="mp4">MP4（H.264）</option><option value="gif">GIF 动图</option></select></div>
    <div class="row"><label>帧率</label><input type="number" id="eFps" value="${fps0}" min="12" max="120"></div>
    <div class="row"><label>码率</label><input type="text" id="eBr" placeholder="留空=自动，单位 kbps，如 8000"></div>
    <div class="row"><label>编码速度</label><select id="ePreset">
      <option value="">默认</option><option value="ultrafast">最快，体积大</option>
      <option value="fast">快</option><option value="medium">均衡</option><option value="slow">慢，体积小</option>
    </select></div>
    <div class="row"><label>硬件编码</label><select id="eHw"><option value="">不用（软编 libx264）</option></select></div>
    <div class="chiprow" style="margin-top:2px">
      <div class="chip on" id="eLoud" title="把整体响度对齐到短视频平台常用的 -14 LUFS，上传后不会被压得忽大忽小">响度对齐 −14 LUFS</div>
    </div>
    <div class="sect">一次出多画幅（勾上就按顺序各出一条）</div>
    <div class="chiprow" id="eRatios">
      <div class="chip" data-r="9:16">9:16 竖</div>
      <div class="chip" data-r="16:9">16:9 横</div>
      <div class="chip" data-r="1:1">1:1 方</div>
      <div class="chip" data-r="4:5">4:5 竖</div>
    </div>
    <div class="sect">输出路径（留空＝工程 export 目录）</div>
    <div class="row"><input type="text" id="eOut" placeholder="例：D:\\视频\\成片.mp4（多画幅留空即可）"></div>
    <div class="bar" id="eBar" style="display:none"><i></i></div>
    <div id="eMsg" style="color:var(--dim);font-size:12px;min-height:18px;word-break:break-all"></div>
  `, [
    { t: '关闭', cls: 'btn ghost' },
    { t: '批量出片…', cls: 'btn ghost' },
    { t: '开始导出', cls: 'btn gold', id: 'eGo' }
  ]);
  $$('#eRatios .chip').forEach(ch => ch.onclick = () => ch.classList.toggle('on'));
  $('#eLoud').onclick = () => $('#eLoud').classList.toggle('on');
  $$('#mFooter .btn')[1].onclick = () => batchDialog();

  // 硬件编码只列出这台机器真能编的，探测要试编两帧，放到后台做，探测完再填进去
  api('/api/hw').then(h => {
    const sel = $('#eHw'); if (!sel) return;
    (h.list || []).forEach(k => {
      const o = document.createElement('option');
      o.value = k;
      o.textContent = k === 'nv' ? 'NVIDIA NVENC（快很多）' : (k === 'qsv' ? 'Intel QuickSync（快很多）' : 'AMD AMF（快很多）');
      sel.appendChild(o);
    });
  }).catch(() => { });

  $('#eGo').onclick = async () => {
    const go = $('#eGo'); go.disabled = true;
    const bar = $('#eBar'), msg = $('#eMsg');
    bar.style.display = 'block';
    const fps = +$('#eFps').value || 0;
    const br = Math.round(+$('#eBr').value || 0);
    const preset = $('#ePreset').value;
    const gif = $('#eFmt').value === 'gif';
    const loudnorm = $('#eLoud').classList.contains('on');
    const hw = $('#eHw').value || '';
    const ratios = $$('#eRatios .chip.on').map(x => x.dataset.r);
    const out = $('#eOut').value.trim();
    try {
      if (ratios.length) {
        const r = await api('/api/render/multi', { ratios, bitrate: br, preset, fps, dir: (out && !/\.[a-z0-9]{2,5}$/i.test(out)) ? out : undefined });
        msg.textContent = `共 ${r.count} 条，排队中…`;
        const job = await pollJob(r.jobId, p => {
          bar.firstElementChild.style.width = p + '%';
          msg.textContent = `多画幅导出 ${Math.round(p)}%（${r.count} 条）`;
        });
        if (job.files && job.files.length) {
          msg.innerHTML = job.files.map(f => `<a href="/api/file?path=${encodeURIComponent(f)}" download style="color:var(--gold)">${esc(f.split(/[\\/]/).pop())}</a>`).join('<br>');
        } else {
          msg.textContent = '失败：' + (job.detail || job.error || '没有成品');
        }
        renderTL();
      } else {
        const r = await api('/api/render', { out: out || undefined, fps, bitrate: br, preset, gif, loudnorm, hw });
        const job = await pollJob(r.jobId, p => { bar.firstElementChild.style.width = p + '%'; msg.textContent = '导出中 ' + Math.round(p) + '%'; });
        if (job.state === 'done') {
          msg.innerHTML = `完成：<a href="/api/file?path=${encodeURIComponent(job.file)}" download style="color:var(--gold)">下载 ${esc((job.file || '').split(/[\\/]/).pop())}</a>（${(job.elapsed || 0).toFixed(1)}s）`;
        } else {
          msg.textContent = '失败：' + (job.error || '未知错误');
        }
      }
    } catch (e) { msg.textContent = '失败：' + e.message; }
    go.disabled = false;
  };
};

/* 批量出片：一个工程当模板，一份表格出多条成片 */
function batchDialog() {
  openModal('批量出片', `
    <div style="color:var(--dim);font-size:12px;margin-bottom:8px">
      工程当模板。文字里写 <b>{{标题}}</b> 这种占位符，下面每行数据出一条片。每条都会自动清掉重新排，原工程文字最后会还原。
    </div>
    <div class="row"><label>文件名前缀</label><input type="text" id="bPre" placeholder="如 上新，可留空"></div>
    <div class="sect">数据（第一行表头，逗号或 Tab 分隔）</div>
    <textarea id="bRows" rows="10" placeholder="标题,价格&#10;古法红糖,19.9&#10;手工皂,9.9"></textarea>
    <div class="row"><label>码率</label><input type="text" id="bBr" placeholder="留空=自动，kbps"></div>
    <div class="bar" id="bBar" style="display:none"><i></i></div>
    <div id="bMsg" style="color:var(--dim);font-size:12px;min-height:18px;word-break:break-all"></div>
  `, [
    { t: '关闭', cls: 'btn ghost' },
    { t: '开始批量', cls: 'btn gold', id: 'bGo' }
  ]);
  $('#bGo').onclick = async () => {
    const text = $('#bRows').value.trim();
    if (!text) return toast('先粘数据');
    const lines = text.split(/\r?\n/).filter(l => l.trim());
    const sep = lines[0].indexOf('\t') >= 0 ? '\t' : /[,，]/;
    const head = lines[0].split(sep).map(s => s.trim());
    const rows = lines.slice(1).map(l => {
      const v = l.split(sep), o = {};
      head.forEach((h, i) => o[h] = (v[i] || '').trim());
      return o;
    }).filter(o => Object.values(o).some(Boolean));
    if (!rows.length) return toast('只有表头，没有数据行');
    $('#bGo').disabled = true; $('#bBar').style.display = 'block';
    try {
      const r = await api('/api/batch/render', { rows, prefix: $('#bPre').value.trim(), bitrate: Math.round(+$('#bBr').value || 0) });
      const job = await pollJob(r.jobId, p => {
        $('#bBar > i').style.width = p + '%';
        $('#bMsg').textContent = `进行中 ${Math.round(p)}%（共 ${r.count} 条）`;
      });
      const got = (job.files || []).length;
      $('#bMsg').innerHTML = `完成 ${got} / ${r.count} 条，存在<br>${esc(r.dir)}` + (job.detail ? '<br><span style="color:#e06">' + esc(job.detail) + '</span>' : '');
      toast('批量完成');
      renderTL(); renderProps();
    } catch (e) { $('#bMsg').textContent = '失败：' + e.message; }
    $('#bGo').disabled = false;
  };
}
const escapeHtml = esc;

/* ───────── 素材导入（文件浏览器） ───────── */
$('#btnAddMat').onclick = () => $('#dropZone').click();
$('#dropZone').onclick = () => browseFiles();

async function browseFiles(startDir) {
  let dir = startDir || '';
  openModal('添加素材', `<div class="crumb"><button class="btn ghost" id="bUp" style="flex:0 0 auto;padding:4px 10px">↑ 上级</button><div class="path" id="bPath">…</div></div>
    <div class="flist" id="bList"></div>
    <div style="color:var(--dim);font-size:12px;margin-top:8px">点文件名选中，可多选；目录点一下进入。</div>`, [
    { t: '取消', cls: 'btn ghost' },
    { t: '导入选中', cls: 'btn gold', id: 'bGo' }
  ]);
  const selPaths = new Set();
  async function load(d) {
    try {
      const r = await api('/api/browse?dir=' + encodeURIComponent(d || ''));
      dir = r.dir;
      $('#bPath').textContent = dir;
      $('#bList').innerHTML = r.items.map((it, i) => `<div class="fitem" data-i="${i}" data-dir="${it.dir}" data-path="${esc(it.path)}">
        <span class="ic">${it.dir ? '▸' : '▤'}</span><span class="nm">${esc(it.name)}</span>
        <span class="sz">${it.dir ? '' : (it.size / 1048576).toFixed(1) + 'MB'}</span></div>`).join('') || '<div class="empty-tip">这里没有可导入的文件</div>';
      $$('#bList .fitem').forEach(el => {
        el.onclick = () => {
          if (el.dataset.dir === 'true') { load(el.dataset.path); return; }
          const p = el.dataset.path;
          if (selPaths.has(p)) { selPaths.delete(p); el.classList.remove('sel'); } else { selPaths.add(p); el.classList.add('sel'); }
        };
      });
    } catch (e) { toast(e.message); }
  }
  $('#bUp').onclick = () => { const up = dir.replace(/\/[^/]+\/?$/, ''); load(up || '/'); };
  $('#bGo').onclick = async () => {
    if (!selPaths.size) return toast('先选文件');
    try {
      const r = await api('/api/import', { paths: [...selPaths] });
      await reload();
      closeModal();
      toast(`导入 ${r.added.length} 个素材` + (r.failed.length ? `，${r.failed.length} 个失败` : ''));
      if (S.mats.length === 1 && S.tl.tracks.every(t => t.clips.length === 0)) {
        // 空工程：按首个素材方向切画布
        const m = S.mats[0];
        if (m.width && m.height) {
          const vertical = m.height > m.width;
          const r2v = await api('/api/canvas', { width: vertical ? 1080 : 1920, height: vertical ? 1920 : 1080 });
          applyState(r2v);
        }
      }
    } catch (e) { toast(e.message); }
  };
  load(startDir || '/home/user');
}

/* 拖文件进窗口 → base64 上传 */
document.addEventListener('dragover', e => { e.preventDefault(); });
document.addEventListener('drop', async e => {
  e.preventDefault();
  const files = [...(e.dataTransfer?.files || [])];
  if (!files.length) return;
  if (files.length > 3) return toast('一次最多拖 3 个文件，大文件建议用「添加」选本地路径');
  for (const f of files) {
    if (f.size > 300 * 1024 * 1024) { toast(f.name + ' 太大（>300MB），请用「添加」按路径导入'); continue; }
    toast('上传 ' + f.name + '…', 6000);
    const b64 = await new Promise(res => { const fr = new FileReader(); fr.onload = () => res(fr.result); fr.readAsDataURL(f); });
    try { await api('/api/upload', { name: f.name, data: b64 }); } catch (err) { toast(err.message); }
  }
  await reload();
  toast('上传完成');
});

/* ───────── 弹窗 ───────── */
function openModal(title, bodyHTML, buttons) {
  $('#mTitle').textContent = title;
  $('#mBody').innerHTML = bodyHTML;
  $('#mFooter').innerHTML = '';
  (buttons || []).forEach(b => {
    const el = document.createElement('button');
    el.className = b.cls || 'btn';
    el.textContent = b.t;
    if (b.id) el.id = b.id;
    el.onclick = async () => { if (b.fn) { try { await b.fn(); } catch (e) { toast(e.message); } } closeModal(); };
    $('#mFooter').appendChild(el);
  });
  $('#mask').classList.add('on');
}
function closeModal() { $('#mask').classList.remove('on'); }
$('#mClose').onclick = closeModal;
$('#mask').onclick = e => { if (e.target.id === 'mask') closeModal(); };

/* ───────── 属性页签 ───────── */
$$('.tabs button').forEach(b => b.onclick = () => {
  $$('.tabs button').forEach(x => x.classList.remove('on'));
  b.classList.add('on');
  $$('.pane').forEach(p => p.classList.remove('on'));
  $('#pane-' + b.dataset.pane).classList.add('on');
});

/* ───────── 快捷键 ───────── */
document.addEventListener('keydown', e => {
  if (e.target.matches('input,textarea')) return;
  if (e.code === 'Space') { e.preventDefault(); togglePlay(); }
  if (e.key === 'Delete' || e.key === 'Backspace') { e.preventDefault(); $('#btnDel').click(); }
  if (e.ctrlKey && e.key === 's') { e.preventDefault(); $('#btnSave').click(); }
  if (e.key === 'ArrowLeft') seekTo(S.t - (e.shiftKey ? 1 : 0.1));
  if (e.key === 'ArrowRight') seekTo(S.t + (e.shiftKey ? 1 : 0.1));
});

/* ───────── 自适应 ───────── */
function fitStage() {
  const box = $('#stageBox');
  const wrap = $('#stageWrap');
  if (!S.tl) return;
  const aw = wrap.clientWidth - 32, ah = wrap.clientHeight - 32;
  const ar = S.tl.width / S.tl.height;
  let w = aw, h = w / ar;
  if (h > ah) { h = ah; w = h * ar; }
  box.style.width = Math.floor(w) + 'px';
  box.style.height = Math.floor(h) + 'px';
}
window.addEventListener('resize', () => { fitStage(); renderTL(); });

/* ───────── 启动 ───────── */
(async function boot() {
  await reload();
  fitStage();
  fitTimeline();
  // 支持 ?sel=片段id&pane=fx 直接定位，方便截图和排错
  const q = new URLSearchParams(location.search);
  if (q.get('sel')) { S.selId = q.get('sel'); renderProps(); }
  if (q.get('pane')) {
    const btn = $(`.tabs button[data-pane="${q.get('pane')}"]`);
    if (btn) btn.click();
  }
  if (q.get('modal') === 'export') $('#btnExport').click();
  if (S.tl && S.tl.tracks.reduce((n, t) => n + t.clips.length, 0) > 0) showStill();
})();
