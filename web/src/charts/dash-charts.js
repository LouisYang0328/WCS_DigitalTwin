// Build ECharts options from the engine snapshot and the panel's current settings.
export const DC = {
  cyan: '#36d5ec', blue: '#619cf9', teal: '#2dd4bf', green: '#58d6a7',
  amber: '#f4bb67', red: '#fb7a89', violet: '#ad91ef', sub: '#9aadc6',
  axis: 'rgba(119,151,188,.35)', split: 'rgba(119,151,188,.16)'
};

export const fmt = value => Math.round(Number(value) || 0).toLocaleString('en-US');

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const percent = value => clamp(Number(value) || 0, 0, 100);
const chartScale = options => clamp(Number(options.presentationScale) || 1, .72, 2.6);
const signed = value => {
  const rounded = Number(value.toFixed(1));
  return (rounded > 0 ? '+' : '') + rounded.toFixed(1);
};
const escapeHtml = value => String(value).replace(/[&<>"']/g, char => ({
  '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
})[char]);

const TIP = {
  backgroundColor: '#0c1b2b',
  borderColor: '#324d68',
  borderWidth: 1,
  confine: true,
  padding: [8, 12],
  textStyle: { color: '#e5f0fd', fontSize: 12 },
  extraCssText: 'box-shadow:0 6px 20px rgba(0,0,0,.42);border-radius:6px;'
};

function itemTip(formatter) {
  return { ...TIP, trigger: 'item', formatter };
}

function axisTip(stackedBars) {
  return {
    ...TIP,
    trigger: 'axis',
    axisPointer: {
      type: stackedBars ? 'shadow' : 'line',
      lineStyle: { color: DC.axis },
      shadowStyle: { color: 'rgba(115,161,211,.08)' }
    }
  };
}

function categoryAxis(data, scale) {
  return {
    type: 'category', data,
    axisTick: { show: false },
    axisLine: { lineStyle: { color: DC.axis } },
    axisLabel: { color: DC.sub, fontSize: 10 * scale, hideOverlap: true, margin: 9 * scale }
  };
}

function valueAxis(size, scale, presenting) {
  return {
    type: 'value',
    min: 0,
    minInterval: 1,
    splitNumber: presenting && size?.height < 135 * scale ? 2 : 3,
    axisLine: { show: false },
    axisTick: { show: false },
    splitLine: { lineStyle: { color: DC.split, type: 'dashed' } },
    axisLabel: { color: DC.sub, fontSize: 10 * scale }
  };
}

function legend(data, size, scale) {
  const narrow = size?.width < 280 * scale;
  return {
    top: 0,
    right: 0,
    itemWidth: 8 * scale,
    itemHeight: 8 * scale,
    itemGap: (narrow ? 5 : 13) * scale,
    padding: 5 * scale,
    icon: 'circle',
    textStyle: { color: '#b8cadf', fontSize: (narrow ? 10 : 11) * scale },
    data
  };
}

function animate(option) {
  return {
    animationDuration: 360,
    animationEasing: 'cubicOut',
    animationDurationUpdate: 0,
    ...option
  };
}

function emptyChart(text = '暂无图表数据', scale = 1) {
  return {
    graphic: {
      type: 'text',
      left: 'center',
      top: 'middle',
      style: { text, fill: DC.sub, fontSize: 12 * scale }
    }
  };
}

function gradient(echarts, from, to) {
  return new echarts.graphic.LinearGradient(0, 0, 0, 1,
    [{ offset: 0, color: from }, { offset: 1, color: to }]);
}

function trendRange(snapshot, options) {
  const days = snapshot.days || [];
  const count = Number(options.days);
  const start = Number.isInteger(count) && count > 0 ? Math.max(0, days.length - count) : 0;
  return {
    labels: days.slice(start),
    slice: values => (values || []).slice(start, days.length)
  };
}

function lineSeries(echarts, name, data, color, scale) {
  return {
    name, type: 'line', data, symbol: 'circle', symbolSize: 6 * scale, smooth: false,
    lineStyle: { color, width: 2 * scale },
    itemStyle: { color, borderWidth: scale, borderColor: '#0d1b2b' },
    areaStyle: { color: gradient(echarts, color + '36', color + '04') },
    emphasis: { focus: 'series' }
  };
}

function trendSeries(echarts, specs, range, lineMode, scale) {
  return specs.map(([name, values, color], index) => {
    const data = range.slice(values);
    if (lineMode) return lineSeries(echarts, name, data, color, scale);
    return {
      name, type: 'bar', stack: 'total', data, barMaxWidth: 34 * scale, barWidth: '52%',
      itemStyle: {
        color: gradient(echarts, color, color + 'b3'),
        borderRadius: index === specs.length - 1 ? [3, 3, 0, 0] : 0
      },
      emphasis: { focus: 'series' }
    };
  });
}

function trendGrid(seriesCount, size, scale, presenting) {
  const wrappedLegend = size?.width < (presenting ? 180 * scale : 260) && seriesCount > 3;
  const top = wrappedLegend ? 36 : presenting && size?.height < 180 * scale ? 20 : 28;
  return { left: 5 * scale, right: 6 * scale, top: top * scale, bottom: 3 * scale, containLabel: true };
}

export function taskTrend(echarts, snapshot, size, options = {}) {
  if (!snapshot) return null;
  const scale = chartScale(options);
  const presenting = options.presentationScale != null;
  const range = trendRange(snapshot, options);
  if (!range.labels.length) return emptyChart(undefined, scale);
  const lineMode = options.chart === 'line';
  const specs = [
    ['入库', snapshot.taskIn, DC.cyan],
    ['出库', snapshot.taskOut, DC.blue],
    ['移库', snapshot.taskMove, DC.violet]
  ];
  const completion = {
    ...lineSeries(echarts, '完成率', range.slice(snapshot.taskRate), DC.amber, scale),
    yAxisIndex: 1,
    z: 6,
    areaStyle: undefined,
    tooltip: { valueFormatter: value => Number(value).toFixed(1) + '%' }
  };
  return animate({
    grid: trendGrid(4, size, scale, presenting),
    legend: legend(specs.map(spec => spec[0]).concat(completion.name), size, scale),
    tooltip: axisTip(!lineMode),
    xAxis: { ...categoryAxis(range.labels, scale), boundaryGap: !lineMode },
    yAxis: [
      valueAxis(size, scale, presenting),
      {
        ...valueAxis(size, scale), max: 100, splitNumber: 2,
        splitLine: { show: false },
        axisLabel: { color: DC.amber, fontSize: 10 * scale, formatter: '{value}%' }
      }
    ],
    series: [...trendSeries(echarts, specs, range, lineMode, scale), completion]
  });
}

function shareChart(items, subtext, size, options) {
  const scale = chartScale(options);
  const presenting = options.presentationScale != null;
  const total = items.reduce((sum, item) => sum + item.value, 0);
  if (!total) return emptyChart(subtext + ' · 0', scale);
  const share = value => (value / total * 100).toFixed(1) + '%';
  const getTooltip = item => item.name + '<br><b>' + fmt(item.data.count) + '</b> · ' + share(item.data.count);
  const data = items.map(item => ({
    name: item.name, value: item.value, count: item.value, itemStyle: { color: item.color }
  }));
  if (options.chart === 'bar') {
    return animate({
      grid: { left: 0, right: 43 * scale, top: 4 * scale, bottom: 3 * scale, containLabel: true },
      tooltip: itemTip(getTooltip),
      xAxis: { type: 'value', max: 100, show: false },
      yAxis: {
        ...categoryAxis(items.map(item => item.name), scale),
        inverse: true,
        axisLine: { show: false }
      },
      series: [{
        type: 'bar', barMaxWidth: 14 * scale, showBackground: true,
        backgroundStyle: { color: DC.split, borderRadius: 4 },
        itemStyle: { borderRadius: 4 },
        label: { show: true, position: 'right', color: '#e1ebf8', fontSize: 11 * scale, formatter: item => share(item.data.count) },
        data: data.map(item => ({ ...item, value: item.count / total * 100 }))
      }]
    });
  }

  const width = size?.width || 290 * scale;
  const height = size?.height || 180 * scale;
  const legendBelow = width < 290 * scale && (!presenting || width < 220 * scale || height > 145 * scale);
  const legendHeight = (legendBelow ? (presenting && width < 225 * scale ? 34 : 23) : 0) * scale;
  const centerX = legendBelow ? 50 : 36;
  const fitHeight = presenting ? height - legendHeight : height;
  const labelSize = (fitHeight < (presenting ? 118 : 125) * scale ? 16 : 22) * scale;
  return animate({
    tooltip: itemTip(getTooltip),
    legend: {
      ...legend(items.map(item => item.name), size, scale),
      selectedMode: false,
      orient: legendBelow ? 'horizontal' : 'vertical',
      bottom: legendBelow ? 0 : undefined,
      top: legendBelow ? undefined : 'middle',
      left: legendBelow ? 'center' : undefined,
      right: legendBelow ? undefined : 0,
      formatter: name => {
        const item = items.find(entry => entry.name === name);
        return name + ' ' + (item ? share(item.value) : '');
      }
    },
    graphic: {
      type: 'text', silent: true, z: 3,
      x: width * centerX / 100, y: (height - legendHeight) / 2,
      style: {
        text: '{total|' + fmt(total) + '}\n{label|' + subtext + '}',
        align: 'center', verticalAlign: 'middle',
        rich: {
          total: { fill: '#eef7ff', fontSize: labelSize, fontWeight: 700, lineHeight: labelSize + 4 * scale },
          label: { fill: DC.sub, fontSize: 10 * scale, lineHeight: 13 * scale }
        }
      }
    },
    series: [{
      type: 'pie', radius: ['58%', '79%'], center: [centerX + '%', '50%'],
      top: 0, bottom: legendHeight,
      label: { show: false }, labelLine: { show: false },
      itemStyle: { borderColor: '#0d1b2b', borderWidth: 3 * scale, borderRadius: 3 * scale },
      emphasis: { scaleSize: 3 }, data
    }]
  });
}

export function taskType(echarts, snapshot, size, options = {}) {
  if (!snapshot) return null;
  const latest = values => Number(values?.[values.length - 1]) || 0;
  const items = [
    { name: '入库', value: latest(snapshot.taskIn), color: DC.cyan },
    { name: '出库', value: latest(snapshot.taskOut), color: DC.blue },
    { name: '移库', value: latest(snapshot.taskMove), color: DC.violet }
  ];
  return shareChart(items, '今日任务', size, options);
}

export function deviceState(echarts, snapshot, size, options = {}) {
  if (!snapshot?.dev) return null;
  const { run, work, alarm } = snapshot.dev;
  return shareChart([
    { name: '运行', value: run, color: DC.cyan },
    { name: '任务中', value: work, color: DC.green },
    { name: '报警', value: alarm, color: DC.red }
  ], '设备总数', size, options);
}

const aisleName = index => 'A' + String(index + 1).padStart(2, '0');

function aisleTooltip(aisle) {
  return '巷道 ' + escapeHtml(aisle.name) + '<br>占用 <b>' + fmt(aisle.occ) + '</b> / ' + fmt(aisle.n) +
    ' 库位<br>占用率 ' + percent(aisle.pct).toFixed(1) + '%';
}

function aisleBars(entries, right, scale) {
  return {
    grid: { left: 0, right: right * scale, top: 5 * scale, bottom: 5 * scale, containLabel: true },
    xAxis: { type: 'value', show: false },
    yAxis: { ...categoryAxis(entries.map(entry => entry.name), scale), inverse: true, axisLine: { show: false } }
  };
}

function freeCapacity(snapshot, scale) {
  const entries = (snapshot.aisle || []).filter(entry => entry.n > 0);
  if (!entries.length) return emptyChart('暂无库位容量', scale);
  const data = entries.map(aisle => ({ value: Math.max(0, aisle.n - aisle.occ), aisle }));
  return animate({
    ...aisleBars(entries, 37, scale),
    tooltip: itemTip(item => aisleTooltip(item.data.aisle) + '<br>空库位 ' + fmt(item.value)),
    series: [{
      type: 'bar', barMaxWidth: 24 * scale, showBackground: true,
      backgroundStyle: { color: DC.split, borderRadius: 4 },
      itemStyle: { color: DC.teal, borderRadius: 4 },
      label: { show: true, position: 'right', color: '#c2e9ec', fontSize: 11 * scale, formatter: item => fmt(item.value) },
      data
    }]
  });
}

export function cellHeat(echarts, snapshot, size, options = {}) {
  if (!snapshot) return null;
  const scale = chartScale(options);
  const presenting = options.presentationScale != null;
  if (options.chart === 'bar') return freeCapacity(snapshot, scale);
  const heat = snapshot.heat || [];
  if (!heat.length) return emptyChart('暂无库位分布', scale);
  const levels = Array.from(new Set(heat.map(entry => entry.level))).sort((a, b) => a - b);
  const aisles = Array.from(new Set(heat.map(entry => entry.aisle))).sort((a, b) => a - b);
  const names = aisles.map(index => snapshot.aisle?.[index]?.name || aisleName(index));
  const layerNames = levels.map(level => 'L' + level);
  const width = (size?.width || 400 * scale) / scale;
  const height = (size?.height || 250 * scale) / scale;
  // A short, wide panel can keep every layer readable by using the long axis for layers.
  const transposed = presenting && height < 220 && levels.length > aisles.length && (width - 77) / levels.length >= 24;
  const scaleAtSide = transposed || (presenting && height < 175);
  const columns = transposed ? layerNames : names;
  const rows = transposed ? names : layerNames;
  const right = scaleAtSide ? 42 : 8;
  const bottom = scaleAtSide ? 3 : 27;
  const cellWidth = (width - (presenting ? right + 35 : 42)) / columns.length;
  const cellHeight = (height - (presenting ? bottom + 24 : 40)) / rows.length;
  const fittedLabel = presenting ? Math.min(cellWidth / 2.6, cellHeight * .72) : Math.min(cellWidth / 4, cellHeight * .6);
  const labelSize = Math.round(clamp(fittedLabel, presenting ? 8 : 9, 13) * scale);
  const showLabels = presenting ? cellWidth >= 23 && cellHeight >= 11 : cellWidth >= 33 && cellHeight >= 14;
  const data = heat.filter(entry => entry.n > 0).map(entry => {
    const x = aisles.indexOf(entry.aisle);
    const y = levels.indexOf(entry.level);
    return [...(transposed ? [y, x] : [x, y]), Number(percent(entry.pct).toFixed(1)), entry.occ, entry.n];
  });
  if (!data.length) return emptyChart('暂无库位分布', scale);

  return animate({
    tooltip: itemTip(({ value }) => '巷道 ' + escapeHtml(names[value[transposed ? 1 : 0]]) +
      ' · 货架 ' + levels[value[transposed ? 0 : 1]] +
      ' 层<br>占用 <b>' + fmt(value[3]) + '</b> / ' + fmt(value[4]) + ' 库位<br>占用率 ' + value[2] + '%'),
    grid: { left: 0, right: right * scale, top: 5 * scale, bottom: bottom * scale, containLabel: true },
    xAxis: { ...categoryAxis(columns, scale), splitArea: { show: true, areaStyle: { color: ['#0b1725'] } } },
    yAxis: { ...categoryAxis(rows, scale), inverse: transposed, axisLine: { show: false } },
    visualMap: {
      min: 0, max: 100, dimension: 2,
      ...(scaleAtSide ? { orient: 'vertical', right: 0, top: 'middle' } : { orient: 'horizontal', left: 'center', bottom: 0 }),
      itemWidth: 9 * scale, itemHeight: (scaleAtSide ? clamp(height - 43, 32, 96) : 90) * scale,
      padding: 0, text: ['100%', '0%'], textGap: (scaleAtSide ? 5 : 7) * scale,
      textStyle: { color: DC.sub, fontSize: 10 * scale },
      inRange: { color: ['#14293e', '#175277', '#13869d', '#26aabd', '#93e2db'] }
    },
    series: [{
      type: 'heatmap', data,
      label: {
        show: showLabels,
        formatter: ({ value }) => Math.round(value[2]) + '%',
        color: '#f4fbff', fontSize: labelSize, fontWeight: 600,
        textBorderColor: '#142c44', textBorderWidth: 2 * scale
      },
      itemStyle: { borderColor: '#0d1b2b', borderWidth: 2 * scale, borderRadius: 3 * scale },
      emphasis: { itemStyle: { borderColor: '#f3fbff', borderWidth: 1 } }
    }]
  });
}

export function cellAisle(echarts, snapshot, size, options = {}) {
  if (!snapshot) return null;
  const scale = chartScale(options);
  const entries = (snapshot.aisle || []).filter(entry => entry.n > 0);
  if (!entries.length) return emptyChart('暂无巷道数据', scale);
  const capacityMode = options.chart === 'stacked';
  const target = !capacityMode && options.target != null ? percent(options.target) : null;
  const data = entries.map(aisle => ({
    value: capacityMode ? aisle.occ : Number(percent(aisle.pct).toFixed(1)),
    aisle
  }));
  const grid = aisleBars(entries, capacityMode ? 8 : 44, scale);
  return animate({
    ...grid,
    grid: { ...grid.grid, top: (capacityMode ? 24 : 5) * scale },
    legend: capacityMode ? legend(['已占用', '空库位'], size, scale) : undefined,
    tooltip: itemTip(item => {
      const { aisle } = item.data;
      return aisleTooltip(aisle) + '<br>空库位 ' + fmt(aisle.n - aisle.occ) +
        (target === null ? '' : '<br>配置目标 ' + target.toFixed(1) + '%');
    }),
    xAxis: { ...grid.xAxis, max: capacityMode ? undefined : 100 },
    series: [
      {
        name: '已占用', type: 'bar', stack: capacityMode ? 'capacity' : undefined, barMaxWidth: 13 * scale,
        showBackground: !capacityMode,
        backgroundStyle: { color: DC.split, borderRadius: 4 },
        itemStyle: { color: DC.teal, borderRadius: capacityMode ? [4, 0, 0, 4] : 4 },
        label: {
          show: !capacityMode, position: 'right', color: '#bfece4', fontSize: 11 * scale,
          formatter: item => item.value.toFixed(1) + '%'
        },
        markLine: target === null ? undefined : {
          silent: true, symbol: 'none', label: { show: false },
          lineStyle: { color: DC.amber, type: 'dashed' }, data: [{ xAxis: target }]
        },
        data
      },
      ...(capacityMode ? [{
        name: '空库位', type: 'bar', stack: 'capacity',
        itemStyle: { color: '#355674', borderRadius: [0, 4, 4, 0] },
        data: entries.map(aisle => ({ value: Math.max(0, aisle.n - aisle.occ), aisle }))
      }] : [])
    ]
  });
}

export function capacityPressure(echarts, snapshot, size, options = {}) {
  if (!snapshot) return null;
  const scale = chartScale(options);
  const target = percent(options.target ?? 85);
  const data = (snapshot.aisle || []).filter(entry => entry.n > 0).map(aisle => ({
    aisle, value: Number((percent(aisle.pct) - target).toFixed(1))
  })).sort((a, b) => b.value - a.value);
  if (!data.length) return emptyChart('暂无巷道数据', scale);
  const peak = Math.max(...data.map(entry => Math.abs(entry.value)));
  const maxDeviation = Math.max(10, Math.ceil(peak * 1.2 / 5) * 5);
  return animate({
    ...aisleBars(data.map(entry => entry.aisle), 29, scale),
    tooltip: itemTip(item => aisleTooltip(item.data.aisle) + '<br>配置目标 ' + target.toFixed(1) +
      '%<br>与目标相差 <b>' + signed(item.value) + '</b> 个百分点'),
    xAxis: {
      ...valueAxis(size, scale, options.presentationScale != null), min: -maxDeviation, max: maxDeviation,
      splitLine: { lineStyle: { color: DC.split, type: 'dashed' } },
      axisLabel: {
        color: DC.sub, fontSize: 10 * scale,
        formatter: value => (value > 0 ? '+' : '') + value,
        hideOverlap: true
      }
    },
    series: [{
      type: 'bar', barMaxWidth: 16 * scale,
      label: {
        show: true, color: '#dcebf9', fontSize: 10 * scale,
        formatter: item => signed(item.value)
      },
      markLine: {
        silent: true, symbol: 'none', label: { show: false },
        lineStyle: { color: '#93a9c2', type: 'dashed' }, data: [{ xAxis: 0 }]
      },
      data: data.map(item => ({
        ...item,
        label: { position: item.value < 0 ? 'left' : 'right' },
        itemStyle: {
          color: item.value > 0 ? DC.amber : DC.teal,
          borderRadius: item.value < 0 ? [4, 0, 0, 4] : [0, 4, 4, 0]
        }
      }))
    }]
  });
}

export function alarmRing(echarts, snapshot, size, options = {}) {
  if (!snapshot?.alarm) return null;
  const scale = chartScale(options);
  const narrow = size?.width < 90 * scale;
  const progressWidth = (narrow ? 6 : 8) * scale;
  return animate({
    series: [{
      type: 'gauge', startAngle: 90, endAngle: -270, radius: '90%',
      min: 0, max: 100,
      progress: {
        show: true, width: progressWidth, roundCap: true,
        itemStyle: { color: gradient(echarts, DC.cyan, DC.teal) }
      },
      axisLine: { lineStyle: { width: progressWidth, color: [[1, DC.split]] } },
      pointer: { show: false }, axisTick: { show: false }, splitLine: { show: false },
      axisLabel: { show: false },
      title: { offsetCenter: [0, '33%'], color: DC.sub, fontSize: 9 * scale },
      detail: {
        offsetCenter: [0, '-7%'], formatter: value => value.toFixed(1) + '%',
        color: '#eef7ff', fontSize: (narrow ? 15 : 18) * scale, fontWeight: 700
      },
      data: [{ value: percent(snapshot.alarm.rate), name: '告警处理率' }]
    }]
  });
}

export function alarmTrend(echarts, snapshot, size, options = {}) {
  if (!snapshot?.alarmTrend) return null;
  const scale = chartScale(options);
  const presenting = options.presentationScale != null;
  const range = trendRange(snapshot, options);
  if (!range.labels.length) return emptyChart(undefined, scale);
  const lineMode = options.chart === 'line';
  const specs = [
    ['严重', snapshot.alarmTrend.critical, DC.red],
    ['警告', snapshot.alarmTrend.warning, DC.amber],
    ['提示', snapshot.alarmTrend.info, DC.cyan]
  ];
  return animate({
    grid: trendGrid(3, size, scale, presenting),
    legend: legend(specs.map(spec => spec[0]), size, scale),
    tooltip: axisTip(!lineMode),
    xAxis: { ...categoryAxis(range.labels, scale), boundaryGap: !lineMode },
    yAxis: valueAxis(size, scale, presenting),
    series: trendSeries(echarts, specs, range, lineMode, scale)
  });
}
