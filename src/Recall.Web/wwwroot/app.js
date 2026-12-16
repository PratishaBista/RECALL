import { api } from './api.js';
import { disablePush, pushState, refreshPush } from './push.js';
import { $, ago, browserTimeZone, flushAll, h, run, savingInProgress, toast } from './ui.js';
import { renderToday } from './today.js';
import { renderLibrary } from './library.js';
import { pushNotice, renderSettings } from './settings.js';

const VIEWS = { today: renderToday, library: renderLibrary, settings: renderSettings };
let refreshTimer;

/** What the screens get to see and do. */
const app = {
  overview: null,
  push: 'off',
  refresh,
  async signOut() {
    await disablePush().catch(console.error); // the next person on this device should not get these reminders
    await api('POST', '/auth/logout');
    location.reload();
  },
};

start();

async function start() {
  if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(console.error);
  $('sign-in').addEventListener('click', run(signIn));
  addEventListener('hashchange', () => showView(true));
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) flushAll();
    else if (app.overview) refresh();
  });
  showSignInResult();
  await refresh();
  if (app.overview) refreshPush(app.overview.vapidPublicKey).catch(console.error);
}

async function refresh() {
  clearTimeout(refreshTimer);
  try {
    const [overview, push] = await Promise.all([api('GET', '/overview'), pushState()]);
    const first = !app.overview;
    Object.assign(app, { overview, push });
    $('welcome').hidden = true;
    $('app').hidden = false;
    renderSync();
    showView(first);
  } catch (error) {
    if (error.status === 401) {
      app.overview = null;
      $('app').hidden = true;
      $('welcome').hidden = false;
      return;
    }
    console.error(error);
    if (app.overview) setSync('warn', 'Connection lost, trying again');
    else toast(error.message);
  }
  if (!document.hidden) refreshTimer = setTimeout(refresh, app.overview?.services.some((s) => !s.lastSuccessAt) ? 3000 : 30000);
}

/** Draws the current screen. A refresh in the background leaves it alone while someone is busy with it. */
function showView(entered) {
  if (!app.overview) return;
  const name = Object.hasOwn(VIEWS, location.hash.slice(1)) ? location.hash.slice(1) : 'today';
  const view = $(`view-${name}`); // a plain name would make the browser jump to it
  for (const other of Object.keys(VIEWS)) $(`view-${other}`).hidden = other !== name;
  for (const link of document.querySelectorAll('nav a')) {
    if (link.hash === `#${name}`) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  }
  $('notices').replaceChildren(...notices(name));
  if (!entered && (view.contains(document.activeElement) || savingInProgress())) return;
  VIEWS[name](view, app, entered);
  if (entered) scrollTo(0, 0);
}

function notices(name) {
  const broken = app.overview.services.filter((s) => s.needsReconnect).map(() => h('div', { className: 'notice' },
    h('div', {}, h('strong', {}, 'Raindrop.io needs to be reconnected'), h('p', {}, 'New bookmarks are not picked up until then.')),
    h('button', { type: 'button', className: 'primary', onclick: run(signIn) }, 'Reconnect')));
  return [...broken, name !== 'settings' && pushNotice(app)].filter(Boolean);
}

function renderSync() {
  const { services } = app.overview;
  const reading = services.find((s) => !s.lastSuccessAt);
  const failing = services.find((s) => s.error);
  if (services.some((s) => s.needsReconnect)) setSync('warn', 'Not connected');
  else if (failing) setSync('warn', `${failing.error} Trying again.`);
  else if (reading) {
    setSync('busy', reading.expected
      ? `Reading ${reading.items.toLocaleString()} of ${reading.expected.toLocaleString()}` : 'Reading your library');
  } else setSync('', `Synced ${ago(Math.min(...services.map((s) => Date.parse(s.lastSuccessAt))))}`);
}

function setSync(kind, text) {
  $('sync').replaceChildren(h('i', { className: `dot ${kind}` }), text);
}

async function signIn() {
  const { url } = await api('POST', '/auth/start', { timeZone: browserTimeZone() });
  location.assign(url);
}

function showSignInResult() {
  const message = {
    denied: 'Raindrop.io access was not granted.',
    expired: 'That sign-in has expired. Please try again.',
    failed: 'Connecting to Raindrop.io did not work. Please try again.',
  }[new URLSearchParams(location.search).get('signin')];
  if (message) toast(message);
  if (location.search) history.replaceState(null, '', '/');
}
