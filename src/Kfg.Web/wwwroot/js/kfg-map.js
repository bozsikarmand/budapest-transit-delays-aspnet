// Map page (/map): Leaflet map of today's stop delays and live vehicles.
// Data comes from the JSON blocks rendered by Map.razor.
(function () {
    var el = document.getElementById('kfg-map');
    if (!el || !window.L) return;

    function data(id) {
        var node = document.getElementById(id);
        return node ? JSON.parse(node.textContent || '[]') : [];
    }

    var map = L.map('kfg-map').setView([47.49, 19.05], 12);

    function tileUrl() {
        // Dark: Esri Dark Gray Canvas - no key needed; CARTO dark_all
        // requires an API key from 2026 (watermarked tiles), Esri does not.
        return document.documentElement.getAttribute('data-theme') === 'dark'
            ? 'https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer/tile/{z}/{y}/{x}'
            : 'https://tile.openstreetmap.org/{z}/{x}/{y}.png';
    }
    var tiles = L.tileLayer(tileUrl(), { attribution: el.getAttribute('data-attribution'), maxZoom: 19 }).addTo(map);

    // follow the dark/light theme (toggle from kfg-theme.js)
    var origToggle = window.kfgToggleTheme;
    window.kfgToggleTheme = function () {
        origToggle();
        tiles.setUrl(tileUrl());
    };

    // Stops with today's average delay (colour-coded circle)
    data('kfg-map-stops').forEach(function (s) {
        var color = s.keses_perc <= 2 ? '#16a34a' : (s.keses_perc <= 5 ? '#d97706' : '#dc2626');
        L.circleMarker([s.lat, s.lon], {
            radius: 6, color: color, fillColor: color, fillOpacity: 0.55, weight: 1.5
        }).addTo(map).bindTooltip(s.tooltip);
    });

    // Live vehicles (last 3 minutes) - tram/metro icon for rail, bus otherwise
    function vehicleIcon(glyph) {
        return L.divIcon({
            className: 'kfg-vehicle-marker',
            html: '<span class="kfg-vehicle-glyph">' + glyph + '</span>',
            iconSize: [24, 24], // 2.5.8: at least a 24x24 px target
            iconAnchor: [12, 12],
        });
    }
    var busIcon = vehicleIcon('&#128652;');
    var railIcon = vehicleIcon('&#128651;');
    var fallback = el.getAttribute('data-vehicle-label');
    data('kfg-map-vehicles').forEach(function (v) {
        var icon = (v.route_type === 0 || v.route_type === 1) ? railIcon : busIcon;
        // keyboard:false: vehicles are also in the table below, so thousands of
        // markers stay out of the tab order (2.4.3; 2.5.8 equivalent control)
        L.marker([v.lat, v.lon], { icon: icon, keyboard: false }).addTo(map).bindTooltip(v.tooltip || fallback);
    });
})();
