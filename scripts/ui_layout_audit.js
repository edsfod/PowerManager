/* Shared geometry, layout-stability, toast-occlusion & semantic-color auditor for PowerManager.UI.
 * Kept strictly outside src/PowerManager.UI/web/ so production binaries contain zero test code.
 * Injected at test time by both scripts/verify_ui_layout.py (Edge CDP) and PowerManager.UI.exe --smoke-test.
 */
window.__pmAuditLayout = function pmAuditLayout(opts) {
  const options = opts || {};
  const violations = [];

  function isShown(el) {
    if (!el || !el.isConnected) return false;
    let cur = el;
    while (cur && cur.nodeType === 1) {
      const cs = getComputedStyle(cur);
      if (cs.display === 'none' || cs.visibility === 'hidden') return false;
      cur = cur.parentElement;
    }
    if (el.id === 'note' && !el.textContent.trim()) return false;
    return true;
  }

  function tagOf(el) {
    if (!el) return '?';
    if (el.id) return '#' + el.id;
    const cls = typeof el.className === 'string'
      ? el.className.trim().split(/\s+/).filter(Boolean).slice(0, 2).join('.')
      : '';
    return cls ? `${el.tagName.toLowerCase()}.${cls}` : el.tagName.toLowerCase();
  }

  function intersectArea(a, b) {
    const x = Math.max(0, Math.min(a.right, b.right) - Math.max(a.left, b.left));
    const y = Math.max(0, Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top));
    return x * y;
  }

  const root = document.documentElement;
  const main = document.querySelector('main');
  const batteryCard = document.querySelector('.battery-card');
  const modeCard = document.getElementById('mode-card');
  const toggle = document.getElementById('rules-toggle');
  const meter = document.querySelector('.meter');

  const vpW = root.clientWidth;
  const vpH = root.clientHeight;
  const rootScrollW = root.scrollWidth;
  const rootScrollH = root.scrollHeight;
  const mainRect = main ? main.getBoundingClientRect() : null;
  const batRect = batteryCard ? batteryCard.getBoundingClientRect() : null;
  const meterRect = meter ? meter.getBoundingClientRect() : null;
  const bottomGap = batRect ? Math.round(vpH - batRect.bottom) : -999;

  // 1. Expected exact viewport check (optional)
  if (options.expectedWidth && Math.abs(vpW - options.expectedWidth) > 2) {
    violations.push(`VIEWPORT_W(actual=${vpW}, expected=${options.expectedWidth})`);
  }
  if (options.expectedHeight && Math.abs(vpH - options.expectedHeight) > 2) {
    violations.push(`VIEWPORT_H(actual=${vpH}, expected=${options.expectedHeight})`);
  }

  // 2. Root & main scroll invariants (zero scrollbars)
  if (rootScrollH > vpH + 1) {
    violations.push(`ROOT_OVERFLOW_Y(scroll=${rootScrollH} > client=${vpH})`);
  }
  if (rootScrollW > vpW + 1) {
    violations.push(`ROOT_OVERFLOW_X(scroll=${rootScrollW} > client=${vpW})`);
  }
  if (main && main.scrollHeight > main.clientHeight + 1) {
    violations.push(`MAIN_OVERFLOW_Y(scroll=${main.scrollHeight} > client=${main.clientHeight})`);
  }
  if (main && main.scrollWidth > main.clientWidth + 1) {
    violations.push(`MAIN_OVERFLOW_X(scroll=${main.scrollWidth} > client=${main.clientWidth})`);
  }

  // 3. Full-height bottom fill (both outer card AND inner content must reach bottom with no dead empty tail)
  const maxGap = options.maxBottomGap ?? 32;
  if (bottomGap < -1) {
    violations.push(`BATTERY_CLIPPED_BOTTOM(bottom=${Math.round(batRect.bottom)} > vpH=${vpH})`);
  } else if (bottomGap > maxGap) {
    violations.push(`BOTTOM_GAP(${bottomGap}px > ${maxGap}px)`);
  }
  const boostFoot = document.getElementById('boost-foot');
  const cardInnerTailGap = (batRect && isShown(boostFoot))
    ? Math.round(batRect.bottom - boostFoot.getBoundingClientRect().bottom)
    : 0;
  if (cardInnerTailGap > 34) {
    violations.push(`CARD_BOTTOM_DEAD_SPACE(tail=${cardInnerTailGap}px > 34px)`);
  }

  // 4. Container internal overflow & direct-child containment (defeats min-height:0 illusions)
  const containerSelectors = [
    'main',
    '#mode-card',
    '.mode-layout',
    '#runbar',
    '#forced-sleep-bar',
    '.battery-card',
    '.battery-top',
    '#boost-section',
    '#boost-status',
    '#boost-fields',
    '#boost-foot'
  ];
  for (const sel of containerSelectors) {
    const el = document.querySelector(sel);
    if (!isShown(el)) continue;
    if (el.scrollHeight > el.clientHeight + 2) {
      violations.push(`CONTAINER_OVERFLOW_Y(${sel}: scroll=${el.scrollHeight} > client=${el.clientHeight})`);
    }
    if (el.scrollWidth > el.clientWidth + 2) {
      violations.push(`CONTAINER_OVERFLOW_X(${sel}: scroll=${el.scrollWidth} > client=${el.clientWidth})`);
    }
    const pRect = el.getBoundingClientRect();
    for (const child of el.children) {
      if (!isShown(child) || child.classList.contains('read-tip') || child.classList.contains('toast')) continue;
      const cRect = child.getBoundingClientRect();
      if (cRect.bottom > pRect.bottom + 2) {
        violations.push(`CHILD_SPILL_BOTTOM(${tagOf(child)} bottom=${Math.round(cRect.bottom)} > ${sel} bottom=${Math.round(pRect.bottom)})`);
      }
      if (cRect.top < pRect.top - 2) {
        violations.push(`CHILD_SPILL_TOP(${tagOf(child)} top=${Math.round(cRect.top)} < ${sel} top=${Math.round(pRect.top)})`);
      }
      if (cRect.right > pRect.right + 2) {
        violations.push(`CHILD_SPILL_RIGHT(${tagOf(child)} right=${Math.round(cRect.right)} > ${sel} right=${Math.round(pRect.right)})`);
      }
    }
  }

  // 5. Strict vertical non-overlap & internal whitespace-tearing guard across stacked chains
  const maxInternalGap = options.maxInternalGap ?? (vpH >= 860 ? 54 : 44);
  let maxObservedInternalGap = 0;

  function checkVerticalChain(label, elements, checkGapLimit) {
    const visible = elements.filter(isShown);
    for (let i = 1; i < visible.length; i++) {
      const prev = visible[i - 1];
      const curr = visible[i];
      const pr = prev.getBoundingClientRect();
      const cr = curr.getBoundingClientRect();
      if (pr.bottom > cr.top + 1.5) {
        violations.push(
          `VERTICAL_OVERLAP(${label}: ${tagOf(prev)} bottom=${Math.round(pr.bottom)} > ${tagOf(curr)} top=${Math.round(cr.top)})`
        );
      }
      if (checkGapLimit) {
        const gap = cr.top - pr.bottom;
        if (gap > maxObservedInternalGap) maxObservedInternalGap = gap;
        if (gap > maxInternalGap) {
          violations.push(
            `EXCESSIVE_VERTICAL_GAP(${label}: ${tagOf(prev)}->${tagOf(curr)} gap=${Math.round(gap)}px > ${maxInternalGap}px)`
          );
        }
      }
    }
  }

  if (main) checkVerticalChain('main', Array.from(main.children), false);
  if (modeCard) checkVerticalChain('#mode-card', Array.from(modeCard.children), false);
  const runbar = document.getElementById('runbar');
  if (isShown(runbar)) checkVerticalChain('#runbar', Array.from(runbar.children), false);
  if (batteryCard) checkVerticalChain('.battery-card', Array.from(batteryCard.children), true);

  const batteryTop = document.querySelector('.battery-top');
  if (isShown(batteryTop)) {
    const topKids = Array.from(batteryTop.children).filter(isShown);
    checkVerticalChain('battery-top', topKids, true);
    const meterGroup = batteryTop.querySelector('.meter-group');
    if (isShown(meterGroup)) checkVerticalChain('.meter-group', Array.from(meterGroup.children), false);
    const statsGroup = batteryTop.querySelector('.stats-group');
    if (isShown(statsGroup)) checkVerticalChain('.stats-group', Array.from(statsGroup.children), false);
    if (topKids.length > 0 && batteryCard) {
      const lastTop = topKids[topKids.length - 1];
      const nextSiblings = Array.from(batteryCard.children).slice(1).filter(isShown);
      if (nextSiblings.length > 0) {
        const lr = lastTop.getBoundingClientRect();
        const nr = nextSiblings[0].getBoundingClientRect();
        if (lr.bottom > nr.top + 1.5) {
          violations.push(
            `CROSS_ZONE_OVERLAP(${tagOf(lastTop)} bottom=${Math.round(lr.bottom)} > ${tagOf(nextSiblings[0])} top=${Math.round(nr.top)})`
          );
        }
      }
    }
  }

  const boostSection = document.getElementById('boost-section');
  if (isShown(boostSection)) checkVerticalChain('#boost-section', Array.from(boostSection.children), true);
  const boostFields = document.getElementById('boost-fields');
  if (isShown(boostFields)) checkVerticalChain('#boost-fields', Array.from(boostFields.children), true);

  // 6. Pairwise non-overlap inside grids, tiles, chips, and expanded columns
  function checkPairwiseNoOverlap(label, nodeList) {
    const items = Array.from(nodeList).filter(isShown);
    const rects = items.map(el => ({ el, r: el.getBoundingClientRect() }));
    for (let i = 0; i < rects.length; i++) {
      for (let j = i + 1; j < rects.length; j++) {
        const area = intersectArea(rects[i].r, rects[j].r);
        if (area > 4) {
          violations.push(
            `SIBLING_OVERLAP(${label}: ${tagOf(rects[i].el)} & ${tagOf(rects[j].el)} area=${Math.round(area)})`
          );
        }
      }
    }
  }

  checkPairwiseNoOverlap('.tiles', document.querySelectorAll('.tiles > .tile'));
  checkPairwiseNoOverlap('.telemetry-stats', document.querySelectorAll('.telemetry-stats > .stat'));
  checkPairwiseNoOverlap('.pm-stats', document.querySelectorAll('.pm-stats > .stat'));
  document.querySelectorAll('.chips').forEach((grp, idx) => {
    if (isShown(grp)) checkPairwiseNoOverlap(`.chips[${idx}]`, grp.querySelectorAll('.chip'));
  });
  if (modeCard && modeCard.classList.contains('expanded')) {
    const ml = modeCard.querySelector('.mode-left');
    const rp = modeCard.querySelector('.rules-panel');
    if (isShown(ml) && isShown(rp)) {
      const mlr = ml.getBoundingClientRect();
      const rpr = rp.getBoundingClientRect();
      if (mlr.right > rpr.left + 1.5) {
        violations.push(`EXPANDED_COL_OVERLAP(.mode-left right=${Math.round(mlr.right)} > .rules-panel left=${Math.round(rpr.left)})`);
      }
    }
  }

  // 7. Minimum rendered dimensions & viewport bounds (catches squished 0px .meter or clipped controls)
  if (isShown(meter)) {
    if (meterRect.height < 5.5 || meterRect.width < 80) {
      violations.push(`SQUISHED_METER(w=${meterRect.width.toFixed(1)}, h=${meterRect.height.toFixed(1)})`);
    }
    const fill = document.getElementById('fill');
    if (fill && parseFloat(fill.style.width || '0') > 0) {
      const fr = fill.getBoundingClientRect();
      if (fr.height < 5.5) {
        violations.push(`SQUISHED_METER_FILL(h=${fr.height.toFixed(1)})`);
      }
    }
    const band = document.getElementById('band');
    if (band) {
      const br = band.getBoundingClientRect();
      if (br.height < 8 || br.width < 4) {
        violations.push(`SQUISHED_METER_BAND(w=${br.width.toFixed(1)}, h=${br.height.toFixed(1)})`);
      }
    }
  }

  const interactiveAndCards = document.querySelectorAll('.tile, .stat, button, input[type="range"]');
  for (const el of interactiveAndCards) {
    if (!isShown(el)) continue;
    const r = el.getBoundingClientRect();
    const isRange = el.tagName === 'INPUT' && el.type === 'range';
    const minH = isRange ? 10 : 16;
    const minW = isRange ? 40 : 18;
    if (r.width < minW || r.height < minH) {
      violations.push(`SQUISHED_CTRL(${tagOf(el)}: ${Math.round(r.width)}x${Math.round(r.height)})`);
    }
    if (r.left < -1.5 || r.top < -1.5 || r.right > vpW + 1.5 || r.bottom > vpH + 1.5) {
      violations.push(
        `OUT_OF_VIEWPORT(${tagOf(el)}: [${Math.round(r.left)},${Math.round(r.top)},${Math.round(r.right)},${Math.round(r.bottom)}] vs ${vpW}x${vpH})`
      );
    }
  }

  // 8. Toast non-occlusion guard: visible toast must never cover header items, cards, status text, or buttons
  const toastEl = document.getElementById('toast');
  if (toastEl && toastEl.classList.contains('show') && toastEl.textContent.trim()) {
    const tr = toastEl.getBoundingClientRect();
    if (tr.left < -1 || tr.top < -1 || tr.right > vpW + 1 || tr.bottom > vpH + 1) {
      violations.push(`TOAST_OUT_OF_VIEWPORT([${Math.round(tr.left)},${Math.round(tr.top)},${Math.round(tr.right)},${Math.round(tr.bottom)}])`);
    }
    const protectedTargets = document.querySelectorAll('header h1, #agent, .card, #bo-text, #boost-foot button');
    for (const el of protectedTargets) {
      if (!isShown(el)) continue;
      const area = intersectArea(tr, el.getBoundingClientRect());
      if (area > 4) {
        violations.push(`TOAST_OCCLUSION(${tagOf(el)} area=${Math.round(area)})`);
      }
    }
  }

  const pctEl = document.getElementById('pct');
  const telemetryEl = document.querySelector('.telemetry-stats');
  const pmEl = document.querySelector('.pm-stats');
  const bandEl = document.getElementById('band');
  const tNormal = document.getElementById('t-normal');
  const tRun = document.getElementById('t-run');
  const pmAc = document.getElementById('pm-ac');
  const goBtn = document.getElementById('b-go');
  const dangerBtn = document.getElementById('b-boost-cancel-yes');
  const forcedBar = document.getElementById('forced-sleep-bar');

  const uniqueViolations = Array.from(new Set(violations));

  return {
    ok: uniqueViolations.length === 0,
    viewport: { width: vpW, height: vpH },
    metrics: {
      rootScrollH,
      rootScrollW,
      mainScrollH: main ? main.scrollHeight : 0,
      mainClientH: main ? main.clientHeight : 0,
      mainW: mainRect ? Math.ceil(mainRect.width) : 0,
      batteryBottom: batRect ? Math.round(batRect.bottom) : 0,
      bottomGap,
      maxInternalGap: Math.round(maxObservedInternalGap),
      meterHeight: meterRect ? Number(meterRect.height.toFixed(1)) : 0,
      meterWidth: meterRect ? Number(meterRect.width.toFixed(1)) : 0,
      toggleVisible: toggle ? getComputedStyle(toggle).display !== 'none' : false,
      rulesExpanded: modeCard ? modeCard.classList.contains('expanded') : false,
      rootFontPx: Number(parseFloat(getComputedStyle(root).fontSize).toFixed(2)),
      anchors: {
        pctTop: pctEl ? Math.round(pctEl.getBoundingClientRect().top) : 0,
        meterTop: meterRect ? Math.round(meterRect.top) : 0,
        statsTop: telemetryEl ? Math.round(telemetryEl.getBoundingClientRect().top) : 0,
        pmTop: pmEl ? Math.round(pmEl.getBoundingClientRect().top) : 0,
        boostSectionTop: boostSection ? Math.round(boostSection.getBoundingClientRect().top) : 0
      },
      colors: {
        normalTileBorder: tNormal ? getComputedStyle(tNormal).borderTopColor : '',
        runTileBorder: tRun ? getComputedStyle(tRun).borderTopColor : '',
        bandBorder: bandEl ? getComputedStyle(bandEl).borderTopColor : '',
        pmAcBorder: pmAc ? getComputedStyle(pmAc).borderTopColor : '',
        goBtnBg: goBtn ? getComputedStyle(goBtn).backgroundColor : '',
        dangerBtnBg: dangerBtn ? getComputedStyle(dangerBtn).backgroundColor : '',
        forcedBarBorder: forcedBar ? getComputedStyle(forcedBar).borderTopColor : ''
      }
    },
    violations: uniqueViolations
  };
};
