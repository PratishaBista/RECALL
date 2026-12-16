// Small building blocks shared by all screens.

export const $ = (id) => document.getElementById(id);

/** Creates an element. Text always goes in as text, so titles from elsewhere cannot inject markup. */
export function h(tag, props = {}, ...children) {
  const element = document.createElement(tag);
  for (const [name, value] of Object.entries(props)) {
    if (value === undefined || value === null || value === false) continue;
    if (name.startsWith('on')) element.addEventListener(name.slice(2), value);
    else if (name in element && !name.startsWith('aria')) element[name] = value;
    else element.setAttribute(name, value === true ? '' : value);
  }
  element.append(...children.flat().filter((child) => child !== null && child !== undefined && child !== false));
  return element;
}

export function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
  use.setAttribute('href', `#i-${name}`);
  svg.setAttribute('aria-hidden', 'true');
  svg.append(use);
  return svg;
}

export function toggle(checked, onchange, label) {
  return h('input', { type: 'checkbox', role: 'switch', checked, onchange, 'aria-label': label });
}

/** A line with an explanation on the left and a control on the right. */
export function row(title, detail, control, className = '') {
  const tag = control?.matches?.('input, select') ? 'label' : 'div';
  return h(tag, { className: `row ${className}` }, h('span', {}, title, detail ? h('small', {}, detail) : null), control);
}

export function card(title, detail, ...content) {
  return h('section', { className: 'block' },
    h('h2', {}, title), detail ? h('p', { className: 'lead' }, detail) : null,
    h('div', { className: 'card' }, ...content));
}

/** Wraps an action so that a second click is ignored while it runs and failures are shown. */
export function run(action) {
  let running = false;
  return async (...args) => {
    if (running) return;
    running = true;
    try {
      await action(...args);
    } catch (error) {
      console.error(error);
      toast(error.message);
    } finally {
      running = false;
    }
  };
}

let toastTimer;
export function toast(message, undo) {
  clearTimeout(toastTimer);
  const [text, button] = $('toast').children;
  text.textContent = message;
  button.hidden = !undo;
  button.onclick = undo ? () => { $('toast').hidden = true; undo(); } : null;
  $('toast').hidden = false;
  toastTimer = setTimeout(() => { $('toast').hidden = true; }, undo ? 8000 : 4500);
}

const savers = new Set();

/** Saves by itself shortly after the last change, one request at a time and always with the latest values. */
export function autosave(save) {
  let timer, saving = false, dirty = false;
  const saver = {
    get pending() { return dirty || saving; },
    changed() {
      dirty = true;
      clearTimeout(timer);
      timer = setTimeout(saver.flush, 700);
    },
    async flush() {
      clearTimeout(timer);
      if (!dirty || saving) return;
      dirty = false;
      saving = true;
      $('saving').textContent = 'Saving…';
      try {
        await save();
        $('saving').textContent = 'Saved';
      } catch (error) {
        console.error(error);
        $('saving').textContent = '';
        toast(`Not saved. ${error.message}`);
      } finally {
        saving = false;
      }
      if (dirty) return saver.flush();
      setTimeout(() => { if (![...savers].some((s) => s.pending)) $('saving').textContent = ''; }, 2000);
    },
  };
  savers.add(saver);
  return saver;
}

export const savingInProgress = () => [...savers].some((s) => s.pending);
export const flushAll = () => savers.forEach((s) => s.flush());

/** Opens the shared menu below a button. */
export function openMenu(button, ...content) {
  const menu = $('menu');
  menu.replaceChildren(...content);
  menu.showPopover();
  const anchor = button.getBoundingClientRect();
  const { offsetWidth: width, offsetHeight: height } = menu;
  const below = anchor.bottom + 6 + height < innerHeight - 8;
  menu.style.left = `${Math.max(8, Math.min(anchor.left, innerWidth - width - 8))}px`;
  menu.style.top = `${below ? anchor.bottom + 6 : Math.max(8, anchor.top - height - 6)}px`;
  menu.querySelector('button')?.focus();
}

export const closeMenu = () => $('menu').hidePopover();

// Wording

export function plural(count, word) {
  return `${count.toLocaleString()} ${word}${count === 1 ? '' : 's'}`;
}

export const browserTimeZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export function formatTime(value, timeZone) {
  return new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit', timeZone }).format(new Date(value));
}

/** "Today", "Tomorrow" or a date, as seen in the given time zone. */
export function formatDay(value, timeZone) {
  const day = (date) => new Intl.DateTimeFormat('en-CA', { timeZone }).format(date);
  const days = Math.round((Date.parse(day(new Date(value))) - Date.parse(day(new Date()))) / 86400000);
  if (days >= -1 && days <= 1) return ['Yesterday', 'Today', 'Tomorrow'][days + 1];
  const farAway = Math.abs(days) > 300;
  return new Intl.DateTimeFormat(undefined, {
    weekday: farAway ? undefined : 'long', day: 'numeric', month: 'long', year: farAway ? 'numeric' : undefined, timeZone,
  }).format(new Date(value));
}

export function ago(value) {
  const minutes = Math.round((Date.now() - new Date(value)) / 60000);
  if (minutes < 1) return 'just now';
  const format = new Intl.RelativeTimeFormat('en', { numeric: 'auto' });
  if (minutes < 60) return format.format(-minutes, 'minute');
  return minutes < 1440 ? format.format(-Math.round(minutes / 60), 'hour') : format.format(-Math.round(minutes / 1440), 'day');
}
