import { api } from './api.js';
import { autosave, card, h, icon, plural, row, run, toast, toggle } from './ui.js';
import { scheduleEditor } from './schedule.js';
import { site, tile, title } from './today.js';

const NAMES = { raindrop: 'Raindrop.io' };

/** Lists that are loaded separately, kept between redraws so that nothing jumps. */
const collections = new Map();
let muted = [];

export function renderLibrary(view, app, entered) {
  if (entered) load(view, app);
  view.replaceChildren(
    h('header', { className: 'head' }, h('h1', {}, 'Library'), h('p', {}, 'Choose what is worth being reminded of.')),
    ...app.overview.services.map((service) => drawService(service, app)),
    muted.length ? drawMuted(app) : '');
}

async function load(view, app) {
  try {
    const { services } = app.overview;
    const [silenced, ...lists] = await Promise.all([
      api('GET', '/items/muted'), ...services.map((s) => api('GET', `/services/${s.id}/collections`)),
    ]);
    muted = silenced;
    services.forEach((s, i) => collections.set(s.id, lists[i]));
    if (!view.hidden && !view.contains(document.activeElement)) renderLibrary(view, app);
  } catch (error) {
    toast(error.message);
  }
}

function drawService(service, app) {
  const settings = structuredClone(service.settings);
  let editor = null;
  const saver = autosave(async () => {
    const schedules = editor ? editor.value() : [];
    if (!schedules) throw new Error('Fill in every time first.');
    if (![interval, revisitedInterval].every((i) => i.checkValidity())) throw new Error('Choose between 1 and 365 days.');
    await api('PUT', `/services/${service.id}/settings`, { ...settings, schedules });
    await app.refresh();
  });

  const days = (name, label) => h('input', {
    type: 'number', min: 1, max: 365, required: true, inputMode: 'numeric', value: settings[name], 'aria-label': `${label}, in days`,
    oninput: (event) => { settings[name] = Number(event.target.value); saver.changed(); },
  });
  const interval = days('intervalDays', 'Repeat after');
  const revisitedInterval = days('revisitedIntervalDays', 'Repeat revisited ones after');
  const revisitedRow = row('Repeat revisited ones after', null, h('span', { className: 'unit' }, revisitedInterval, 'days'));
  revisitedRow.hidden = !settings.remindRevisited;

  const own = h('div', {});
  const drawOwn = (schedules) => {
    editor = schedules.length ? scheduleEditor(schedules, saver.changed) : null;
    own.hidden = !editor;
    own.replaceChildren(editor?.element ?? '');
  };
  drawOwn(settings.schedules);

  const status = service.needsReconnect ? 'Needs to be reconnected'
    : service.error ?? (service.lastSuccessAt ? 'Connected' : 'Reading your library');
  const figures = [[service.items, 'Saved'], [service.inRotation, 'Can come up'], [service.revisited, 'Revisited'], [service.muted, 'Silenced']];
  return h('div', {},
    h('div', { className: 'service' },
      h('div', { className: 'service-name' }, tile({ domain: service.service }),
        h('div', {}, h('strong', {}, NAMES[service.service] ?? service.service), h('span', { className: 'meta' }, status))),
      h('dl', {}, figures.map(([count, label]) => h('div', {}, h('dt', {}, label), h('dd', {}, count.toLocaleString()))))),
    drawCollections(service, app),
    card('How often', null,
      row('Remind me of these', 'Switch off to pause this service', toggle(!settings.paused, (event) => {
        settings.paused = !event.target.checked;
        saver.changed();
      })),
      row('Repeat a bookmark after', 'Later if others are still waiting', h('span', { className: 'unit' }, interval, 'days')),
      row('Keep revisited ones coming', null, toggle(settings.remindRevisited, (event) => {
        settings.remindRevisited = event.target.checked;
        revisitedRow.hidden = !settings.remindRevisited;
        saver.changed();
      })),
      revisitedRow,
      row('Use a separate schedule', 'Otherwise the one under Settings applies', toggle(settings.schedules.length > 0, (event) => {
        drawOwn(event.target.checked ? app.overview.settings.schedules : []);
        saver.changed();
      })),
      own));
}

function drawCollections(service, app) {
  const data = collections.get(service.id);
  if (!data?.collections.length) return '';

  const nodes = new Map(data.collections.map((c) => [c.ref, { ...c, children: [] }]));
  const roots = [];
  for (const node of nodes.values()) (nodes.get(node.parentRef)?.children ?? roots).push(node);
  const sort = (list) => {
    for (const node of list) {
      sort(node.children);
      node.total = node.items + node.children.reduce((sum, c) => sum + c.total, 0);
    }
    list.sort((a, b) => b.total - a.total || a.title.localeCompare(b.title));
  };
  sort(roots);
  data.open ??= new Set();

  const saver = autosave(async () => {
    await api('PUT', `/services/${service.id}/collections`, {
      includeNew: data.includeNew, included: Object.fromEntries([...nodes.values()].map((n) => [n.ref, n.included])),
    });
    await app.refresh();
  });
  const changed = () => {
    for (const c of data.collections) c.included = nodes.get(c.ref).included;
    saver.changed();
  };

  const search = h('input', { type: 'search', placeholder: `Search ${plural(nodes.size, 'collection')}`, 'aria-label': 'Search collections', oninput: draw });
  const list = h('ul', { className: 'tree' });
  const summary = h('p', { className: 'tree-summary', role: 'status' });
  const includeNew = toggle(data.includeNew, (event) => { data.includeNew = event.target.checked; changed(); });
  const setAll = (included) => {
    for (const node of nodes.values()) node.included = included;
    data.includeNew = includeNew.checked = included;
    draw();
    changed();
  };
  draw();

  return card('Collections', 'Only what is ticked comes up. Nothing changes in Raindrop.io.',
    h('div', { className: 'tree-tools' }, search,
      h('button', { type: 'button', onclick: () => setAll(true) }, 'Tick all'),
      h('button', { type: 'button', onclick: () => setAll(false) }, 'Untick all')),
    summary, list,
    row('Tick new collections', 'One inside another collection always does as that one', includeNew));

  function draw() {
    const query = search.value.trim().toLowerCase();
    const rows = [];
    const add = (node, depth, path) => {
      if (!query || node.title.toLowerCase().includes(query)) rows.push(drawNode(node, query ? 0 : depth, query ? path : ''));
      if (!query && !data.open.has(node.ref)) return;
      for (const child of node.children) add(child, depth + 1, path ? `${path} / ${node.title}` : node.title);
    };
    for (const node of roots) add(node, 0, '');
    list.replaceChildren(...rows.length ? rows : [h('li', { className: 'none' }, 'No collection has that name.')]);

    const all = [...nodes.values()];
    const total = all.reduce((sum, n) => sum + n.items, 0);
    const included = all.reduce((sum, n) => sum + (n.included ? n.items : 0), 0);
    const nothing = included === 0 && total > 0;
    summary.textContent = nothing
      ? 'Nothing is ticked, so there is nothing new to remind you of.'
      : `${included.toLocaleString()} of ${plural(total, 'bookmark')} included`;
    summary.classList.toggle('warn', nothing);
  }

  function drawNode(node, depth, path) {
    const below = descendants(node);
    const box = h('input', {
      type: 'checkbox', checked: node.included,
      onchange: (event) => {
        for (const n of [node, ...below]) n.included = event.target.checked;
        changed();
        redrawKeepingFocus(node.ref, 'input');
      },
    });
    box.indeterminate = below.some((n) => n.included !== node.included);
    const open = data.open.has(node.ref);
    const item = h('li', { 'data-ref': node.ref },
      node.children.length && !search.value.trim() ? h('button', {
        type: 'button', className: 'icon fold', 'aria-expanded': String(open), 'aria-label': `Collections in ${node.title}`,
        onclick: () => {
          if (!data.open.delete(node.ref)) data.open.add(node.ref);
          redrawKeepingFocus(node.ref, '.fold');
        },
      }, icon('chevron')) : h('span', { className: 'fold' }),
      h('label', {}, box, h('span', { className: 'name' }, node.title || 'Untitled', path ? h('small', {}, path) : null),
        h('span', { className: 'count' }, node.total.toLocaleString())));
    item.style.setProperty('--depth', depth);
    return item;
  }

  function redrawKeepingFocus(ref, selector) {
    const top = list.scrollTop;
    draw();
    list.scrollTop = top;
    list.querySelector(`[data-ref="${CSS.escape(ref)}"] ${selector}`)?.focus();
  }
}

function descendants(node) {
  return node.children.flatMap((child) => [child, ...descendants(child)]);
}

function drawMuted(app) {
  return card('Silenced', 'You are not reminded of these.', h('ul', { className: 'rows' }, muted.map((item) => h('li', {}, tile(item),
    h('div', { className: 'text' }, title(item), h('span', { className: 'meta' }, site(item))),
    h('button', {
      type: 'button',
      onclick: run(async () => {
        await api('POST', `/items/${item.id}/unmute`);
        muted = muted.filter((i) => i !== item);
        document.activeElement?.blur();
        await app.refresh();
        toast('It can come up again.');
      }),
    }, 'Bring back')))));
}
