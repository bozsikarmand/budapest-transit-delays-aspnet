/* Kesesfigyelo - in-app Web Push (VAPID) feliratkozas.
 *
 * A navigacioban levo gombot mozgatja: ha a szerver konfiguralva van
 * (kfg:push-keys), a bongeszo push-feliratkozasa egyetlen kattintas;
 * kulonben a gomb rejtve marad es az ntfy-link az eszkoz (mint eddig). */

(function () {
    var btn = document.getElementById('kfg-push-toggle');
    if (!btn || !('serviceWorker' in navigator) || !('PushManager' in window)) {
        return; // rejtve: ntfy-link a fallback
    }

    var swReg = null;

    function b64urlToUint8(base64) {
        var padding = '='.repeat((4 - (base64.length % 4)) % 4);
        var raw = atob((base64 + padding).replace(/-/g, '+').replace(/_/g, '/'));
        var out = new Uint8Array(raw.length);
        for (var i = 0; i < raw.length; i++) out[i] = raw.charCodeAt(i);
        return out;
    }

    function csrf() {
        return document.querySelector('meta[name="csrf-token"]').getAttribute('content');
    }

    function post(url, data) {
        return fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf() },
            body: JSON.stringify(data),
        });
    }

    function setState(subscribed) {
        btn.hidden = false;
        btn.classList.toggle('kfg-push-on', subscribed);
        btn.querySelector('.label').textContent = subscribed
            ? ((window.KFG_I18N && window.KFG_I18N.pushOn) || 'Push bekapcsolva ✓')
            : ((window.KFG_I18N && window.KFG_I18N.pushOff) || 'Push-értesítés itt');
    }

    navigator.serviceWorker.register('/sw.js').then(function (reg) {
        swReg = reg;
        return fetch('/api/push/key').then(function (r) { return r.json(); });
    }).then(function (cfg) {
        if (!cfg.configured || !cfg.publicKey) return; // ntfy-link a fallback
        window.__kfgVapidKey = b64urlToUint8(cfg.publicKey);
        return navigator.serviceWorker.ready;
    }).then(function () {
        return swReg.pushManager.getSubscription();
    }).then(function (sub) {
        setState(!!sub);
    }).catch(function () {
        btn.hidden = true; // SW-regisztracio/hiba: ntfy-link marad
    });

    btn.addEventListener('click', function () {
        swReg.pushManager.getSubscription().then(function (sub) {
            if (sub) { // leiratkozas
                return post('/api/push/unsubscribe', { endpoint: sub.endpoint })
                    .then(function () { return sub.unsubscribe(); })
                    .then(function () { setState(false); });
            }
            return swReg.pushManager.subscribe({
                userVisibleOnly: true,
                applicationServerKey: window.__kfgVapidKey,
            }).then(function (sub) {
                return post('/api/push/subscribe', sub.toJSON()).then(function () { setState(true); });
            });
        }).catch(function (e) {
            alert(((window.KFG_I18N && window.KFG_I18N.pushFail) || 'A push-feliratkozás nem sikerült') + ': ' + (e && e.message ? e.message : e));
        });
    });
})();
