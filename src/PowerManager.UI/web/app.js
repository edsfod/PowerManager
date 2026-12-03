const $ = id => document.getElementById(id);
let S = null;
const pick = { target: null, hold: null, maxh: null };
const RUN_HOUR_PRESETS = [2, 4, 8, 12, 24, 0];
const modeDraft = { target: null, hours: null };
let boostCancelPending = false;
let boostDraftDirty = false;

/* WebView2 JSON-RPC bridge with standalone browser Mock fallback */
const hasWebViewHost = !!(window.chrome && window.chrome.webview);
let rpcSeq = 1;
const rpcPending = new Map();

const mockHost = !hasWebViewHost && typeof window.createPowerManagerMockHost === 'function'
  ? window.createPowerManagerMockHost(() => refresh(), msg => toast(msg))
  : null;

function callHost(method, params) {
  if (!hasWebViewHost) {
    if (!mockHost) return Promise.reject(new Error('缺少 WebView2 宿主或 Mock 桥接'));
    return mockHost.call(method, params ?? {});
  }
  const id = rpcSeq++;
  return new Promise((resolve, reject) => {
    rpcPending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, method, params: params ?? {} });
  });
}

if (hasWebViewHost) {
  window.chrome.webview.addEventListener('message', ev => {
    const msg = ev.data;
    if (!msg) return;
    if (msg.event === 'focus' || msg.event === 'power_changed') {
      refresh();
      return;
    }
    if (msg.event === 'window_state') {
      const max = !!msg.maximized;
      document.documentElement.dataset.windowState = max ? 'maximized' : 'normal';
      syncExpandedByWidth();
      return;
    }
    if (msg.id != null && rpcPending.has(msg.id)) {
      const { resolve, reject } = rpcPending.get(msg.id);
      rpcPending.delete(msg.id);
      if (msg.error) reject(new Error(msg.error));
      else resolve(msg.result);
    }
  });
}

const api = {
  get_state: () => callHost('get_state'),
  set_mode: (mode, hours) => callHost('set_mode', { mode, hours }),
  boost: (target, hold, maxh) => callHost('boost', { target, hold, maxh }),
  cancel_boost: () => callHost('cancel_boost'),
  refresh_ec: () => callHost('refresh_ec'),
  open_data_dir: () => callHost('open_data_dir'),
  start_agent: () => callHost('start_agent'),
  set_expanded: expanded => callHost('set_expanded', { expanded }),
  close_window: () => callHost('close_window'),
  smoke_ready: () => callHost('smoke_ready'),
};

function toast(msg) {
  const t = $('toast'); t.textContent = msg; t.classList.add('show');
  clearTimeout(t._h); t._h = setTimeout(() => t.classList.remove('show'), 3500);
}

function chips(el, values, current, fmt, onPick) {
  el.innerHTML = '';
  for (const v of values) {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'chip num' + (v == current ? ' on' : '');
    b.textContent = fmt(v);
    b.onclick = () => onPick(v);
    el.appendChild(b);
  }
}

function formatLeftFromUtc(isoUtc) {
  const ms = Date.parse(isoUtc) - Date.now();
  if (Number.isNaN(ms) || ms <= 0) return '即将到期';
  const s = Math.floor(ms / 1000);
  return s >= 3600 ? `${Math.floor(s / 3600)} 小时 ${Math.floor((s % 3600) / 60)} 分` : `${Math.max(1, Math.floor(s / 60))} 分钟`;
}

function formatEndHmAfterHours(hours) {
  const d = new Date(Date.now() + hours * 3600 * 1000);
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

function activeBoostBaseline() {
  if (!S || !S.boost || !S.boost.active) return null;
  return {
    target: S.boost.target ?? S.boost_prefs.target,
    hold: S.boost.hold ?? S.boost_prefs.hold,
    maxh: S.boost.maxh ?? S.boost_prefs.maxh,
  };
}

function isBoostPickDifferentFromActive() {
  const base = activeBoostBaseline();
  if (!base) return false;
  return Number(pick.target) !== Number(base.target)
    || Number(pick.hold) !== Number(base.hold)
    || Math.abs(Number(pick.maxh) - Number(base.maxh)) > 1e-6;
}

function renderModeSection() {
  if (!S) return;
  const run = S.mode.mode === 'run';
  const draftForNewRun = !run && modeDraft.target === 'run';
  const draftForNormal = run && modeDraft.target === 'normal';
  const draftHours = modeDraft.target === 'run' && modeDraft.hours != null ? modeDraft.hours : S.mode.hours;
  const draftForEdit = run && modeDraft.target === 'run' && draftHours !== S.mode.hours;
  const showRunbar = run || draftForNewRun;

  $('t-normal').classList.toggle('on', !run && !draftForNewRun);
  $('t-normal').classList.toggle('draft', draftForNormal);
  $('t-normal').setAttribute('aria-checked', String((!run && !draftForNewRun) || draftForNormal));
  $('normal-draft-badge').classList.toggle('hidden', !draftForNormal);

  $('t-run').classList.toggle('on', run && !draftForNormal);
  $('t-run').classList.toggle('draft', draftForNewRun);
  $('t-run').setAttribute('aria-checked', String((run && !draftForNormal) || draftForNewRun));
  $('run-draft-badge').classList.toggle('hidden', !draftForNewRun);

  const runbar = $('runbar');
  runbar.classList.toggle('hidden', !showRunbar);
  runbar.classList.toggle('draft', draftForNewRun || draftForEdit);
  runbar.classList.toggle('draft-normal', draftForNormal);
  $('runbar-ctrl').classList.toggle('hidden', draftForNormal);
  $('forced-sleep-bar').classList.toggle('hidden', !S.forced_sleep);

  const confirmBtn = $('b-run-confirm');
  confirmBtn.classList.toggle('btn-normal', draftForNormal);
  confirmBtn.classList.toggle('btn-run', !draftForNormal);

  if (showRunbar) {
    const isIndefinite = draftHours === 0;
    const activeIndefinite = run && !S.mode.run_until_utc;
    const endPreview = isIndefinite ? null : formatEndHmAfterHours(draftHours);
    if (draftForNormal) {
      const curText = activeIndefinite
        ? '当前保持运行'
        : `当前剩余 ${S.mode.run_until_utc ? formatLeftFromUtc(S.mode.run_until_utc) : S.mode.left} 的保持运行`;
      $('run-left').textContent = `待确认：切回普通模式（将结束${curText}）`;
      confirmBtn.textContent = '确认切回';
      $('run-actions').classList.remove('hidden');
    } else if (draftForNewRun) {
      $('run-left').textContent = isIndefinite
        ? '待确认：保持运行，直到手动改回'
        : `待确认：保持运行 ${draftHours} 小时（预计 ${endPreview} 回到普通）`;
      confirmBtn.textContent = '确认';
      $('run-actions').classList.remove('hidden');
    } else if (draftForEdit) {
      const curText = activeIndefinite
        ? '保持运行中'
        : `还剩 ${S.mode.run_until_utc ? formatLeftFromUtc(S.mode.run_until_utc) : S.mode.left}`;
      $('run-left').textContent = isIndefinite
        ? `${curText}（待确认：改为直到手动改回）`
        : `${curText}（待确认：改为 ${draftHours} 小时，约 ${endPreview} 回到普通）`;
      confirmBtn.textContent = '确认';
      $('run-actions').classList.remove('hidden');
    } else {
      if (activeIndefinite) {
        $('run-left').textContent = '保持运行中，直到手动改回';
      } else {
        const leftText = S.mode.run_until_utc ? formatLeftFromUtc(S.mode.run_until_utc) : S.mode.left;
        $('run-left').textContent = `还剩 ${leftText}，${S.mode.until} 回到普通`;
      }
      $('run-actions').classList.add('hidden');
    }

    if (!draftForNormal) {
      const r = $('r-hours');
      const sliderRow = r.closest('.slider-row');
      if (sliderRow) sliderRow.classList.toggle('muted-slider', isIndefinite);
      if (!isIndefinite && Number(r.value) !== draftHours) r.value = draftHours;
      $('v-hours').textContent = isIndefinite ? '直到手动改回' : `${draftHours} 小时`;
      chips($('hours'), RUN_HOUR_PRESETS, draftHours, v => (v === 0 ? '直到手动改回' : `${v} 小时`), v => {
        modeDraft.target = 'run';
        modeDraft.hours = v;
        renderModeSection();
      });
    }
  }

  const showRunRules = (run && !draftForNormal) || draftForNewRun;
  const R = showRunRules
    ? [['插电', '15 分钟关屏，不睡；合盖继续跑'], ['用电池', '5 分钟关屏，30 分钟没人操作才睡；电池到 40 °C 提前睡'],
       ['睡不下去', '2 分钟后休眠（后台忙时只能休眠）']]
    : [['合盖', '1 分钟后睡'], ['插电', '15 分钟关屏，1 小时睡'], ['用电池', '5 分钟关屏，15 分钟睡'],
       ['睡不下去', '2 分钟后休眠（后台忙时只能休眠）']];
  R.push(['电源模式', '插电 最佳性能；用电池 ≥ 50% 平衡、< 50% 最佳能效'],
         ['电源键', '不起作用（睡着时按会唤醒）']);
  $('rules').innerHTML = R.map(([k, v]) => `<dt>${k}</dt><dd>${v}</dd>`).join('');
}

function renderBoostSection() {
  if (!S) return;
  const bo = S.boost;
  const b = S.battery;
  const active = !!bo.active;

  const section = $('boost-section');
  section.classList.toggle('active', active);

  $('boost-head-idle').classList.toggle('hidden', active);
  $('boost-status').classList.toggle('hidden', !active);

  if (active) {
    $('bo-title').textContent = `目标 ${bo.target}%`;
    $('bo-deadline').textContent = bo.deadline ? `最迟 ${bo.deadline} 回落` : '';
    if (bo.held != null) {
      $('bo-bar').style.width = Math.min(100, 100 * bo.held / Math.max(1, bo.hold)) + '%';
      $('bo-text').textContent = `已充到，插电保持 ${bo.held}/${bo.hold} 分钟；拔电自动回到 75%–80%`;
    } else {
      const pctNum = Math.max(0, b.pct ?? 0);
      $('bo-bar').style.width = Math.min(100, Math.round(100 * pctNum / Math.max(1, bo.target))) + '%';
      $('bo-text').textContent = b.ac === false
        ? `已拔电（${b.pct ?? '–'}%），拔电满 10 分钟将自动回到 75%–80%`
        : `正在充（${b.pct ?? '–'}%），充到后插电保持 ${bo.hold} 分钟；拔电自动回到 75%–80%`;
    }
  } else {
    boostCancelPending = false;
    boostDraftDirty = false;
  }

  const dirty = active && isBoostPickDifferentFromActive();
  boostDraftDirty = dirty;
  section.classList.toggle('draft', dirty);
  $('boost-draft-badge').classList.toggle('hidden', !dirty);

  $('boost-actions-idle').classList.toggle('hidden', active);
  $('boost-actions-active').classList.toggle('hidden', !active || boostCancelPending);
  $('boost-cancel-confirm').classList.toggle('hidden', !active || !boostCancelPending);

  const hint = $('boost-foot-hint');
  hint.classList.toggle('boost-foot-warn', active && boostCancelPending);

  if (!active) {
    hint.textContent = '拔电出门也会回到 75%–80%';
  } else if (boostCancelPending) {
    hint.textContent = '确认结束冲高并立即回到 75%–80%？';
  } else if (dirty) {
    hint.textContent = `待确认：覆盖为 ${pick.target}% · 保持 ${pick.hold} 分钟 · 最长 ${pick.maxh} 小时`;
  } else {
    hint.textContent = '拖动滑条可调整参数 · 拔电自动回到 75%–80%';
  }

  $('b-boost-cancel').classList.toggle('hidden', dirty);
  $('b-boost-discard').classList.toggle('hidden', !dirty);
  const updateBtn = $('b-boost-update');
  updateBtn.disabled = !dirty;
  updateBtn.textContent = dirty ? '确认调整' : '调整冲高';

  renderBoostControls();
}

function updateLiveCountdowns() {
  if (!S || document.hidden) return;
  if (S.mode.mode === 'run' && S.mode.run_until_utc) {
    renderModeSection();
  }
  if (S.boost.active && S.boost.full_since_utc) {
    const held = Math.max(0, Math.floor((Date.now() - Date.parse(S.boost.full_since_utc)) / 60000));
    $('bo-bar').style.width = Math.min(100, 100 * held / Math.max(1, S.boost.hold)) + '%';
    $('bo-text').textContent = `已充到，插电保持 ${held}/${S.boost.hold} 分钟；拔电自动回到 75%–80%`;
  }
}

function render(s) {
  const prevActive = !!(S && S.boost && S.boost.active);
  const prevTarget = S?.boost?.target;
  const prevHold = S?.boost?.hold;
  const prevMaxh = S?.boost?.maxh;
  S = s;

  // agent
  $('agent').classList.toggle('off', !s.agent);
  const drySuffix = s.dry_run ? ' (dry-run)' : '';
  $('agent-text').textContent = (s.agent ? '常驻运行中' : s.agent_busy ? '常驻响应超时' : '未连接常驻') + drySuffix;
  $('agent-start').classList.toggle('hidden', s.agent || s.agent_busy || s.dry_run);

  // mode
  renderModeSection();

  // battery
  const b = s.battery;
  $('pct').innerHTML = b.pct == null ? '–' : `${b.pct}<small>%</small>`;
  $('flow').textContent = b.flow;
  $('read-at').textContent = b.read_at ? `上次更新：${b.read_at}` : '';
  $('read-at').classList.toggle('stale', b.read_age_min != null && b.read_age_min >= 30);
  $('read-wrap').classList.toggle('hidden', !b.read_at);
  const [lo, hi] = b.band;
  $('hw').textContent = b.hw
    ? (b.hw[0] == lo && b.hw[1] == hi ? `充电区间 ${lo}%–${hi}%` : `充电区间 ${b.hw[0]}%–${b.hw[1]}%（应为 ${lo}%–${hi}%，下次运行改回）`)
    : '充电区间还没读到';
  const fill = $('fill');
  fill.style.width = (b.pct ?? 0) + '%';
  fill.style.background = (b.pct ?? 0) >= 50 ? 'var(--green)' : (b.pct ?? 0) >= 20 ? 'var(--amber)' : 'var(--red)';
  const band = $('band');
  band.style.left = lo + '%';
  band.style.width = (hi - lo) + '%';
  band.classList.toggle('boosted', !!s.boost.active);
  $('band-label').textContent = `${lo}–${hi}%`;
  $('s-temp').textContent = b.temp != null ? `${b.temp.toFixed(1)} °C` : '–';
  $('s-power').textContent = b.system_w != null ? `${b.system_w} W` : '–';
  $('s-ma').textContent = b.charge_ma != null ? `${b.charge_ma} mA` : '–';
  $('s-hot').textContent = b.hottest != null ? `${Math.round(b.hottest)} °C` : '–';
  $('pm-ac-v').textContent = s.power_mode.ac;
  $('pm-dc-v').textContent = s.power_mode.dc;
  $('pm-ac').classList.toggle('on', !!b.ac);
  $('pm-dc').classList.toggle('on', !b.ac);
  const note = $('note');
  note.textContent = b.slow ? '充得慢：机器热或功耗高时 EC 会压低充电电流，凉下来自动放开' : (b.last || '');
  note.classList.toggle('warn', !!b.slow);

  // Sync boost controls cleanly without clobbering an active in-progress edit draft
  const bo = s.boost;
  if (bo.active) {
    const activeChanged = !prevActive
      || bo.target !== prevTarget
      || bo.hold !== prevHold
      || bo.maxh !== prevMaxh;
    if (activeChanged || !boostDraftDirty) {
      pick.target = bo.target ?? s.boost_prefs.target;
      pick.hold = bo.hold ?? s.boost_prefs.hold;
      pick.maxh = bo.maxh ?? s.boost_prefs.maxh;
      boostDraftDirty = false;
    }
  } else {
    boostCancelPending = false;
    boostDraftDirty = false;
    if (prevActive || pick.target == null) {
      pick.target = s.boost_prefs.target;
      pick.hold = s.boost_prefs.hold;
      pick.maxh = s.boost_prefs.maxh;
    }
  }

  renderBoostSection();
}

const BOOST_FIELDS = [
  { key: 'target', range: 'r-target', val: 'v-target', chips: 'b-target', presets: [85, 90, 95, 100], fmt: v => `${v}%` },
  { key: 'hold',   range: 'r-hold',   val: 'v-hold',   chips: 'b-hold',   presets: [30, 60, 120],     fmt: v => `${v} 分钟` },
  { key: 'maxh',   range: 'r-max',    val: 'v-max',    chips: 'b-max',    presets: [2, 4, 8],         fmt: v => `${v} 小时` },
];

function onBoostParamEdited(key, value) {
  pick[key] = value;
  if (S && S.boost && S.boost.active) {
    boostCancelPending = false;
  }
  renderBoostSection();
}

function renderBoostControls() {
  for (const f of BOOST_FIELDS) {
    const cur = pick[f.key];
    const r = $(f.range);
    if (cur != null && Number(r.value) !== cur) r.value = cur;
    $(f.val).textContent = cur != null ? f.fmt(cur) : '–';
    chips($(f.chips), f.presets, cur, f.fmt, v => onBoostParamEdited(f.key, v));
  }
}

for (const f of BOOST_FIELDS) {
  $(f.range).addEventListener('input', e => {
    onBoostParamEdited(f.key, Number(e.target.value));
  });
}

let firstLoaded = false;
let refreshSeq = 0;
async function refresh() {
  const seq = ++refreshSeq;
  try {
    const state = await api.get_state();
    if (seq < refreshSeq) return;
    if (!firstLoaded && state.rules_expanded) {
      setExpandedUI(true);
    }
    render(state);
    if (!firstLoaded) {
      firstLoaded = true;
      await api.smoke_ready();
    }
  } catch (err) {
    if (seq === refreshSeq) toast(err.message || '读取状态失败');
  }
}

async function setMode(mode, hours) {
  let ok = false;
  try {
    const r = await api.set_mode(mode, hours ?? S.mode.hours);
    ok = !!r.ok;
    if (!ok) toast(r.msg || '切换模式失败');
  } catch (err) {
    toast(err.message || '切换模式失败');
  }
  await refresh();
  return ok;
}

let animatingUntil = 0;
function setExpandedUI(on) {
  $('mode-card').classList.toggle('expanded', on);
  document.querySelector('main').classList.toggle('expanded', on);
}
$('rules-toggle').onclick = () => {
  const on = !$('mode-card').classList.contains('expanded');
  animatingUntil = Date.now() + 650;
  setExpandedUI(on);
  api.set_expanded(on).catch(() => {});
};
function syncExpandedByWidth() {
  if (Date.now() < animatingUntil) return;
  const max = document.documentElement.dataset.windowState === 'maximized';
  const wide = max || window.innerWidth >= 880;
  if (wide !== $('mode-card').classList.contains('expanded')) {
    setExpandedUI(wide);
  }
}
window.addEventListener('resize', syncExpandedByWidth);
$('t-normal').onclick = () => {
  if (!S) return;
  if (S.mode.mode === 'normal') {
    if (modeDraft.target !== null) {
      modeDraft.target = null;
      modeDraft.hours = null;
      renderModeSection();
    }
    return;
  }
  if (modeDraft.target !== 'normal') {
    modeDraft.target = 'normal';
    modeDraft.hours = null;
    renderModeSection();
  }
};
$('t-run').onclick = () => {
  if (!S) return;
  if (S.mode.mode === 'run') {
    if (modeDraft.target === 'normal') {
      modeDraft.target = null;
      modeDraft.hours = null;
      renderModeSection();
    }
    return;
  }
  if (modeDraft.target !== 'run') {
    modeDraft.target = 'run';
    modeDraft.hours = S.mode.hours ?? 12;
    renderModeSection();
  }
};
const onRunHoursSliderPick = e => {
  if (!S) return;
  modeDraft.target = 'run';
  modeDraft.hours = Number(e.target.value);
  renderModeSection();
};
$('r-hours').addEventListener('input', onRunHoursSliderPick);
$('r-hours').addEventListener('pointerdown', e => {
  if (!S) return;
  const curHours = modeDraft.target === 'run' && modeDraft.hours != null ? modeDraft.hours : S.mode.hours;
  if (curHours === 0) onRunHoursSliderPick(e);
});
$('b-run-cancel').onclick = () => {
  modeDraft.target = null;
  modeDraft.hours = null;
  renderModeSection();
};
$('b-run-confirm').onclick = async () => {
  if (!S) return;
  const btn = $('b-run-confirm');
  btn.disabled = true;
  try {
    const ok = modeDraft.target === 'normal'
      ? await setMode('normal')
      : await setMode('run', modeDraft.hours ?? S.mode.hours ?? 12);
    if (ok) {
      modeDraft.target = null;
      modeDraft.hours = null;
      renderModeSection();
    }
  } finally {
    btn.disabled = false;
  }
};
$('agent-start').onclick = async () => {
  try {
    const r = await api.start_agent();
    if (!r.ok) toast(r.msg || '启动失败');
  } catch (err) {
    toast(err.message || '启动失败');
  }
  await refresh();
};
$('b-refresh-ec').onclick = async () => {
  const btn = $('b-refresh-ec');
  btn.disabled = true; btn.textContent = '刷新中…';
  try {
    const r = await api.refresh_ec();
    toast(r.ok ? (r.msg || '已刷新 EC 读数') : (r.msg || '刷新失败'));
  } catch (err) {
    toast(err.message || '刷新失败');
  } finally {
    btn.disabled = false; btn.textContent = '刷新读数';
  }
  await refresh();
};
$('open-data-dir').onclick = async () => {
  try {
    const r = await api.open_data_dir();
    if (!r.ok) toast(r.msg || '无法打开目录');
  } catch (err) {
    toast(err.message || '无法打开目录');
  }
};
async function submitBoost(btn, idleLabel, successPrefix) {
  btn.disabled = true;
  btn.textContent = '正在写入 EC…';
  try {
    const r = await api.boost(pick.target, pick.hold, pick.maxh);
    toast(r.ok ? (r.msg || `${successPrefix} ${pick.target}%`) : (r.msg || '冲高设置失败'));
    if (r.ok) {
      boostDraftDirty = false;
      boostCancelPending = false;
    }
  } catch (err) {
    toast(err.message || '冲高设置失败');
  } finally {
    btn.disabled = false;
    btn.textContent = idleLabel;
  }
  await refresh();
}
$('b-go').onclick = () => submitBoost($('b-go'), '开始冲高', '已开始冲高到');
$('b-boost-update').onclick = () => {
  if (!isBoostPickDifferentFromActive()) return;
  return submitBoost($('b-boost-update'), '调整冲高', '已调整冲高到');
};
$('b-boost-discard').onclick = () => {
  const base = activeBoostBaseline();
  if (base) {
    pick.target = base.target;
    pick.hold = base.hold;
    pick.maxh = base.maxh;
  }
  boostDraftDirty = false;
  renderBoostSection();
};
$('b-boost-cancel').onclick = () => {
  boostCancelPending = true;
  renderBoostSection();
};
$('b-boost-cancel-no').onclick = () => {
  boostCancelPending = false;
  renderBoostSection();
};
$('b-boost-cancel-yes').onclick = async () => {
  const btn = $('b-boost-cancel-yes'); btn.disabled = true; btn.textContent = '正在回落…';
  try {
    const r = await api.cancel_boost();
    toast(r.ok ? (r.msg || '已结束冲高，回到 75%–80%') : (r.msg || '结束冲高失败'));
    if (r.ok) {
      boostCancelPending = false;
      boostDraftDirty = false;
    }
  } catch (err) {
    toast(err.message || '结束冲高失败');
  } finally {
    btn.disabled = false; btn.textContent = '确认结束';
    renderBoostSection();
  }
  await refresh();
};

window.addEventListener('keydown', e => {
  if (e.key === 'Escape') {
    e.preventDefault();
    api.close_window().catch(() => {});
  } else if (e.key === 'F5') {
    e.preventDefault();
    refresh();
  }
});

// 仅在窗口可见时本地重算剩余时间，零 IPC、零磁盘、零 EC 唤醒
setInterval(updateLiveCountdowns, 30000);

document.addEventListener('DOMContentLoaded', () => {
  if (mockHost) mockHost.initToolbar();
  syncExpandedByWidth();
  refresh();
});
window.addEventListener('focus', refresh);
document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
