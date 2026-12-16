import { api } from './api.js';
import { closeMenu, formatDay, formatTime, h, icon, openMenu, run, toast } from './ui.js';

const FIRST = 6;
let showAll = false;

export function renderToday(view, app, entered) {
  if (entered) showAll = false;
  const { overview } = app;
  const { timeZone } = overview.settings;
  const next = overview.upcoming[0];

  view.replaceChildren(
    h('header', { className: 'head' },
      h('h1', {}, 'Today'),
      h('p', {}, next
        ? ['Next reminder ', h('strong', {}, `${inSentence(formatDay(next.at, timeZone))} at ${formatTime(next.at, timeZone)}`),
          overview.due > 0 ? ` · ${overview.due.toLocaleString()} waiting their turn` : '']
        : whyNothing(overview))),

    h('section', { className: 'block' },
      h('h2', {}, 'Ready to revisit'),
      overview.recent.length
        ? h('ul', { className: 'ready' }, overview.recent.map((item) => readyItem(item, app)))
        : h('div', { className: 'empty' }, h('img', { src: '/icons/icon.svg', alt: '', width: 44, height: 44 }),
          h('p', {}, h('strong', {}, 'All caught up'), 'Whatever you are reminded of stays here until you deal with it.'))),

    overview.upcoming.length > 0 ? h('section', { className: 'block' },
      h('h2', {}, 'Coming up'),
      agenda(overview.upcoming.slice(0, showAll ? undefined : FIRST), app),
      !showAll && overview.upcoming.length > FIRST && h('button', {
        type: 'button', className: 'quiet', onclick: () => { showAll = true; renderToday(view, app); },
      }, `Show ${overview.upcoming.length - FIRST} more`)) : '');
}

function readyItem(item, app) {
  const meta = [formatDay(item.at, app.overview.settings.timeZone), site(item), item.revisited && 'revisited before'];
  return h('li', {}, tile(item),
    h('div', { className: 'text' }, title(item), h('span', { className: 'meta' }, meta.filter(Boolean).join(' · '))),
    h('div', { className: 'actions' },
      h('button', { type: 'button', className: 'primary', onclick: run(() => revisited(item, app)) }, icon('check'), 'Revisited'),
      h('button', { type: 'button', onclick: (e) => postponeMenu(e.currentTarget, item, app) }, icon('later'), 'Later'),
      silenceButton(item, app)));
}

function agenda(items, app) {
  const { timeZone } = app.overview.settings;
  const days = new Map();
  for (const item of items) {
    const day = formatDay(item.at, timeZone);
    days.set(day, [...days.get(day) ?? [], item]);
  }

  return h('div', { className: 'card agenda' }, [...days].map(([day, list]) => h('div', { className: 'day' },
    h('h3', {}, day),
    h('ul', {}, list.map((item) => h('li', {},
      h('time', { dateTime: item.at }, formatTime(item.at, timeZone)), tile(item),
      h('div', { className: 'text' }, title(item),
        h('span', { className: 'meta' }, [site(item), item.revisited && 'revisited before'].filter(Boolean).join(' · '))),
      h('div', { className: 'actions' },
        iconButton('check', 'Revisited', run(() => revisited(item, app))),
        iconButton('later', 'Later', (e) => postponeMenu(e.currentTarget, item, app)),
        silenceButton(item, app))))))));
}

export function title(item) {
  const link = h('a', { target: '_blank', rel: 'noopener noreferrer', title: item.title }, item.title || item.link);
  if (/^https?:\/\//i.test(item.link)) link.href = item.link;
  return link;
}

export const site = (item) => item.domain.replace(/^www\./, '');

/** The site's initial in a colour of its own: rows can be told apart without asking other servers for icons. */
export function tile(item) {
  const name = site(item);
  const element = h('span', { className: 'tile', 'aria-hidden': 'true' }, (name[0] ?? '?').toUpperCase());
  element.style.setProperty('--hue', [...name].reduce((hash, c) => (hash * 31 + c.charCodeAt(0)) % 360, 7));
  return element;
}

function iconButton(name, label, onclick) {
  return h('button', { type: 'button', className: 'icon', title: label, 'aria-label': label, onclick }, icon(name));
}

function silenceButton(item, app) {
  return iconButton('silence', 'Stop reminding me', run(async () => {
    await act(item, 'mute', undefined, app);
    toast('You will not be reminded of this again.', run(() => act(item, 'unmute', undefined, app)));
  }));
}

async function revisited(item, app) {
  await act(item, 'revisited', undefined, app);
  toast('Marked as revisited.');
}

async function act(item, action, body, app) {
  await api('POST', `/items/${item.id}/${action}`, body);
  document.activeElement?.blur(); // a screen that has the focus is not redrawn
  await app.refresh();
}

function postponeMenu(button, item, app) {
  const postpone = run(async (days, label) => {
    closeMenu();
    await act(item, 'postpone', { days }, app);
    toast(`Postponed ${label}.`);
  });
  const inDays = (days) => new Intl.DateTimeFormat('en-CA').format(new Date(Date.now() + days * 86400000));
  const choices = [[1, 'until tomorrow'], [3, 'for 3 days'], [7, 'for a week'], [30, 'for 30 days']];
  openMenu(button,
    ...choices.map(([days, label]) =>
      h('button', { type: 'button', onclick: () => postpone(days, label) }, label[0].toUpperCase() + label.slice(1))),
    h('label', {}, 'Until', h('input', {
      type: 'date', min: inDays(1), max: inDays(365), 'aria-label': 'Until a date',
      onchange: (event) => {
        const days = Math.round((Date.parse(event.target.value) - Date.parse(inDays(0))) / 86400000);
        if (days >= 1 && days <= 365) postpone(days, `until ${inSentence(formatDay(Date.now() + days * 86400000), '')}`);
      },
    })));
}

function whyNothing({ settings, services }) {
  if (!settings.enabled) return 'Reminders are switched off.';
  if (services.some((s) => !s.lastSuccessAt)) return 'Reading your library. This can take a few minutes.';
  if (services.every((s) => s.settings.paused)) return 'Your library is paused.';
  if (services.every((s) => s.items === 0)) return 'Bookmarks you save in Raindrop.io will appear here.';
  if (services.every((s) => s.inRotation === 0)) return 'Nothing can come up right now. Check what is included in your library.';
  return 'Nothing is scheduled.';
}

const inSentence = (day, preposition = 'on ') => (/^(Today|Tomorrow)$/.test(day) ? day.toLowerCase() : `${preposition}${day}`);
