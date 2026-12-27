/* Navigator Offline SVG Charting Helper (zero dependencies, auto light/dark theme) */
(function (global) {
  'use strict';

  const DARK_COLORS = ['#38BDF8', '#34D399', '#FBBF24', '#FB7185', '#A78BFA', '#22D3EE', '#FB923C'];
  const LIGHT_COLORS = ['#0284C7', '#059669', '#D97706', '#E11D48', '#7C3AED', '#0891B2', '#EA580C'];
  const SVG_NS = 'http://www.w3.org/2000/svg';

  function getPalette(cfg) {
    const isLight = (cfg && cfg.theme === 'light')
      || (!(cfg && cfg.theme === 'dark') && document.documentElement && document.documentElement.dataset.theme === 'light');
    if (isLight) {
      return {
        colors: LIGHT_COLORS,
        title: '#0F172A',
        grid: '#E2E8F0',
        tick: '#475569',
        axis: '#94A3B8',
        label: '#334155',
        dotStroke: '#FFFFFF',
        tipBg: '#FFFFFF',
        tipText: '#0F172A',
        tipBorder: '#CBD5E1',
        tipShadow: '0 4px 12px rgba(15,23,42,0.14)'
      };
    }
    return {
      colors: DARK_COLORS,
      title: '#F8FAFC',
      grid: '#1E293B',
      tick: '#94A3B8',
      axis: '#334155',
      label: '#CBD5E1',
      dotStroke: '#0B1220',
      tipBg: '#0F172A',
      tipText: '#F8FAFC',
      tipBorder: '#334155',
      tipShadow: '0 4px 12px rgba(0,0,0,0.45)'
    };
  }

  function el(tag, attrs, text) {
    const node = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const k in attrs) {
        if (Object.prototype.hasOwnProperty.call(attrs, k) && attrs[k] !== undefined && attrs[k] !== null) {
          node.setAttribute(k, String(attrs[k]));
        }
      }
    }
    if (text !== undefined && text !== null) {
      node.textContent = String(text);
    }
    return node;
  }

  function resolveContainer(target) {
    return typeof target === 'string' ? document.querySelector(target) : target;
  }

  function niceBounds(minVal, maxVal) {
    if (!isFinite(minVal) || !isFinite(maxVal)) return [0, 1];
    if (minVal === maxVal) {
      const pad = Math.abs(minVal) * 0.2 || 1;
      return [minVal - pad, maxVal + pad];
    }
    const pad = (maxVal - minVal) * 0.08;
    return [minVal - pad, maxVal + pad];
  }

  function fmtNum(v) {
    if (!isFinite(v)) return '';
    const abs = Math.abs(v);
    if (abs >= 1e6) return (v / 1e6).toFixed(1) + 'M';
    if (abs >= 1e3) return (v / 1e3).toFixed(1) + 'k';
    if (abs >= 100 || Number.isInteger(v)) return String(Math.round(v * 100) / 100);
    if (abs >= 1) return v.toFixed(2).replace(/\.?0+$/, '');
    return v.toPrecision(2);
  }

  function ensureTooltip(container, pal) {
    if (getComputedStyle(container).position === 'static') {
      container.style.position = 'relative';
    }
    let tip = container.querySelector('.nav-chart-tip');
    if (!tip) {
      tip = document.createElement('div');
      tip.className = 'nav-chart-tip';
      container.appendChild(tip);
    }
    tip.style.cssText = 'position:absolute;pointer-events:none;display:none;background:' + pal.tipBg + ';color:' + pal.tipText + ';border:1px solid ' + pal.tipBorder + ';border-radius:6px;padding:4px 8px;font-size:11.5px;box-shadow:' + pal.tipShadow + ';z-index:20;white-space:nowrap;';
    return tip;
  }

  function renderXYChart(target, cfg, isScatter) {
    const container = resolveContainer(target);
    if (!container) return null;
    container.innerHTML = '';

    const pal = getPalette(cfg);
    const width = Math.max(240, cfg.width || container.clientWidth || 420);
    const height = Math.max(160, cfg.height || 240);
    const pad = { top: cfg.title ? 30 : 16, right: 18, bottom: 34, left: 48 };
    const plotW = Math.max(80, width - pad.left - pad.right);
    const plotH = Math.max(60, height - pad.top - pad.bottom);

    const seriesList = Array.isArray(cfg.series) ? cfg.series : [{ name: cfg.label || 'Series', data: cfg.data || [] }];
    const normalized = seriesList.map(function (s, idx) {
      const pts = (s.data || []).map(function (pt, i) {
        if (typeof pt === 'number') return { x: i, y: pt };
        if (Array.isArray(pt)) return { x: Number(pt[0]), y: Number(pt[1]) };
        return { x: Number(pt.x), y: Number(pt.y), label: pt.label };
      }).filter(function (p) { return isFinite(p.x) && isFinite(p.y); });
      return { name: s.name || ('Series ' + (idx + 1)), color: s.color || pal.colors[idx % pal.colors.length], pts: pts };
    });

    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
    normalized.forEach(function (s) {
      s.pts.forEach(function (p) {
        if (p.x < minX) minX = p.x;
        if (p.x > maxX) maxX = p.x;
        if (p.y < minY) minY = p.y;
        if (p.y > maxY) maxY = p.y;
      });
    });

    const xBounds = cfg.xDomain ? cfg.xDomain : (minX === maxX ? [minX - 1, maxX + 1] : [minX, maxX]);
    const yBounds = cfg.yDomain ? cfg.yDomain : niceBounds(minY, maxY);

    function sx(x) { return pad.left + ((x - xBounds[0]) / (xBounds[1] - xBounds[0] || 1)) * plotW; }
    function sy(y) { return pad.top + plotH - ((y - yBounds[0]) / (yBounds[1] - yBounds[0] || 1)) * plotH; }

    const svg = el('svg', { viewBox: '0 0 ' + width + ' ' + height, width: '100%', height: height, style: 'display:block;overflow:visible;' });

    if (cfg.title) {
      svg.appendChild(el('text', { x: pad.left, y: 18, fill: pal.title, 'font-size': 13, 'font-weight': 600 }, cfg.title));
    }

    // Horizontal gridlines & Y ticks
    const yTicks = 4;
    for (let i = 0; i <= yTicks; i++) {
      const val = yBounds[0] + (yBounds[1] - yBounds[0]) * (i / yTicks);
      const y = sy(val);
      svg.appendChild(el('line', { x1: pad.left, y1: y, x2: pad.left + plotW, y2: y, stroke: pal.grid, 'stroke-width': 1 }));
      svg.appendChild(el('text', { x: pad.left - 8, y: y + 4, fill: pal.tick, 'font-size': 10.5, 'text-anchor': 'end' }, fmtNum(val)));
    }

    // Vertical gridlines & X ticks
    const xTicks = 4;
    for (let i = 0; i <= xTicks; i++) {
      const val = xBounds[0] + (xBounds[1] - xBounds[0]) * (i / xTicks);
      const x = sx(val);
      svg.appendChild(el('line', { x1: x, y1: pad.top, x2: x, y2: pad.top + plotH, stroke: pal.grid, 'stroke-width': 1 }));
      svg.appendChild(el('text', { x: x, y: pad.top + plotH + 16, fill: pal.tick, 'font-size': 10.5, 'text-anchor': 'middle' }, fmtNum(val)));
    }

    // Axes border
    svg.appendChild(el('line', { x1: pad.left, y1: pad.top + plotH, x2: pad.left + plotW, y2: pad.top + plotH, stroke: pal.axis, 'stroke-width': 1.2 }));
    svg.appendChild(el('line', { x1: pad.left, y1: pad.top, x2: pad.left, y2: pad.top + plotH, stroke: pal.axis, 'stroke-width': 1.2 }));

    const tip = ensureTooltip(container, pal);

    normalized.forEach(function (s) {
      if (!isScatter && s.pts.length > 1) {
        const d = s.pts.map(function (p, i) { return (i === 0 ? 'M' : 'L') + sx(p.x).toFixed(1) + ',' + sy(p.y).toFixed(1); }).join(' ');
        svg.appendChild(el('path', { d: d, fill: 'none', stroke: s.color, 'stroke-width': 2.2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }));
      }
      if (isScatter || s.pts.length <= 40) {
        s.pts.forEach(function (p) {
          const cx = sx(p.x), cy = sy(p.y);
          const dot = el('circle', { cx: cx, cy: cy, r: isScatter ? 4 : 3, fill: s.color, stroke: pal.dotStroke, 'stroke-width': 1.2, style: 'cursor:pointer;' });
          dot.addEventListener('mouseenter', function () {
            tip.textContent = (p.label ? p.label + ': ' : '') + s.name + ' (' + fmtNum(p.x) + ', ' + fmtNum(p.y) + ')';
            tip.style.display = 'block';
            tip.style.left = Math.min(width - 140, Math.max(4, cx + 8)) + 'px';
            tip.style.top = Math.max(4, cy - 28) + 'px';
          });
          dot.addEventListener('mouseleave', function () { tip.style.display = 'none'; });
          svg.appendChild(dot);
        });
      }
    });

    container.appendChild(svg);

    if (normalized.length > 1) {
      const legend = document.createElement('div');
      legend.style.cssText = 'display:flex;flex-wrap:wrap;gap:10px;margin-top:4px;font-size:11.5px;color:' + pal.label + ';padding-left:' + pad.left + 'px;';
      normalized.forEach(function (s) {
        const item = document.createElement('span');
        item.style.cssText = 'display:inline-flex;align-items:center;gap:5px;';
        const swatch = document.createElement('span');
        swatch.style.cssText = 'width:9px;height:9px;border-radius:50%;background:' + s.color + ';display:inline-block;';
        item.appendChild(swatch);
        item.appendChild(document.createTextNode(s.name));
        legend.appendChild(item);
      });
      container.appendChild(legend);
    }

    return svg;
  }

  function renderBarChart(target, cfg) {
    const container = resolveContainer(target);
    if (!container) return null;
    container.innerHTML = '';

    const pal = getPalette(cfg);
    const width = Math.max(240, cfg.width || container.clientWidth || 420);
    const height = Math.max(160, cfg.height || 240);
    const pad = { top: cfg.title ? 30 : 16, right: 16, bottom: 38, left: 48 };
    const plotW = Math.max(80, width - pad.left - pad.right);
    const plotH = Math.max(60, height - pad.top - pad.bottom);

    const items = (cfg.data || []).map(function (d, i) {
      if (typeof d === 'number') return { label: String(i + 1), value: d, color: pal.colors[i % pal.colors.length] };
      return { label: String(d.label ?? (i + 1)), value: Number(d.value ?? d.y ?? 0), color: d.color || pal.colors[i % pal.colors.length] };
    });

    const maxVal = Math.max(1, Math.max.apply(null, items.map(function (d) { return Math.max(0, d.value); }).concat([0])));
    const svg = el('svg', { viewBox: '0 0 ' + width + ' ' + height, width: '100%', height: height, style: 'display:block;overflow:visible;' });

    if (cfg.title) {
      svg.appendChild(el('text', { x: pad.left, y: 18, fill: pal.title, 'font-size': 13, 'font-weight': 600 }, cfg.title));
    }

    for (let i = 0; i <= 4; i++) {
      const val = (maxVal * i) / 4;
      const y = pad.top + plotH - (plotH * i) / 4;
      svg.appendChild(el('line', { x1: pad.left, y1: y, x2: pad.left + plotW, y2: y, stroke: pal.grid, 'stroke-width': 1 }));
      svg.appendChild(el('text', { x: pad.left - 8, y: y + 4, fill: pal.tick, 'font-size': 10.5, 'text-anchor': 'end' }, fmtNum(val)));
    }

    const tip = ensureTooltip(container, pal);
    const slotW = plotW / Math.max(1, items.length);
    const barW = Math.max(8, Math.min(48, slotW * 0.64));

    items.forEach(function (d, i) {
      const h = Math.max(1, (Math.max(0, d.value) / maxVal) * plotH);
      const x = pad.left + i * slotW + (slotW - barW) / 2;
      const y = pad.top + plotH - h;
      const rect = el('rect', { x: x, y: y, width: barW, height: h, rx: 4, fill: d.color, style: 'cursor:pointer;' });
      rect.addEventListener('mouseenter', function () {
        tip.textContent = d.label + ': ' + fmtNum(d.value);
        tip.style.display = 'block';
        tip.style.left = Math.min(width - 120, Math.max(4, x)) + 'px';
        tip.style.top = Math.max(4, y - 28) + 'px';
      });
      rect.addEventListener('mouseleave', function () { tip.style.display = 'none'; });
      svg.appendChild(rect);
      svg.appendChild(el('text', { x: x + barW / 2, y: pad.top + plotH + 16, fill: pal.label, 'font-size': 10.5, 'text-anchor': 'middle' }, d.label.slice(0, 12)));
    });

    container.appendChild(svg);
    return svg;
  }

  global.NavChart = {
    line: function (target, cfg) { return renderXYChart(target, cfg || {}, false); },
    scatter: function (target, cfg) { return renderXYChart(target, cfg || {}, true); },
    bar: function (target, cfg) { return renderBarChart(target, cfg || {}); }
  };
})(window);
