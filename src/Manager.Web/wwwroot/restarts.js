'use strict';

// Planned restarts: the schedule, and a countdown that somebody begins.
// Uses $, el, api, setText and status from app.js, which is loaded later.
const restarts = (() => {
  const days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
  let number = 0; // Only the newest answer counts.
  let typed = false;

  async function load() {
    const now = ++number;
    const answer = await api('restarts');
    if (now === number) show(answer);
  }

  async function change(path, body) {
    setText('restart-error', '');
    try {
      const answer = await api('restarts/' + path, body);
      number++; // An older answer that is still to come is out of date.
      show(answer);
      return true;
    } catch (problem) {
      setText('restart-error', problem.message);
      return false;
    }
  }

  function show(answer) {
    const { next } = answer;
    const at = next && new Date(next.at).toLocaleString([], { weekday: 'long', day: 'numeric', month: 'long', hour: '2-digit', minute: '2-digit' });
    setText('restart-next', !next ? 'No restart is planned.'
      : next.waits ? 'SPT restarts when the raid has ended.'
        : next.counting ? `Counting down: SPT restarts on ${at}${next.by ? `, asked for by ${next.by}` : ''}.` : `The next restart is on ${at}, in this browser's time.`);
    $('restart-cancel').hidden = !next?.counting;
    $('restart-begin').hidden = Boolean(next?.counting);
    $('restart-begin').disabled = status?.state !== 'running';
    if (typed) return;
    $('restart-enabled').checked = answer.enabled;
    for (const box of $('restart-days').querySelectorAll('input')) box.checked = answer.days.includes(Number(box.value));
    $('restart-time').value = answer.time;
    // Until something was saved, the zone of this browser is the better guess.
    $('restart-zone').value = answer.enabled || answer.zone !== 'UTC' ? answer.zone : Intl.DateTimeFormat().resolvedOptions().timeZone;
    $('restart-wait').value = answer.raidWait;
    $('restart-queue').checked = answer.withQueue;
  }

  async function save(event) {
    event.preventDefault();
    setText('restart-note', '');
    const done = await change('save', {
      enabled: $('restart-enabled').checked, days: [...$('restart-days').querySelectorAll('input:checked')].map(box => Number(box.value)),
      time: $('restart-time').value.slice(0, 5), zone: $('restart-zone').value.trim(), raidWait: Number($('restart-wait').value), withQueue: $('restart-queue').checked,
    });
    if (!done) return;
    typed = false;
    setText('restart-note', 'Saved.');
  }

  function listen() {
    for (const day of [1, 2, 3, 4, 5, 6, 0]) {
      const label = el('label', '', 'tick');
      const box = el('input');
      box.type = 'checkbox';
      box.value = day;
      label.append(box, el('span', days[day]));
      $('restart-days').append(label);
    }
    $('restart-zones').append(...['UTC', ...(Intl.supportedValuesOf?.('timeZone') ?? [])].map(zone => {
      const option = el('option');
      option.value = zone;
      return option;
    }));
    $('restart-form').addEventListener('input', () => { typed = true; setText('restart-note', ''); });
    $('restart-form').addEventListener('submit', save);
    $('restart-begin').addEventListener('click', () => { if ($('restart-minutes').reportValidity()) change('begin', { minutes: Number($('restart-minutes').value) }); });
    $('restart-cancel').addEventListener('click', () => change('cancel', {}));
  }

  return { load, listen };
})();
