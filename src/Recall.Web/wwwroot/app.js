import { api } from './api.js';
import { disablePush, enablePush, pushState, refreshPush } from './push.js';

const $ = (id) => document.getElementById(id);
const form = $('settings');
let overview = null;
let formDirty = false;
let refreshTimer;

start();

async function start() {
  if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(console.error);
  bindEvents();
  showSignInResult();
  await refresh();
  if (overview) refreshPush(overview.vapidPublicKey).catch(console.error);
}

function bindEvents() {
  $('sign-in').addEventListener('click', run(signIn));
  $('reconnect').addEventListener('click', run(signIn));
  $('sign-out').addEventListener('click', run(async () => {
    await disablePush().catch(console.error); // the next person on this device should not get these reminders
    await api('POST', '/auth/logout');
    location.reload();
  }));
  $('delete-account').addEventListener('click', run(async () => {
    if (!confirm('Delete your account and all reminder data? Your bookmarks in Raindrop.io are not affected.')) return;
    await disablePush().catch(console.error);
    await api('DELETE', '/account');
    location.reload();
  }));

  $('push-enable').addEventListener('click', run(async () => {
    if (await enablePush(overview.vapidPublicKey)) toast('Notifications are on.');
    await refresh();
  }));
  $('push-disable').addEventListener('click', run(async () => {
    await disablePush();
    await refresh();
  }));
  $('push-test').addEventListener('click', run(async () => {
    await api('POST', '/push-subscriptions/test');
    toast('Test sent. It should appear in a moment.');
  }));

  form.addEventListener('input', () => {
    formDirty = true;
    $('settings-status').textContent = 'Not saved yet';
    updateFormState();
  });
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    saveSettings();
  });
  $('add-time').addEventListener('click', () => {
    addTime('18:00');
    form.dispatchEvent(new Event('input'));
  });

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && overview) refresh();
  });
}

async function refresh() {
  clearTimeout(refreshTimer);
  try {
    overview = await api('GET', '/overview');
    render();
  } catch (error) {
    if (error.status === 401) {
      overview = null;
      $('app').hidden = true;
      $('welcome').hidden = false;
      return;
    }
    console.error(error);
    if (overview) setStatus('warn', 'Connection lost', 'Trying again shortly');
    else toast(error.message);
  }
  if (!document.hidden) refreshTimer = setTimeout(refresh, overview?.sync.scanning ? 3000 : 30000);
}

function render() {
  $('welcome').hidden = true;
  $('app').hidden = false;
  renderStatus();
  renderPush().catch(console.error);

  $('recent-section').hidden = overview.recent.length === 0;
  renderBookmarks($('recent'), overview.recent);
  renderBookmarks($('upcoming'), overview.upcoming);
  $('due').textContent = overview.due > 0 ? `· ${overview.due.toLocaleString()} waiting` : '';
  $('upcoming-empty').hidden = overview.upcoming.length > 0;
  $('upcoming-empty').textContent = !overview.settings.enabled ? 'Reminders are paused.'
    : overview.sync.scanning ? 'Waiting for your bookmarks.'
    : 'Nothing scheduled. Bookmarks you save in Raindrop.io will appear here.';

  if (!formDirty) fillForm(overview.settings);
}

function renderStatus() {
  const { sync } = overview;
  const count = `${plural(sync.bookmarks, 'bookmark')}, ${sync.revisited.toLocaleString()} revisited`;
  $('reconnect').hidden = !sync.needsReconnect;
  if (sync.needsReconnect) setStatus('warn', 'Raindrop.io needs to be reconnected', 'New bookmarks are not picked up until then');
  else if (sync.error) setStatus('warn', sync.error, 'It will be retried automatically');
  else if (sync.scanning) {
    setStatus('busy', 'Reading your library', sync.expected > 0 ? `${sync.bookmarks} of ${sync.expected} bookmarks` : 'This starts within seconds');
  } else setStatus('', 'In sync with Raindrop.io', `${count} · checked ${relative(sync.lastSuccessAt)}`);
}

function setStatus(kind, title, detail) {
  $('status-dot').className = `dot ${kind}`;
  $('status-title').textContent = title;
  $('status-detail').textContent = detail;
}

async function renderPush() {
  const messages = {
    'off': ['Turn on notifications', 'Reminders arrive as notifications on this device.'],
    'denied': ['Notifications are blocked', 'Allow them for this site in your browser settings, then reload.'],
    'needs-install': ['Add this app to your Home Screen', 'Tap Share, then "Add to Home Screen". iOS only allows notifications for installed apps.'],
    'unsupported': ['This browser cannot receive notifications', 'Open this page in a current version of Chrome, Edge, Firefox or Safari.'],
  };
  const state = await pushState();
  $('push-card').hidden = state === 'on';
  $('device').hidden = state !== 'on';
  $('push-enable').hidden = state !== 'off';
  $('device-count').textContent = overview?.devices > 1 ? `On for ${overview.devices} devices in total` : '';
  if (messages[state]) [$('push-title').textContent, $('push-detail').textContent] = messages[state];
}

function renderBookmarks(list, bookmarks) {
  if (list.contains(document.activeElement)) return; // do not pull an open menu away
  list.replaceChildren(...bookmarks.map((bookmark) => {
    const item = $('bookmark').content.cloneNode(true).firstElementChild;
    const link = item.querySelector('a');
    link.textContent = bookmark.title || bookmark.link;
    link.title = bookmark.title;
    if (/^https?:\/\//i.test(bookmark.link)) link.href = bookmark.link;
    item.querySelector('.muted').textContent =
      [formatDate(bookmark.at), bookmark.domain, bookmark.revisited && 'revisited'].filter(Boolean).join(' · ');

    item.querySelector('.revisited').addEventListener('click', run(async () => {
      await api('POST', `/bookmarks/${bookmark.id}/revisited`);
      toast('Marked as revisited.');
      await refresh();
    }));
    const postpone = item.querySelector('.postpone');
    postpone.addEventListener('change', run(async () => {
      const days = Number(postpone.value);
      postpone.value = '';
      if (!days) return;
      await api('POST', `/bookmarks/${bookmark.id}/postpone`, { days });
      toast(days === 1 ? 'Postponed until tomorrow.' : `Postponed for ${days} days.`);
      await refresh();
    }));
    return item;
  }));
}

function fillForm(settings) {
  const zones = new Set(['UTC', ...(Intl.supportedValuesOf?.('timeZone') ?? [])]);
  zones.add(settings.timeZone).add(browserTimeZone());
  if (form.timeZone.options.length !== zones.size) {
    form.timeZone.replaceChildren(...[...zones].sort().map((zone) => new Option(zone.replaceAll('_', ' '), zone)));
  }
  for (const name of ['enabled', 'remindRevisited']) form[name].checked = settings[name];
  for (const name of ['timeZone', 'intervalDays', 'revisitedIntervalDays', 'bookmarksPerReminder']) form[name].value = settings[name];
  $('times').replaceChildren();
  settings.notificationTimes.forEach(addTime);
  updateFormState();
}

function addTime(value) {
  const row = document.createElement('span');
  const input = Object.assign(document.createElement('input'), { type: 'time', required: true, value: value.slice(0, 5) });
  input.setAttribute('aria-label', 'Reminder time');
  const remove = Object.assign(document.createElement('button'), { type: 'button', className: 'quiet', textContent: '×' });
  remove.setAttribute('aria-label', 'Remove this time');
  remove.addEventListener('click', () => {
    row.remove();
    form.dispatchEvent(new Event('input'));
  });
  row.append(input, remove);
  $('times').append(row);
}

function updateFormState() {
  const rows = $('times').children;
  for (const row of rows) row.lastChild.hidden = rows.length === 1;
  $('add-time').hidden = rows.length >= 6;
  $('revisited-interval').hidden = !form.remindRevisited.checked;
}

const saveSettings = run(async () => {
  await api('PUT', '/settings', {
    enabled: form.enabled.checked,
    timeZone: form.timeZone.value,
    notificationTimes: [...$('times').querySelectorAll('input')].map((input) => `${input.value}:00`),
    intervalDays: Number(form.intervalDays.value),
    remindRevisited: form.remindRevisited.checked,
    revisitedIntervalDays: Number(form.revisitedIntervalDays.value),
    bookmarksPerReminder: Number(form.bookmarksPerReminder.value),
  });
  formDirty = false;
  $('settings-status').textContent = 'Saved';
  await refresh();
});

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

/** Wraps an action so that a second click is ignored while it runs and failures are shown. */
function run(action) {
  let running = false;
  return async () => {
    if (running) return;
    running = true;
    document.activeElement?.blur();
    try {
      await action();
    } catch (error) {
      console.error(error);
      toast(error.message);
    } finally {
      running = false;
    }
  };
}

let toastTimer;
function toast(message) {
  clearTimeout(toastTimer);
  $('toast').textContent = message;
  $('toast').hidden = false;
  toastTimer = setTimeout(() => { $('toast').hidden = true; }, 4000);
}

function browserTimeZone() {
  return Intl.DateTimeFormat().resolvedOptions().timeZone;
}

function plural(count, word) {
  return `${count.toLocaleString()} ${word}${count === 1 ? '' : 's'}`;
}

function formatDate(value) {
  return new Intl.DateTimeFormat(undefined, {
    weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: overview.settings.timeZone,
  }).format(new Date(value));
}

function relative(value) {
  const minutes = Math.round((Date.now() - new Date(value)) / 60000);
  if (minutes < 1) return 'just now';
  const format = new Intl.RelativeTimeFormat('en', { numeric: 'auto' });
  if (minutes < 60) return format.format(-minutes, 'minute');
  return minutes < 1440 ? format.format(-Math.round(minutes / 60), 'hour') : format.format(-Math.round(minutes / 1440), 'day');
}
