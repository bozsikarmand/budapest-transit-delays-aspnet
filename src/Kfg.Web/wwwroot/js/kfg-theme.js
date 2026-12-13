/* Vilagos/sotet tema (APEX kfg-theme.js portja).
   A valasztas a localStorage 'kfg-theme' kulcsban el; betolteskor azonnal
   ervenyesul (nincs vilagos felvillanas). A terkep sotetben CSS-szurovel
   halvanyul (lasd kfg.css .leaflet-tile-pane). */
(function () {
  // a gomb felirata a kivalasztott nyelven marad: a felirat nyelvet
  // detektaljuk, es ugyanabban a nyelven irjuk felul
  var HU_LABELS = { dark: 'Világos téma', light: 'Sötét téma' };
  var EN_LABELS = { dark: 'Light theme', light: 'Dark theme' };
  var HU_RE = /^(Világos téma|Sötét téma)/;
  var EN_RE = /^(Light theme|Dark theme)/;

  function detectLang(text) {
    if (HU_RE.test(text)) return 'hu';
    if (EN_RE.test(text)) return 'en';
    return 'hu';
  }

  function apply(theme) {
    document.documentElement.setAttribute('data-theme', theme);
    var btn = document.getElementById('kfg-theme-toggle');
    if (btn) {
      var label = btn.querySelector('.label');
      var labels = detectLang(label.textContent) === 'en' ? EN_LABELS : HU_LABELS;
      label.textContent = theme === 'dark' ? labels.dark : labels.light;
    }
  }

  window.kfgToggleTheme = function () {
    var current = document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light';
    var next = current === 'dark' ? 'light' : 'dark';
    localStorage.setItem('kfg-theme', next);
    apply(next);
  };

  var saved = localStorage.getItem('kfg-theme') ||
    (window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');

  // a script a body vegen van, igy azonnal fut - nincs felvillanas
  document.documentElement.setAttribute('data-theme', saved);

  document.addEventListener('DOMContentLoaded', function () {
    apply(saved);
    var btn = document.getElementById('kfg-theme-toggle');
    if (btn) btn.addEventListener('click', window.kfgToggleTheme);
  });
})();
