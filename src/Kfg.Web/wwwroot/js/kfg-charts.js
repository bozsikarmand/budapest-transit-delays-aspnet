/* Chart.js init for every <canvas data-kfg-chart="{json}"> (the Blade version pushed one inline script per chart). */
(function () {
  if (typeof Chart === 'undefined') return;
  var css = function (name) { return getComputedStyle(document.documentElement).getPropertyValue(name).trim(); };
  var palette = ['#0f766e', '#b45309', '#7c3aed', '#dc2626'];
  document.querySelectorAll('canvas[data-kfg-chart]').forEach(function (ctx) {
    var cfg = JSON.parse(ctx.getAttribute('data-kfg-chart'));
    var datasets = cfg.datasets.map(function (ds, i) {
      return {
        label: ds.label,
        data: ds.data,
        borderColor: palette[i % palette.length],
        backgroundColor: cfg.type === 'bar' ? palette[i % palette.length] : 'transparent',
        tension: 0.25,
        pointRadius: 2.5
      };
    });
    new Chart(ctx, {
      type: cfg.type,
      data: { labels: cfg.labels, datasets: datasets },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        interaction: { mode: 'index', intersect: false },
        plugins: { legend: { display: !!cfg.legend, labels: { color: css('--kfg-text') } } },
        scales: {
          x: { ticks: { color: css('--kfg-muted') }, grid: { color: css('--kfg-chart-grid') } },
          y: {
            min: cfg.yMin === null ? undefined : cfg.yMin,
            max: cfg.yMax === null ? undefined : cfg.yMax,
            ticks: { color: css('--kfg-muted') },
            grid: { color: css('--kfg-chart-grid') }
          }
        }
      }
    });
  });
})();
