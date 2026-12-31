'use strict';

const $ = id => document.getElementById(id);
const themeQuery = matchMedia('(prefers-color-scheme: dark)');
const views = {
  overview: ['Overview', 'Observed traffic, recent activity and budgets.'],
  history: ['History', 'Traffic intervals, activity and measurement quality.'],
  interfaces: ['Interfaces', 'Recorded adapters and the network accounting policy.'],
  applications: ['Applications', 'Traffic attributed by the local application collector.'],
  budgets: ['Budgets', 'Track network allowances and check local alerts.'],
  reports: ['Reports', 'Preview and export local traffic reports.']
};
let view;
let request;
let selectedInterface = '';
let activeApplication = null;
let appOffset = 0;
let seriesOffset = 0;
let lastSeries = [];
let lastZone = '';
let editedBudget = null;
const launchAccess = /^#access=([0-9A-F]{48})$/.exec(location.hash);
if (launchAccess) {
  sessionStorage.setItem('octetledger-budget-access', launchAccess[1]);
  history.replaceState(null, '', '#overview');
}

function element(tag, value, className) {
  const node = document.createElement(tag);
  if (value !== undefined && value !== null) node.textContent = value;
  if (className) node.className = className;
  return node;
}

function button(label, action) {
  const node = element('button', label, 'button');
  node.type = 'button';
  node.addEventListener('click', action);
  return node;
}

function putRow(target, values) {
  const row = element('tr');
  values.forEach(value => {
    const cell = element('td');
    cell.append(value instanceof Node ? value : document.createTextNode(value ?? '—'));
    row.append(cell);
  });
  target.append(row);
}

function status(message, error = false) {
  $('request-state').textContent = message;
  $('request-state').classList.toggle('error', error);
}

function friendly(value) {
  return (value || '').replace(/_/g, ' ').replace(/([a-z])([A-Z])/g, '$1 $2');
}

function bytes(value) {
  if (value === null || value === undefined) return 'Unavailable';
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB', 'EiB'];
  let amount = Math.abs(value);
  let unit = 0;
  while (amount >= 1024 && unit < units.length - 1) { amount /= 1024; unit++; }
  const digits = unit === 0 ? 0 : amount < 10 ? 2 : 1;
  return (value < 0 ? '−' : '') + amount.toLocaleString(undefined, { maximumFractionDigits: digits }) + ' ' + units[unit];
}

function percent(number) {
  return number == null ? 'Unavailable' : number.toLocaleString(undefined, { maximumFractionDigits: 1 }) + '%';
}

function date(value, zone, hours = false) {
  if (!value) return 'Unavailable';
  const options = { month: 'short', day: 'numeric', ...(hours ? { hour: '2-digit', minute: '2-digit', timeZoneName: 'short' } : {}) };
  try { return new Intl.DateTimeFormat(undefined, { ...options, timeZone: zone || undefined }).format(new Date(value)); }
  catch { return new Intl.DateTimeFormat(undefined, { ...options, timeZone: 'UTC' }).format(new Date(value)); }
}

function coverage(value) {
  if (!value) return 'Unavailable';
  return { complete: 'Complete', partial: 'Partial coverage', missing: 'No measurement' }[value.quality] || 'Unavailable';
}

function facts(target, pairs) {
  const list = element('dl', null, 'facts');
  pairs.forEach(([key, value]) => list.append(element('dt', key), element('dd', value)));
  target.append(list);
}

async function read(path, signal) {
  const response = await fetch(path, { signal });
  if (!response.ok) {
    let message = 'The local data could not be loaded.';
    if (response.headers.get('content-type')?.includes('application/json')) {
      const value = await response.json();
      message = value.error || message;
    }
    throw new Error(message);
  }
  return response.json();
}

function filterQuery() {
  const values = new URLSearchParams();
  if ($('period').value === 'custom') {
    values.set('from', $('from').value);
    values.set('to', $('to').value);
  } else values.set('period', $('period').value);
  if ($('resolution').value !== 'auto') values.set('granularity', $('resolution').value);
  if ($('zone').value.trim()) values.set('zone', $('zone').value.trim());
  if (view === 'history' || view === 'reports') {
    if ($('reference').value === 'custom') {
      if ($('reference-from').value && $('reference-to').value) {
        values.set('reference-from', $('reference-from').value);
        values.set('reference-to', $('reference-to').value);
      }
    } else if ($('period').value !== 'custom' && $('period').value !== 'all-time') {
      values.set('reference', $('reference').value);
    }
    if ($('full-reference').checked) values.set('full', 'true');
  }
  return values;
}

function applyTheme() {
  const selection = $('theme').value;
  document.documentElement.dataset.theme = selection === 'auto' ? themeQuery.matches ? 'dark' : 'light' : selection;
}

function refreshDateFilters() {
  const isCustom = $('period').value === 'custom';
  $('from-label').hidden = $('to-label').hidden = !isCustom;
  $('from').required = $('to').required = isCustom;
  const comparative = view === 'history' || view === 'reports';
  const customReference = comparative && $('reference').value === 'custom';
  $('reference-label').hidden = $('full-label').hidden = !comparative;
  $('reference-from-label').hidden = $('reference-to-label').hidden = !customReference;
  $('reference-from').required = $('reference-to').required = customReference;
}

function navigate(focus = true) {
  const next = location.hash.slice(1);
  view = Object.hasOwn(views, next) ? next : 'overview';
  const [title, subtitle] = views[view];
  $('page-title').textContent = title;
  $('page-subtitle').textContent = subtitle;
  document.title = title + ' · OctetLedger';
  document.querySelectorAll('nav a').forEach(link => {
    if (link.hash === '#' + view) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  });
  const analysis = view === 'overview' || view === 'history';
  $('period-form').hidden = !analysis && view !== 'reports';
  $('history-detail').hidden = view !== 'history';
  $('overview-budgets').hidden = view !== 'overview';
  refreshDateFilters();
  for (const name of ['interfaces', 'applications', 'budgets', 'reports']) $(name + '-panel').hidden = view !== name;
  $('analysis-panel').hidden = true;
  if (focus) $('page-title').focus();
  load();
}

async function load() {
  request?.abort();
  const controller = new AbortController();
  request = controller;
  const signal = controller.signal;
  const destination = view;
  status('Loading local data…');
  try {
    switch (destination) {
      case 'overview':
      case 'history': {
        const query = filterQuery();
        if (destination === 'history' && selectedInterface) query.set('interface', selectedInterface);
        if (destination === 'history' && activeApplication) {
          query.set('application', activeApplication.identity);
          query.set('mechanism', activeApplication.mechanism);
          query.set('app-scope', activeApplication.applicationScope);
        }
        const preset = $('period').value;
        const include = ['forecast'];
        if (query.has('reference-from') || (preset !== 'custom' && preset !== 'all-time')) include.push('comparison');
        if (destination === 'overview') include.push('budgets');
        query.set('include', include.join(','));
        const report = await read('/api/analytics?' + query, signal);
        if (signal.aborted) return;
        renderAnalysis(report, destination);
        break;
      }
      case 'interfaces': renderInterfaces(await read('/api/interfaces', signal)); break;
      case 'applications': await loadApplications(signal); break;
      case 'budgets': renderBudgets((await read('/api/budgets', signal)).budgets); break;
      case 'reports':
        updateReportLink();
        fillInterfaceChoices((await read('/api/interfaces', signal)).interfaces);
        break;
    }
    if (!signal.aborted) status('');
  } catch (error) {
    if (!signal.aborted) status(error.message, true);
  }
}

function renderAnalysis(report, destination) {
  const stats = report.statistics;
  const zone = stats.period.displayTimeZoneId || stats.period.timeZone;
  const shownScope = destination === 'history' ? activeApplication?.name || selectedInterface : '';
  $('page-subtitle').textContent = shownScope ? 'Selected history · ' + shownScope : views[destination][1];
  const metrics = [
    ['Observed total', bytes(stats.observed?.total)],
    ['Received', bytes(stats.observed?.received)],
    ['Sent', bytes(stats.observed?.sent)],
    ['Coverage', coverage(stats.coverage)]
  ];
  $('metrics').replaceChildren(...metrics.map(([label, value]) => {
    const box = element('div', null, 'metric');
    box.append(element('dt', label), element('dd', value));
    return box;
  }));
  $('chart-range').textContent = date(stats.period.start, zone) + ' – ' + date(stats.period.end, zone) + ' · ' + zone;
  const precision = stats.coverage.limitations.map(friendly);
  const points = stats.intervals.slice(-96);
  $('chart-help').textContent = [
    stats.intervals.length > points.length ? 'Latest 96 intervals shown. Totals cover the selected period.' : '',
    points.some(item => item.coverage.quality === 'partial') ? 'Faded bars indicate partial observations.' : '',
    precision.length ? 'Coverage limits: ' + precision.join(', ') + '.' : ''
  ].filter(Boolean).join(' ');
  drawChart(points, zone);
  lastSeries = stats.intervals;
  lastZone = zone;
  seriesOffset = 0;
  renderSeries();
  renderComparison(report.comparison);
  renderForecast(report.forecast);
  if (destination === 'history') renderHistory(stats);
  if (destination === 'overview') renderBudgetPreview(report.budgets || []);
  $('analysis-panel').hidden = false;
}

function drawChart(points, zone) {
  const target = $('traffic-chart');
  target.replaceChildren();
  if (!points.some(point => point.observed !== null)) {
    target.append(element('p', 'There are no measured intervals at this resolution.', 'note'));
    return;
  }
  const width = 720;
  const height = 176;
  const gap = width / points.length;
  const max = Math.max(1, ...points.map(point => point.observed?.total || 0));
  const svg = (tag, attrs, label) => {
    const node = document.createElementNS('http://www.w3.org/2000/svg', tag);
    for (const [name, value] of Object.entries(attrs)) node.setAttribute(name, value);
    if (label) node.textContent = label;
    return node;
  };
  const chart = svg('svg', { viewBox: '0 0 720 186', preserveAspectRatio: 'none', 'aria-hidden': 'true' });
  for (const y of [12, 53, 94, 135, height])
    chart.append(svg('line', { x1: 0, x2: width, y1: y, y2: y, class: 'grid' }));
  points.forEach((point, index) => {
    const x = gap * index + gap * .13;
    const bar = gap * .74;
    const value = point.observed;
    if (!value || value.total === 0) {
      chart.append(svg('line', { x1: x, x2: x + bar, y1: height - 2, y2: height - 2, class: value ? 'zero' : 'gap' }));
      return;
    }
    const rx = value.received / max * 164;
    const tx = value.sent / max * 164;
    const style = point.coverage.quality === 'partial' ? ' partial' : '';
    chart.append(svg('rect', { x, y: height - rx, width: bar, height: rx, class: 'rx' + style }),
      svg('rect', { x, y: height - rx - tx, width: bar, height: tx, class: 'tx' + style }));
  });
  const frame = element('div', null, 'chart-frame');
  const axis = element('div', null, 'chart-axis');
  axis.setAttribute('aria-hidden', 'true');
  axis.append(element('span', bytes(max)), element('span', bytes(max / 2)), element('span', '0 B'));
  frame.append(axis, chart);
  const dates = element('div', null, 'chart-dates');
  dates.append(element('span', date(points[0].start, zone)), element('span', date(points.at(-1).end, zone)));
  target.append(frame, dates);
}

function renderSeries() {
  const target = $('series');
  target.replaceChildren();
  lastSeries.slice(seriesOffset, seriesOffset + 24).forEach(row =>
    putRow(target, [date(row.start, lastZone, true), bytes(row.observed?.received), bytes(row.observed?.sent), coverage(row.coverage)]));
  const previous = button('Previous intervals', () => { seriesOffset -= 24; renderSeries(); });
  const next = button('Next intervals', () => { seriesOffset += 24; renderSeries(); });
  previous.disabled = seriesOffset === 0;
  next.disabled = seriesOffset + 24 >= lastSeries.length;
  $('series-pagination').replaceChildren(previous, next);
}

function renderComparison(comparison) {
  const node = $('comparison');
  node.replaceChildren();
  if (!comparison) {
    node.append(element('p', 'Choose a calendar preset for a comparison.', 'note'));
    return;
  }
  facts(node, [
    ['Current observed', bytes(comparison.current.observed?.total)],
    ['Reference observed', bytes(comparison.reference.observed?.total)],
    ['Observed difference', bytes(comparison.total.observedBytes)],
    ['Relative change', percent(comparison.total.relativePercent)],
    ['Current coverage', coverage(comparison.current.coverage)],
    ['Reference coverage', coverage(comparison.reference.coverage)]
  ]);
  const hours = interval => ((new Date(interval.end) - new Date(interval.start)) / 3600000).toLocaleString(undefined, {maximumFractionDigits: 1});
  node.append(element('p', hours(comparison.current) + ' h current · ' + hours(comparison.reference) + ' h reference', 'note'));
}

function renderForecast(forecast) {
  const node = $('forecast');
  node.replaceChildren();
  if (!forecast?.estimatedEndVolume) {
    node.append(element('p', forecast ? 'Unavailable · ' + friendly(forecast.unavailableReason) : 'No forecast requested.', 'note'));
    return;
  }
  facts(node, [['Observed to date', bytes(forecast.observed?.total)], ['Estimated end total', bytes(forecast.estimatedEndVolume.total)],
    ['Method', friendly(forecast.method)], ['Complete observation days', forecast.validDays]]);
}

function renderHistory(stats) {
  const range = stats.granularity === 'day' ? stats.intervals.slice(-98) : [];
  const max = Math.max(1, ...range.map(row => row.observed?.total || 0));
  $('heat').replaceChildren(...range.map(row => {
    const value = row.observed?.total;
    const square = element('span', null, value == null ? '' : 'heat-' + Math.ceil(value / max * 4));
    square.title = date(row.start, stats.period.timeZone) + ' · ' + bytes(value) + ' · ' + coverage(row.coverage);
    square.setAttribute('aria-hidden', 'true');
    return square;
  }));
  $('heat-note').textContent = range.length ? 'Latest ' + range.length + ' days. Open Interval data for the values.' : 'Select daily resolution to see the activity calendar.';
  $('distribution').replaceChildren();
  const g = stats.distribution;
  const rows = [
    ['Complete intervals', g.validIntervals], ['Mean per complete interval', bytes(g.meanPerValidInterval)],
    ['Mean per 24 elapsed hours', bytes(stats.meanBytesPerCalendarDay)],
    ['Minimum', bytes(g.minimum)], ['Median', bytes(g.median)], ['95th percentile', bytes(g.percentile95)],
    ['Most active complete interval', bytes(g.maximum)]
  ];
  if (stats.mostActiveIntervals.length) rows.push(['Record date', date(stats.mostActiveIntervals[0].start, stats.period.timeZone, true)]);
  for (const [name, value] of rows) $('distribution').append(element('dt', name), element('dd', value));
  if (selectedInterface || activeApplication) $('distribution').append(button('Reset to network scope', () => {
    selectedInterface = '';
    activeApplication = null;
    load();
  }));
}

function fillInterfaceChoices(interfaces) {
  $('budget-interfaces').replaceChildren(...interfaces.map(item => {
    const choice = element('option', item.name);
    choice.value = item.interfaceId;
    return choice;
  }));
}

function renderInterfaces(data) {
  const target = $('interfaces');
  target.replaceChildren();
  fillInterfaceChoices(data.interfaces);
  data.interfaces.forEach(item => {
    const open = button('View history', () => {
      selectedInterface = item.interfaceId;
      activeApplication = null;
      location.hash = 'history';
    });
    const identity = element('div');
    identity.append(element('strong', item.name), element('p', item.interfaceId, 'note'));
    putRow(target, [identity, data.selected.includes(item.interfaceId) ? 'Included' : 'Outside network total',
      (item.lastObservedActive ? 'Active · ' : 'Inactive · ') + date(item.lastSeenUtc, undefined, true), open]);
  });
  $('interface-gaps').textContent = data.interfaces.length
    ? (data.gaps.length ? data.gaps.map(item => friendly(item.reason) + (item.interfaceName ? ' · ' + item.interfaceName : '')).join(' / ') : 'No current recorded interruptions.')
    : 'No recorded interfaces are available.';
}

async function loadApplications(signal) {
  const query = new URLSearchParams({
    days: $('application-days').value, sort: $('application-sort').value, offset: appOffset,
    search: $('application-search').value
  });
  const data = await read('/api/application-rankings?' + query, signal);
  const rows = $('application-rows');
  rows.replaceChildren();
  for (const record of data.items) {
    const open = button(record.name, () => {
      activeApplication = record;
      selectedInterface = '';
      location.hash = 'history';
    });
    open.classList.add('app-name');
    const source = element('div');
    source.append(element('span', record.mechanism + ' · ' + friendly(record.applicationScope)));
    source.append(element('p', percent(record.shareOfObservedTotal == null ? null : record.shareOfObservedTotal * 100) + ' of observed scope', 'note'));
    putRow(rows, [open, bytes(record.observed.received), bytes(record.observed.sent), source]);
  }
  $('application-coverage').textContent = [
    data.items.length ? '' : 'No matching application records.',
    data.active ? 'Capture active.' : 'Capture inactive.',
    data.coverage.measuredIntervals + ' measured batches.',
    data.coverage.reportedEventsLost == null ? 'Event loss unknown.' : data.coverage.reportedEventsLost + ' reported lost events.',
    data.capability.limitations || ''
  ].filter(Boolean).join(' ');
  $('app-back').disabled = appOffset === 0;
  $('app-next').disabled = !data.hasMore;
}

function budgetState(item) {
  return !item.budget.enabled ? 'Disabled' : !item.period ? 'Outside cycle' : item.exceeded === true ? 'Exceeded'
    : item.coverage?.quality === 'missing' || !item.coverage ? 'No measurement' : item.exceeded == null ? 'Partial observation' : 'Within limit';
}

function budgetCard(item, interactive) {
  const b = item.budget;
  const card = element(interactive ? 'article' : 'div', null, interactive ? 'panel budget' : 'budget');
  const header = element('div', null, 'panel-header');
  const state = budgetState(item);
  header.append(element('h3', b.name), element('span', state, 'caption' + (item.exceeded ? ' warning' : '')));
  const units = {bytes: 'B', kb: 'KB', mb: 'MB', gb: 'GB', tb: 'TB', kiB: 'KiB', miB: 'MiB', giB: 'GiB', tiB: 'TiB'};
  const zone = item.period?.displayTimeZoneId || b.timeZoneId;
  card.append(header, element('p', b.limit.toLocaleString() + ' ' + (units[b.unit] || b.unit) +
    ' · ' + friendly(b.cycle.kind) + ' · ' + friendly(b.scope.kind), 'note'));
  if (item.percentUsed != null) {
    const progress = element('progress');
    progress.max = 100;
    progress.value = Math.min(100, item.percentUsed);
    progress.setAttribute('aria-label', b.name + ': ' + percent(item.percentUsed) + ' observed');
    card.append(progress);
  }
  const values = [['Observed', bytes(item.observedBytes)], ['Used', percent(item.percentUsed)]];
  if (interactive) {
    values.push([item.remainingIsUpperBound ? 'Remaining (up to)' : 'Remaining', bytes(item.remainingBytes)]);
    const direction = b.direction === 'both' ? 'total' : b.direction;
    values.push(['Observed per elapsed day', bytes(item.meanObservedBytesPerElapsedDay)]);
    values.push(['Available per remaining day', bytes(item.availableBytesPerRemainingDay)]);
    values.push(['Estimated end usage', bytes(item.forecast?.estimatedEndVolume?.[direction])]);
    values.push(['Active alerts', item.alerts.filter(alert => alert.active).length]);
    if (item.period) values.push(['Cycle ends', date(item.period.end, zone, true)]);
  }
  facts(card, values);
  if (interactive) {
    if (item.alerts.length) {
      const events = element('details');
      events.append(element('summary', 'Alert history for this cycle'));
      const list = element('ul');
      item.alerts.forEach(alert => list.append(element('li', friendly(alert.kind) +
        (alert.thresholdPercent == null ? '' : ' · ' + alert.thresholdPercent + '%') +
        ' · ' + (alert.active ? 'Active' : 'Cleared') + ' · ' + date(alert.firstObservedAt, zone, true))));
      events.append(list);
      card.append(events);
    }
    const actions = element('div', null, 'actions');
    actions.append(button('Edit', () => openBudget(b)), button(b.enabled ? 'Disable' : 'Enable', () =>
      changeBudget({action: b.enabled ? 'disable' : 'enable', id: b.id})), button('Delete', () => {
        if (confirm('Delete “' + b.name + '”?')) changeBudget({action: 'delete', id: b.id});
      }));
    card.append(actions);
  }
  return card;
}

function renderBudgetPreview(budgets) {
  const target = $('budget-preview');
  const active = budgets.filter(item => item.budget.enabled).sort((a, b) => (b.percentUsed ?? -1) - (a.percentUsed ?? -1)).slice(0, 3);
  target.className = active.length ? 'budget-grid' : '';
  target.replaceChildren(...(active.length ? active.map(item => budgetCard(item, false)) : [element('p', 'No enabled budgets.', 'note')]));
}

function renderBudgets(budgets) {
  $('budget-list').replaceChildren(...(budgets.length ? budgets.map(item => budgetCard(item, true)) :
    [element('p', 'No budgets are configured.', 'note')]));
}

function budgetFields() {
  const form = $('budget-form').elements;
  const kind = form.kind.value;
  $('budget-identity-label').hidden = kind === 'network';
  form.identity.required = kind !== 'network';
  $('budget-mechanism-label').hidden = $('budget-app-scope-label').hidden = kind !== 'application';
  form.mechanism.required = kind === 'application';
  $('budget-end-label').hidden = form.cycle.value !== 'fixed';
  form.end.required = form.cycle.value === 'fixed';
}

function openBudget(budget) {
  editedBudget = budget;
  const form = $('budget-form');
  form.reset();
  $('editor-title').textContent = budget ? 'Edit budget' : 'New budget';
  $('budget-form-message').textContent = '';
  const fields = form.elements;
  const defaultZone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  fields.zone.value = budget?.timeZoneId || defaultZone;
  fields.start.value = budget?.cycle.startDate || new Intl.DateTimeFormat('sv-SE', {
    year: 'numeric', month: '2-digit', day: '2-digit', timeZone: defaultZone
  }).format(new Date());
  if (budget) {
    fields.name.value = budget.name;
    fields.limit.value = budget.limitText || budget.limit;
    fields.unit.value = budget.unit;
    fields.direction.value = budget.direction;
    fields.kind.value = budget.scope.kind;
    fields.identity.value = budget.scope.identity || '';
    fields.mechanism.value = budget.scope.mechanism || '';
    fields.appScope.value = budget.scope.applicationScope || 'processTcpUdpPayload';
    fields.cycle.value = budget.cycle.kind;
    fields.end.value = budget.cycle.endDateExclusive || '';
    fields.thresholds.value = budget.thresholdPercents.join(', ');
    fields.enabled.checked = budget.enabled;
  }
  budgetFields();
  $('editor').hidden = false;
  fields.name.focus();
  read('/api/interfaces').then(data => fillInterfaceChoices(data.interfaces)).catch(() => {});
}

async function changeBudget(payload, submit) {
  const message = $('budget-form-message');
  if (submit) submit.disabled = true;
  try {
    const response = await fetch('/api/budget-action', {
      method: 'POST', headers: {
        'Content-Type': 'application/json', 'X-OctetLedger-Action': 'budget',
        'X-OctetLedger-Access': sessionStorage.getItem('octetledger-budget-access') || ''
      }, body: JSON.stringify(payload)
    });
    if (!response.ok) {
      const value = response.headers.get('content-type')?.includes('application/json') ? await response.json() : {};
      throw new Error(value.error || 'The budget action failed.');
    }
    const result = await response.json();
    if (view !== 'budgets') return;
    if (submit) $('editor').hidden = true;
    if (payload.action === 'evaluate') {
      renderBudgets(result.budgets);
      status('Alerts checked and saved.');
    } else await load();
  } catch (error) {
    if (submit) message.textContent = error.message;
    else status(error.message, true);
  } finally {
    if (submit) submit.disabled = false;
  }
}

function reportQuery() {
  const query = filterQuery();
  const form = $('report-form');
  const fields = new FormData(form);
  if (fields.get('interface').trim()) query.set('interface', fields.get('interface').trim());
  query.set('format', fields.get('format'));
  query.set('include', fields.getAll('section').join(','));
  return query;
}

function updateReportLink() { $('download-report').href = '/api/report?' + reportQuery(); }

$('theme').value = localStorage.getItem('octetledger-theme') || 'auto';
if (!$('theme').value) $('theme').value = 'auto';
applyTheme();
themeQuery.addEventListener('change', applyTheme);
$('theme').addEventListener('change', () => {
  localStorage.setItem('octetledger-theme', $('theme').value);
  applyTheme();
});
$('period').addEventListener('change', refreshDateFilters);
$('reference').addEventListener('change', refreshDateFilters);
$('period-form').addEventListener('submit', event => { event.preventDefault(); load(); });
$('application-form').addEventListener('submit', event => { event.preventDefault(); appOffset = 0; load(); });
$('app-back').addEventListener('click', () => { appOffset -= 25; load(); });
$('app-next').addEventListener('click', () => { appOffset += 25; load(); });
$('budget-add').addEventListener('click', () => openBudget(null));
$('budget-cancel').addEventListener('click', () => { $('editor').hidden = true; $('budget-add').focus(); });
$('budget-evaluate').addEventListener('click', event => {
  const control = event.currentTarget;
  control.disabled = true;
  changeBudget({action: 'evaluate'}).finally(() => { control.disabled = false; });
});
$('budget-form').addEventListener('change', budgetFields);
$('budget-form').addEventListener('submit', event => {
  event.preventDefault();
  const fields = new FormData(event.currentTarget);
  const kind = fields.get('kind');
  const cycle = fields.get('cycle');
  const thresholds = fields.get('thresholds').trim();
  const budget = {
    ...(editedBudget ? {id: editedBudget.id} : {}),
    name: fields.get('name'), limit: fields.get('limit'), unit: fields.get('unit'), direction: fields.get('direction'),
    scope: {
      kind, identity: kind === 'network' ? null : fields.get('identity'),
      mechanism: kind === 'application' ? fields.get('mechanism') : null,
      applicationScope: kind === 'application' ? fields.get('appScope') : null
    },
    cycle: {kind: cycle, startDate: fields.get('start'), endDateExclusive: cycle === 'fixed' ? fields.get('end') : null},
    timeZoneId: fields.get('zone'), thresholdPercents: thresholds ? thresholds.split(',').map(value => Number(value.trim())) : [],
    enabled: fields.has('enabled')
  };
  changeBudget({action: editedBudget ? 'update' : 'create', budget},
    event.submitter || event.currentTarget.querySelector('button[type="submit"]'));
});
$('report-form').addEventListener('change', updateReportLink);
$('download-report').addEventListener('click', updateReportLink);
$('report-form').addEventListener('submit', async event => {
  event.preventDefault();
  const preview = $('report-preview');
  preview.replaceChildren(element('p', 'Loading preview…', 'note'));
  try {
    const report = await read('/api/analytics?' + reportQuery());
    const stats = report.statistics;
    preview.replaceChildren(element('h3', 'Report preview'));
    facts(preview, [['Observed total', bytes(stats.observed?.total)], ['Coverage', coverage(stats.coverage)], ['Intervals', stats.intervals.length],
      ['Interfaces in ranking', stats.ranking.length], ['Application rows', report.applications?.length ?? 'Omitted'],
      ['Budgets', report.budgets?.length ?? 'Omitted'], ['Alerts', report.alerts?.length ?? 'Omitted']]);
  } catch (error) { preview.replaceChildren(element('p', error.message, 'note')); }
});
window.addEventListener('hashchange', () => navigate());
refreshDateFilters();
navigate(false);
