import { h, icon, toast, plural } from './ui.js';

const DAYS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
const ALL = 127, WEEKDAYS = 31, WEEKEND = 96;
const MAX_SCHEDULES = 5, MAX_TIMES = 6, MAX_ITEMS = 5;

/**
 * Edits a list of schedules. Keeps its own copy, which `value()` returns, or null while something is incomplete.
 */
export function scheduleEditor(schedules, onchange) {
  const list = schedules.map((s) => ({ ...s, times: s.times.map((t) => t.slice(0, 5)) }));
  const root = h('div', { className: 'schedules' });
  const update = () => { draw(); onchange(); };
  draw();
  return {
    element: root,
    value: () => list.every((s) => s.times.every(Boolean))
      ? list.map((s) => ({ ...s, times: s.times.map((t) => `${t}:00`) })) : null,
  };

  function draw() {
    root.replaceChildren(
      ...list.map(drawSchedule),
      list.length < MAX_SCHEDULES && h('button', {
        type: 'button', className: 'quiet add',
        onclick: () => { list.push({ days: WEEKEND, times: ['11:00'], itemsPerReminder: 1 }); update(); },
      }, icon('plus'), 'Add another schedule') || '');
  }

  function drawSchedule(schedule, index) {
    const title = h('strong', {}, describeDays(schedule.days));
    return h('div', { className: 'schedule', role: 'group', 'aria-label': `Schedule ${index + 1}` },
      h('div', { className: 'schedule-head' }, title,
        list.length > 1 && h('button', {
          type: 'button', className: 'icon', title: 'Remove this schedule', 'aria-label': 'Remove this schedule',
          onclick: () => { list.splice(index, 1); update(); },
        }, icon('close'))),
      h('div', { className: 'days', role: 'group', 'aria-label': 'Days' }, DAYS.map((day, i) => {
        const button = h('button', {
          type: 'button', 'aria-label': day, title: day, 'aria-pressed': String(Boolean(schedule.days & (1 << i))),
          onclick: () => {
            if (schedule.days === 1 << i) return toast('A schedule needs at least one day.');
            schedule.days ^= 1 << i;
            button.setAttribute('aria-pressed', String(Boolean(schedule.days & (1 << i))));
            title.textContent = describeDays(schedule.days);
            onchange();
          },
        }, day.slice(0, 2));
        return button;
      })),
      h('div', { className: 'times', role: 'group', 'aria-label': 'Times' },
        schedule.times.map((time, i) => h('span', { className: 'time' },
          h('input', {
            type: 'time', required: true, value: time, 'aria-label': 'Time',
            onchange: (event) => { schedule.times[i] = event.target.value; onchange(); },
          }),
          schedule.times.length > 1 && h('button', {
            type: 'button', className: 'icon', title: 'Remove this time', 'aria-label': 'Remove this time',
            onclick: () => { schedule.times.splice(i, 1); update(); },
          }, icon('close')))),
        schedule.times.length < MAX_TIMES && h('button', {
          type: 'button', className: 'quiet',
          onclick: () => { schedule.times.push(nextTime(schedule.times)); update(); },
        }, icon('plus'), 'Time')),
      h('div', { className: 'amount' }, h('span', {}, 'Bookmarks each time'),
        h('div', { className: 'segments', role: 'group', 'aria-label': 'Bookmarks each time' },
          Array.from({ length: MAX_ITEMS }, (_, i) => h('button', {
            type: 'button', 'aria-pressed': String(schedule.itemsPerReminder === i + 1),
            onclick: (event) => {
              schedule.itemsPerReminder = i + 1;
              for (const b of event.currentTarget.parentNode.children) b.setAttribute('aria-pressed', String(b === event.currentTarget));
              onchange();
            },
          }, String(i + 1))))));
  }
}

export function describeDays(days) {
  if (days === ALL) return 'Every day';
  if (days === WEEKDAYS) return 'Weekdays';
  if (days === WEEKEND) return 'Weekends';
  const names = DAYS.filter((_, i) => days & (1 << i));
  return names.length === 1 ? `${names[0]}s` : names.map((n) => n.slice(0, 3)).join(', ');
}

/** What the schedules add up to, and how long the backlog takes at that rate. */
export function describePace(schedules, due) {
  const perWeek = schedules.reduce((sum, s) =>
    sum + DAYS.filter((_, i) => s.days & (1 << i)).length * new Set(s.times).size * s.itemsPerReminder, 0);
  const text = `That is ${plural(perWeek, 'bookmark')} a week.`;
  const weeks = due / perWeek;
  if (!due || weeks < 2) return text;
  const span = weeks < 9 ? plural(Math.round(weeks), 'week') : weeks < 100 ? `${Math.round(weeks / 4.35)} months` : plural(Math.round(weeks / 52), 'year');
  return `${text} The ${due.toLocaleString()} waiting now would take about ${span}.`;
}

function nextTime(times) {
  return ['18:00', '12:00', '09:00', '21:00', '15:00', '07:00'].find((t) => !times.includes(t)) ?? '10:00';
}
