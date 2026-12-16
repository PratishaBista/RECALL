import { api } from './api.js';
import { disablePush, enablePush } from './push.js';
import { autosave, browserTimeZone, card, h, plural, row, run, toast, toggle } from './ui.js';
import { describePace, scheduleEditor } from './schedule.js';

const PUSH_STATES = {
  'off': ['Turn on notifications', 'Reminders arrive as notifications on this device.'],
  'denied': ['Notifications are blocked', 'Allow them for this site in your browser settings, then reload.'],
  'needs-install': ['Add this app to your Home Screen', 'Tap Share, then "Add to Home Screen". iOS only allows notifications for installed apps.'],
  'unsupported': ['This browser cannot receive notifications', 'Open this page in a current version of Chrome, Edge, Firefox or Safari.'],
};

let testSent = false;

export function renderSettings(view, app) {
  const { settings, due, services, name } = app.overview;
  const current = structuredClone(settings);
  const someSeparate = services.some((s) => s.settings.schedules.length);
  const saver = autosave(async () => {
    const schedules = editor.value();
    if (!schedules) throw new Error('Fill in every time first.');
    await api('PUT', '/settings', { ...current, schedules });
    await app.refresh();
  });

  const pace = h('p', { className: 'pace' });
  const showPace = () => {
    const schedules = editor.value();
    // Services with a schedule of their own do not share this backlog.
    if (schedules) pace.textContent = describePace(schedules, someSeparate ? 0 : due);
  };
  const editor = scheduleEditor(settings.schedules, () => { showPace(); saver.changed(); });
  showPace();

  const here = browserTimeZone();
  const zones = [...new Set(['UTC', ...(Intl.supportedValuesOf?.('timeZone') ?? []), settings.timeZone, here])].sort();
  const zone = h('select', { onchange: (event) => { current.timeZone = event.target.value; saver.changed(); } },
    zones.map((id) => new Option(id.replaceAll('_', ' '), id)));
  zone.value = settings.timeZone;

  view.replaceChildren(
    h('header', { className: 'head' }, h('h1', {}, 'Settings'), h('p', {}, 'Changes are saved as you make them.')),
    card('Reminders', null,
      row('Send reminders', 'Switch off to pause everything', toggle(settings.enabled, (event) => {
        current.enabled = event.target.checked;
        saver.changed();
      })),
      row('Time zone', here !== settings.timeZone ? `This device is in ${here.replaceAll('_', ' ')}` : null, zone)),
    card('Schedule', someSeparate ? 'Services with a separate schedule are not affected.' : null, editor.element, pace),
    card('This device', null, ...device(app)),
    card('Account', null,
      row(name, 'Connected with Raindrop.io', h('button', { type: 'button', onclick: run(app.signOut) }, 'Sign out')),
      row('Delete my data', 'Your bookmarks in Raindrop.io are not affected',
        h('button', { type: 'button', className: 'danger', onclick: run(deleteAccount) }, 'Delete'))));
}

async function deleteAccount() {
  if (!confirm('Delete your account and all reminder data? Your bookmarks in Raindrop.io are not affected.')) return;
  await disablePush().catch(console.error);
  await api('DELETE', '/account');
  location.reload();
}

function device(app) {
  if (app.push !== 'on') {
    const [title, detail] = PUSH_STATES[app.push];
    return [row(title, detail, app.push === 'off' ? turnOnButton(app) : '')];
  }

  // The server only learns that the browser's push service took the message, not whether it was shown.
  const hint = h('p', { className: 'pace', hidden: !testSent },
    'Nothing there after a few seconds? Check that your system allows notifications from this browser, and that Do not disturb is off.');
  return [
    row('Notifications are on', app.overview.devices > 1 ? `On for ${plural(app.overview.devices, 'device')} in total` : null,
      h('span', { className: 'buttons' },
        h('button', { type: 'button', onclick: run(async () => {
          await api('POST', '/push-subscriptions/test');
          testSent = true;
          hint.hidden = false;
          toast('Test sent.');
        }) }, 'Send a test'),
        h('button', { type: 'button', onclick: run(async () => {
          await disablePush();
          document.activeElement?.blur();
          await app.refresh();
        }) }, 'Turn off'))),
    hint,
  ];
}

/** Shown on every screen, since the app is of little use without notifications. */
export function pushNotice(app) {
  if (app.push === 'on') return null;
  const [title, detail] = PUSH_STATES[app.push];
  return h('div', { className: 'notice' }, h('div', {}, h('strong', {}, title), h('p', {}, detail)),
    app.push === 'off' ? turnOnButton(app) : null);
}

function turnOnButton(app) {
  return h('button', { type: 'button', className: 'primary', onclick: run(async () => {
    const on = await enablePush(app.overview.vapidPublicKey);
    document.activeElement?.blur();
    await app.refresh();
    if (on) toast('Notifications are on.');
  }) }, 'Turn on');
}
