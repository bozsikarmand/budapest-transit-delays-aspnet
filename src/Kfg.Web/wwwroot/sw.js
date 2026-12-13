/* Késésfigyelő service worker: in-app Web Push (VAPID) kezelése.
 *
 * Csak a push-hoz kell: az / sw-scope miatt a fájlnak a webgyökérben
 * kell lennie (public/sw.js), kulonbena bongeszo nem regisztralja.
 * A PWA-teljesitmenyhez nincs cache-eles (az app friss adatot mutat). */

self.addEventListener('push', function (event) {
    var payload = { title: 'Késésfigyelő', body: '' };
    try {
        if (event.data) {
            payload = event.data.json();
        }
    } catch (e) { /* serult payload: alapertelmezett cimmel megyunk */ }

    event.waitUntil(
        self.registration.showNotification(payload.title, {
            body: payload.body,
            icon: '/icons/app-icon-192.png',
            badge: '/icons/app-icon-192.png',
            lang: 'hu',
            dir: 'auto',
        })
    );
});

/* Erintesre: az oldal kinyitasa */
self.addEventListener('notificationclick', function (event) {
    event.notification.close();
    event.waitUntil(
        clients.matchAll({ type: 'window', includeUncontrolled: true }).then(function (list) {
            for (var i = 0; i < list.length; i++) {
                if (list[i].url.indexOf(self.location.origin) === 0 && 'focus' in list[i]) {
                    return list[i].focus();
                }
            }
            return clients.openWindow('/');
        })
    );
});
