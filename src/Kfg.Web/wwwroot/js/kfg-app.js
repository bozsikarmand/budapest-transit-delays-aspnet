/* Kesesfigyelo kliens oldali logika:
   - ezredmasodperc-pontos uptime szamlalo (a run_start-hoz horgonozva),
   - AI-asszisztens dialog (Groq backend),
   - 60 mp-es auto-frissites a kezdolapon (az APEX kfg-refresh portja). */

/* ----- Uptime szamlalo: a szerver rendereli a kezdetet, a kliens tickel ----- */
(function () {
  var el = document.getElementById('kfg-uptime');
  if (!el) return;
  var runStart = el.getAttribute('data-run-start'); // UTC ISO
  if (!runStart) return;
  var startMs = Date.parse(runStart);
  // nyelvi egysegek a layout KFG_I18N-jerol (magyar fallbackkel)
  var U = (window.KFG_I18N && window.KFG_I18N.uptime) || {};
  var dLabel = U.days || 'nap', hLabel = U.hours || 'óra';
  var mLabel = U.minutes || 'perc', sLabel = U.seconds || 'mp';
  var msLabel = U.millis || 'ezredmp';

  function tick() {
    var elt = (Date.now() - startMs) / 1000;
    if (elt < 0) elt = 0;
    var nap = Math.floor(elt / 86400);
    var ora = Math.floor((elt - nap * 86400) / 3600);
    var perc = Math.floor((elt - nap * 86400 - ora * 3600) / 60);
    var mpFloat = elt - nap * 86400 - ora * 3600 - perc * 60;
    var mp = Math.floor(mpFloat);
    var ezred = Math.floor((mpFloat - mp) * 1000);
    el.textContent = (nap > 0 ? nap + ' ' + dLabel + ' ' : '') + ora + ' ' + hLabel + ' '
      + perc + ' ' + mLabel + ' ' + mp + ' ' + sLabel + ' ' + ezred + ' ' + msLabel;
  }
  // Mozgascsokkentes (WCAG 2.2.2): prefers-reduced-motion eseten masodpercenkent,
  // ezredmasodperc nelkul frissul.
  var reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  if (reduce) {
    var baseTick = tick;
    tick = function () { baseTick(); el.textContent = el.textContent.replace(/ \d+ [^ ]+$/, ''); };
  }
  tick();
  setInterval(tick, reduce ? 1000 : 50); // ezredmp-frissites
})();

/* ----- Frissites a kezdolapon ----- */
(function () {
  if (!document.body.hasAttribute('data-autorefresh')) return;
  // Latható lapon NINCS automatikus ujratoltes (WCAG 2.2.1, 3.2.5): a
  // kepernyoolvaso felolvasas kozben nem jelez, igy barmilyen idozitett reload
  // felbeszakitana. A lap akkor frissul magatol, ha a felhasznalo masik laprol
  // ter vissza es az adat 60 mp-nel regebbi; egyebkent a "Frissites" link.
  var loadedAt = Date.now();
  document.addEventListener('visibilitychange', function () {
    if (!document.hidden && Date.now() - loadedAt > 60000) location.reload();
  });
})();

/* ----- Lenyithato blokkok (diagramok adattablaja): gomb + aria-expanded ----- */
document.addEventListener('click', function (e) {
  var btn = e.target.closest && e.target.closest('[data-kfg-toggle]');
  if (!btn) return;
  var panel = document.getElementById(btn.getAttribute('aria-controls'));
  if (!panel) return;
  var open = btn.getAttribute('aria-expanded') !== 'true';
  btn.setAttribute('aria-expanded', open ? 'true' : 'false');
  panel.hidden = !open;
});

/* ----- AI-asszisztens ----- */
(function () {
  var fab = document.querySelector('.kfg-ai-fab');
  var dialog = document.getElementById('kfg-ai-dialog');
  if (!fab || !dialog) return;

  var messages = document.getElementById('kfg-ai-messages');
  var form = document.getElementById('kfg-ai-form');
  var input = document.getElementById('kfg-ai-input');
  var history = [];
  var welcomed = false;

  function addMsg(role, text) {
    var div = document.createElement('div');
    div.className = 'kfg-ai-msg ' + (role === 'user' ? 'user' : 'bot');
    div.textContent = text;
    messages.appendChild(div);
    messages.scrollTop = messages.scrollHeight;
  }

  var lastFocus = null;

  function focusables() {
    return Array.prototype.filter.call(
      dialog.querySelectorAll('button, input, [href], [tabindex]:not([tabindex="-1"])'),
      function (n) { return !n.disabled && n.offsetParent !== null; });
  }

  function close() {
    dialog.classList.remove('open');
    dialog.hidden = true;
    fab.setAttribute('aria-expanded', 'false');
    (lastFocus || fab).focus();
  }

  dialog.addEventListener('keydown', function (e) {
    if (e.key === 'Escape') { e.preventDefault(); close(); return; }
    if (e.key !== 'Tab') return;
    var f = focusables();
    if (!f.length) return;
    var first = f[0], last = f[f.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  });

  function open() {
    lastFocus = document.activeElement;
    dialog.hidden = false;
    dialog.classList.add('open');
    fab.setAttribute('aria-expanded', 'true');
    if (!welcomed) {
      welcomed = true;
      addMsg('assistant', (window.KFG_I18N && window.KFG_I18N.aiGreeting)
        || 'Szia! A budapesti közlekedés késéseiről kérdezhetsz – pl. „melyik vonal a legpontosabb ma?" vagy „mikor volt a legnagyobb késés?". A válaszok a gyűjtött valós idejű adatokon alapulnak.');
    }
    input.focus();
  }

  fab.addEventListener('click', open);
  document.getElementById('kfg-ai-close').addEventListener('click', close);

  var quick = document.querySelector('.kfg-ai-quick');
  if (quick) {
    quick.addEventListener('click', function () {
      input.value = quick.textContent;
      // cancelable kell, kulonben a szintetikus submit nem akadalyozhato meg
      // es az urlap alapertelmezett kuldese ujratolti az oldalt (bezarna az AI-dialogot)
      form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    });
  }

  form.addEventListener('submit', function (ev) {
    ev.preventDefault();
    var text = input.value.trim();
    if (!text) return;
    input.value = '';
    addMsg('user', text);
    history.push({ role: 'user', content: text });

    var thinking = document.createElement('div');
    thinking.className = 'kfg-ai-msg bot';
    thinking.setAttribute('aria-label', (window.KFG_I18N && window.KFG_I18N.aiThinking) || 'Válasz készül…');
    thinking.textContent = '…';
    messages.appendChild(thinking);

    fetch('/api/ai/chat', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-CSRF-TOKEN': document.querySelector('meta[name="csrf-token"]').getAttribute('content')
      },
      body: JSON.stringify({ message: text, history: history.slice(0, -1).slice(-20) })
    })
      .then(function (r) { return r.json(); })
      .then(function (data) {
        thinking.remove();
        var reply = data.reply || ((window.KFG_I18N && window.KFG_I18N.aiNoReply) || 'Nem érkezett válasz.');
        addMsg('assistant', reply);
        history.push({ role: 'assistant', content: reply });
      })
      .catch(function () {
        thinking.remove();
        addMsg('assistant', (window.KFG_I18N && window.KFG_I18N.aiNetworkError) || 'Hálózati hiba. Próbáld újra!');
      });
  });
})();

/* ----- Mobil fiokos menu: kapcsolo, hatter, linkre/Escape-re zarodas ----- */
(function () {
    var nav = document.getElementById('kfg-nav');
    var toggle = document.getElementById('kfg-nav-toggle');
    var backdrop = document.getElementById('kfg-nav-backdrop');
    if (!nav || !toggle) return;

    function setOpen(open) {
        var wasOpen = nav.classList.contains('open');
        nav.classList.toggle('open', open);
        if (backdrop) backdrop.classList.toggle('show', open);
        toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
        if (open && !wasOpen) {
            var first = nav.querySelector('a, button');
            if (first) first.focus();
        }
    }

    toggle.addEventListener('click', function () {
        setOpen(!nav.classList.contains('open'));
    });
    if (backdrop) {
        backdrop.addEventListener('click', function () { setOpen(false); });
    }
    nav.querySelectorAll('a').forEach(function (a) {
        a.addEventListener('click', function () { setOpen(false); });
    });
    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && nav.classList.contains('open')) {
            setOpen(false);
            toggle.focus();
        }
    });
})();
