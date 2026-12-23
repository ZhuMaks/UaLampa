(function () {
    'use strict';

    // Адреса бекенда в локальній мережі
    var API_URL = 'http://127.0.0.1:5000';

    function startPlugin() {
        if (window.ualampa_plugin) return;
        window.ualampa_plugin = true;

        // TODO: додати кнопку в картку фільму та запит до API_URL
    }

    if (window.appready) startPlugin();
    else Lampa.Listener.follow('app', function (e) {
        if (e.type === 'ready') startPlugin();
    });
})();
