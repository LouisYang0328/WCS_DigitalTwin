const minimumPanelHeight = {
  'task-trend': 153,
  'task-type': 140,
  'cell-heatmap': 169,
  'device-state': 132,
  'cell-data': 165,
  'alarm-data': 167,
  'capacity-pressure': 156
};
const heightWeights = { compact: 0.85, standard: 1, tall: 1.2 };

export function presentationLayout(panels, width, height, metricCount) {
  const ratio = width / height;
  const columnLimit = ratio >= 2.1 ? 4 : ratio >= 1.48 ? 3 : 2;
  const groups = [];
  let partial = [];

  function flushPartial() {
    let offset = 0;
    while (offset < partial.length) {
      const remaining = partial.length - offset;
      const nextRows = Math.ceil(remaining / columnLimit) - 1;
      let count = Math.min(columnLimit, remaining - nextRows * 2);
      if (columnLimit === 2) {
        count = remaining === 3 && width >= 1000 ? 3 : Math.min(2, remaining);
      }
      groups.push(partial.slice(offset, offset + count));
      offset += count;
    }
    partial = [];
  }

  for (const panel of panels) {
    if (panel.span === 12) {
      flushPartial();
      groups.push([panel]);
    } else {
      partial.push(panel);
    }
  }
  flushPartial();

  const referenceWidth = ratio < 1.48 ? 1520 : 1440;
  const preferredScale = Math.max(0.66, Math.min(width / referenceWidth, height / 825, 2.6));
  const rows = groups.map(group => {
    const totalSpan = group.reduce((sum, panel) => sum + panel.span, 0);
    const rowWidth = width - (32 + 10 * (group.length - 1)) * preferredScale;
    const minimumHeight = Math.max(...group.map(panel =>
      panelMinHeight(panel, rowWidth * panel.span / totalSpan, preferredScale, metricCount)));
    const weight = group.reduce((sum, panel) => sum + (heightWeights[panel.height] || 1), 0) / group.length;
    const onlyKpis = group.length === 1 && group[0].id === 'task-overview';
    return {
      panels: group,
      columns: group.map(panel => 'minmax(0, ' + panel.span + 'fr)').join(' '),
      minimumHeight,
      weight: weight * (onlyKpis ? 0.42 : 1)
    };
  });
  // 留出顶部、标题、内边距和行间距。过密的自定义布局保留底部滚动。
  const chromeHeight = 122 + Math.max(0, rows.length - 1) * 10;
  const minimumHeight = rows.reduce((sum, row) => sum + row.minimumHeight, chromeHeight);
  const scale = Math.max(0.66, Math.min(preferredScale, (height - rows.length) / minimumHeight));
  return {
    scale,
    rows: rows.map(({ minimumHeight, weight, ...row }) => ({
      ...row,
      height: 'minmax(' + Math.ceil(minimumHeight * scale) + 'px, ' + weight.toFixed(3) + 'fr)'
    }))
  };
}

function panelMinHeight(panel, width, scale, metricCount) {
  if (panel.id === 'task-overview') {
    const columns = Math.max(1, Math.floor((width - 14 * scale) / (123 * scale)));
    return 46 + Math.ceil(metricCount / columns) * (panel.chart === 'bar' ? 75 : 67);
  }
  if (panel.id === 'alarm-list') return 69 + (panel.limit ?? 8) * 18;
  if (panel.id === 'alarm-reasons') return 47 + (panel.limit ?? 5) * 18;
  return minimumPanelHeight[panel.id] ?? 150;
}
